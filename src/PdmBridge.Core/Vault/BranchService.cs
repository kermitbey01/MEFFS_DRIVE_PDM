using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using PdmBridge.Core.Diagnostics;
using PdmBridge.Core.Models;
using PdmBridge.Core.Remote;
using PdmBridge.Core.State;
using PdmBridge.Core.Sync;

namespace PdmBridge.Core.Vault
{
    public sealed class BranchResult
    {
        public bool Success { get; set; }
        public string Message { get; set; } = string.Empty;
        /// <summary>Devam et: oluşan yeni sürüm. Yeni dosya: yeni dosyanın kaydı.</summary>
        public VaultFile? File { get; set; }
        /// <summary>Çalışma dosyasındaki check-in yapılmamış değişikliklerin yedeği (varsa).</summary>
        public string? BackupPath { get; set; }
        /// <summary>İşlem bitti ama dosya yeniden check-out edilemedi.</summary>
        public bool LockReacquireFailed { get; set; }
        /// <summary>Başarısız değil, gereksiz: seçilen sürümün içeriği güncel sürümle birebir aynı.</summary>
        public bool NothingToDo { get; set; }
        /// <summary>Montajla birlikte eski sürümüne döndürülen parçalar/alt montajlar ("pim.SLDPRT v3 → v8").</summary>
        public List<string> ChildResults { get; } = new List<string>();
    }

    public enum ChildRevertAction
    {
        /// <summary>Montajın o sürümündeki sürümüne döndürülecek.</summary>
        Revert,
        /// <summary>O tarihteki sürüm zaten güncel sürüm; dokunulmaz.</summary>
        AlreadyCurrent,
        /// <summary>Kayıtlı sürüm bilinmiyor ya da arşivde yok; güncel sürümde kalır.</summary>
        StaysCurrent,
        /// <summary>Geri alınamaz (onaylı, başkasında check-out, kasada yok); işlem başlamaz.</summary>
        Blocked
    }

    /// <summary>"Parçalar da o tarihteki sürümlerine dönsün" seçeneğinde tek bir alt dosyanın ne olacağı.</summary>
    public sealed class ChildRevertPlanItem
    {
        public string FileId { get; set; } = string.Empty;
        public string RelativePath { get; set; } = string.Empty;
        /// <summary>Montajın kaynak sürümünde kayıtlı olan sürüm.</summary>
        public int RecordedVersion { get; set; }
        public int CurrentVersion { get; set; }
        public ChildRevertAction Action { get; set; }
        /// <summary>StaysCurrent / Blocked nedeni.</summary>
        public string Reason { get; set; } = string.Empty;
        /// <summary>Montajın o sürümünün kendi listesi yoktu; RecordedVersion o tarihte geçerli olan sürüm.</summary>
        public bool ByDate { get; set; }
        /// <summary>Alt montajlarda iç içe sıralama için: kaynak sürümündeki bağımlılık sayısı.</summary>
        internal int DependencyCount { get; set; }
    }

    /// <summary>
    /// Geçmiş sürümlerden dallanma. Dosya sistemine yeni dosya açmadan (dallar yalnızca geçmiş kaydında tutulur):
    ///  - <see cref="ContinueFromVersionAsync"/>: "Bu sürümden devam et". Seçilen sürümün kopyası çalışma dosyasının yerine
    ///    konur ve yeni sürüm olarak yüklenir (v8, v3'ten türedi). Aradaki sürümler silinmez; grafikte yan dal olarak kalır.
    ///    Dosya kullanıcıda check-out kalır.
    ///  - <see cref="ForkToNewFileAsync"/>: "Bu sürümden yeni parça oluştur". İki tasarım paralel yaşayacaksa; seçilen sürüm
    ///    yeni adla yeni bir dosya olarak kasaya eklenir, iki dosyanın geçmişine de bağlantı yazılır.
    /// İkisi de normal check-in ve kilit kurallarından geçer.
    /// </summary>
    public sealed class BranchService
    {
        private readonly IRemoteStore _remote;
        private readonly LocalStateDb _db;
        private readonly VersionArchive _archive;
        private readonly CheckInService _checkIn;
        private readonly LockService _locks;
        private readonly string _localVaultRoot;
        private readonly Func<UserIdentity> _who;
        private readonly Func<VaultConfig> _config;

        public BranchService(
            IRemoteStore remote,
            LocalStateDb db,
            VersionArchive archive,
            CheckInService checkIn,
            LockService locks,
            string localVaultRoot,
            Func<UserIdentity> who,
            Func<VaultConfig> config)
        {
            _remote = remote ?? throw new ArgumentNullException(nameof(remote));
            _db = db ?? throw new ArgumentNullException(nameof(db));
            _archive = archive ?? throw new ArgumentNullException(nameof(archive));
            _checkIn = checkIn ?? throw new ArgumentNullException(nameof(checkIn));
            _locks = locks ?? throw new ArgumentNullException(nameof(locks));
            _localVaultRoot = localVaultRoot ?? throw new ArgumentNullException(nameof(localVaultRoot));
            _who = who ?? throw new ArgumentNullException(nameof(who));
            _config = config ?? throw new ArgumentNullException(nameof(config));
        }

        private string Full(string rel) => Path.Combine(_localVaultRoot, VaultPathResolver.Normalize(rel).Replace('/', Path.DirectorySeparatorChar));

        public Task<BranchResult> ContinueFromVersionAsync(
            string relativePath, int sourceVersion, string? branchLabel, string? note, CancellationToken ct) =>
            ContinueCoreAsync(relativePath, sourceVersion, branchLabel, note, null, ct);

        /// <param name="assemblyLink">Montajla birlikte geri alınan parçada: montaj ve sürümü (geçmişe Related* olarak yazılır).</param>
        private async Task<BranchResult> ContinueCoreAsync(
            string relativePath, int sourceVersion, string? branchLabel, string? note, CheckInHistoryExtras? assemblyLink,
            CancellationToken ct)
        {
            var norm = VaultPathResolver.Normalize(relativePath);
            var vf = _db.GetByRelativePath(norm);
            if (vf == null || string.IsNullOrEmpty(vf.FileId))
                return Fail($"Dosya kasada değil: {norm}");

            var source = await FindVersionAsync(vf.FileId, sourceVersion, ct).ConfigureAwait(false);
            if (source == null)
                return Fail($"v{sourceVersion} sürümünün Drive'da kopyası bulunamadı.");

            var remoteItem = await _remote.GetFileItemAsync(vf.FileId, ct).ConfigureAwait(false);
            if (remoteItem == null)
                return Fail($"Drive dosyası bulunamadı: {norm}");
            if (remoteItem.State != WorkflowState.Calismada)
                return Fail($"Dosya '{remoteItem.State.ToDisplayText()}' durumunda. Eski sürümden devam etmek için önce " +
                            "\"Yeni Revizyon Başlat\" ile Çalışmada durumuna alınmalı.");
            if (sourceVersion >= remoteItem.Version)
                return Fail($"v{sourceVersion} zaten güncel sürüm; devam etmek için normal check-out yeterli.");

            var me = _who();
            var holder = (await _remote.ListLocksAsync(vf.FileId, ct).ConfigureAwait(false))
                .OrderBy(l => l.CreatedTimeUtc).ThenBy(l => l.LockId, StringComparer.Ordinal).FirstOrDefault();
            if (holder != null && !string.Equals(holder.OwnerEmail, me.Email, StringComparison.OrdinalIgnoreCase))
                return Fail($"Dosya '{holder.OwnerDisplayName}' tarafından check-out edilmiş; o check-in yapana kadar geri dönülemez.");

            var tempDir = Path.Combine(Path.GetTempPath(), "PdmBridgeDal", Guid.NewGuid().ToString("N"));
            var tempFile = Path.Combine(tempDir, Path.GetFileName(norm));
            bool acquiredHere = false;
            try
            {
                await _archive.DownloadVersionToFileAsync(source, tempFile, ct).ConfigureAwait(false);
                if (string.Equals(SyncEngine.ComputeFileMd5(tempFile), remoteItem.Md5Checksum, StringComparison.OrdinalIgnoreCase))
                {
                    var same = Fail($"v{sourceVersion} içeriği güncel sürüm (v{remoteItem.Version}) ile birebir aynı; geri dönmeye gerek yok.");
                    same.NothingToDo = true;
                    return same;
                }

                if (holder == null)
                {
                    var lockRes = await _locks.TryAcquireAsync(vf, ct).ConfigureAwait(false);
                    if (!lockRes.IsSuccess)
                        return Fail("Check-out yapılamadı: " + lockRes.Message);
                    acquiredHere = true;
                }

                // Çalışma dosyasında check-in yapılmamış değişiklik varsa ezmeden önce yedekle.
                var full = Full(norm);
                string? backup = null;
                if (File.Exists(full) &&
                    !string.Equals(SyncEngine.ComputeFileMd5(full), remoteItem.Md5Checksum, StringComparison.OrdinalIgnoreCase))
                {
                    backup = SyncEngine.BuildConflictFilePath(full, me.EffectiveName);
                    SyncEngine.SetFileReadOnly(full, false);
                    File.Copy(full, backup, overwrite: true);
                }

                try
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(full)!);
                    if (File.Exists(full))
                        SyncEngine.SetFileReadOnly(full, false);
                    File.Copy(tempFile, full, overwrite: true);
                }
                catch (IOException ex)
                {
                    if (acquiredHere)
                        await ReleaseLockQuietlyAsync(norm, ct).ConfigureAwait(false);
                    return Fail($"{Path.GetFileName(norm)} yazılamadı; dosya SOLIDWORKS'te açık olabilir. Kapatıp tekrar deneyin.\n({ex.Message})");
                }

                var (refs, qty) = await SourceReferencesAsync(vf.FileId, sourceVersion, ct).ConfigureAwait(false);
                var label = (branchLabel ?? string.Empty).Trim();
                var comment = $"v{sourceVersion}'ten devam edildi" +
                              (label.Length > 0 ? $" [{label}]" : string.Empty) +
                              (string.IsNullOrWhiteSpace(note) ? string.Empty : ": " + note!.Trim());

                var ci = await _checkIn.CheckInAsync(norm, comment, refs, ct, qty, new CheckInHistoryExtras
                {
                    BasedOnVersion = sourceVersion,
                    BranchLabel = label,
                    RelatedFileId = assemblyLink?.RelatedFileId ?? string.Empty,
                    RelatedPath = assemblyLink?.RelatedPath ?? string.Empty,
                    RelatedVersion = assemblyLink?.RelatedVersion ?? 0,
                    RelatedKind = assemblyLink?.RelatedKind ?? string.Empty,
                    RelatedVersionTimeUtc = assemblyLink?.RelatedVersionTimeUtc
                }).ConfigureAwait(false);
                if (!ci.IsSuccess || ci.Outcome == CheckInOutcome.NoChanges)
                {
                    return new BranchResult
                    {
                        Success = false,
                        BackupPath = backup,
                        Message = "Sürüm yüklenemedi: " + ci.Message +
                                  "\nÇalışma dosyası v" + sourceVersion + " içeriğinde ve sizde check-out durumda; " +
                                  "vazgeçmek için Undo Check-out yapabilirsiniz."
                    };
                }

                var result = new BranchResult
                {
                    Success = true,
                    BackupPath = backup,
                    File = ci.UpdatedFile,
                    Message = $"{Path.GetFileName(norm)}: v{sourceVersion}'ten devam edildi, yeni sürüm v{ci.UpdatedFile?.Version}."
                };
                await ReacquireAsync(norm, result, ct).ConfigureAwait(false);
                PdmLog.Info($"Dal: {norm} v{sourceVersion} → v{ci.UpdatedFile?.Version} ({(label.Length > 0 ? label : "adsız")}), {me.Email}");
                return result;
            }
            finally
            {
                TryDeleteDir(tempDir);
            }
        }

        /// <summary>
        /// Montajın <paramref name="sourceVersion"/> sürümündeki parça/alt montaj listesine göre, "parçalar da o tarihteki
        /// sürümlerine dönsün" seçilirse hangi dosyanın ne olacağı. Geri alınacaklar check-in sırasındadır (parçalar, sonra
        /// içten dışa alt montajlar). O sürüm için liste kaydı yoksa boş döner.
        /// </summary>
        public async Task<List<ChildRevertPlanItem>> PlanChildRevertAsync(string assemblyRelativePath, int sourceVersion, CancellationToken ct)
        {
            var result = new List<ChildRevertPlanItem>();
            var asm = _db.GetByRelativePath(VaultPathResolver.Normalize(assemblyRelativePath));
            if (asm == null || string.IsNullOrEmpty(asm.FileId))
                return result;

            var resolved = await TryGetManifestAsync(asm.FileId, sourceVersion, ct).ConfigureAwait(false);
            if (resolved == null)
                return result;
            var manifest = resolved.Manifest;

            var me = _who();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var d in manifest.Dependencies)
            {
                var cur = (!string.IsNullOrEmpty(d.FileId) ? _db.GetByFileId(d.FileId!) : null)
                          ?? (!string.IsNullOrEmpty(d.RelativePath) ? _db.GetByRelativePath(d.RelativePath) : null);
                var key = cur?.FileId ?? d.FileId ?? d.RelativePath;
                if (string.IsNullOrEmpty(key) || string.Equals(key, asm.FileId, StringComparison.Ordinal) || !seen.Add(key))
                    continue;

                var item = new ChildRevertPlanItem
                {
                    FileId = cur?.FileId ?? d.FileId ?? string.Empty,
                    RelativePath = cur?.RelativePath ?? d.RelativePath,
                    RecordedVersion = d.Version,
                    CurrentVersion = cur?.Version ?? 0,
                    ByDate = resolved.ByDate
                };
                result.Add(item);

                if (cur == null || string.IsNullOrEmpty(cur.FileId))
                {
                    item.Action = ChildRevertAction.StaysCurrent;
                    item.Reason = "kasada bulunamadı";
                }
                else if (d.Version <= 0)
                {
                    item.Action = ChildRevertAction.StaysCurrent;
                    item.Reason = "o tarihteki sürümü kayıtlı değil";
                }
                else if (d.Version >= cur.Version)
                {
                    item.Action = ChildRevertAction.AlreadyCurrent;
                }
                else if (cur.State != WorkflowState.Calismada)
                {
                    item.Action = ChildRevertAction.Blocked;
                    item.Reason = $"'{cur.State.ToDisplayText()}' durumunda; önce \"Yeni Revizyon Başlat\" gerekir";
                }
                else if (cur.IsLocked && !cur.IsLockedBy(me.Email))
                {
                    item.Action = ChildRevertAction.Blocked;
                    item.Reason = $"'{cur.LockOwnerDisplayName}' tarafından check-out edilmiş";
                }
                else if (await FindVersionAsync(cur.FileId, d.Version, ct).ConfigureAwait(false) == null)
                {
                    item.Action = ChildRevertAction.StaysCurrent;
                    item.Reason = $"v{d.Version} arşivde yok";
                }
                else
                {
                    item.Action = ChildRevertAction.Revert;
                    if (IsAssemblyPath(item.RelativePath))
                    {
                        var sub = await TryGetManifestAsync(cur.FileId, d.Version, ct).ConfigureAwait(false);
                        item.DependencyCount = sub?.Manifest.Dependencies.Count ?? 0;
                    }
                }
            }

            // Check-in sırası: önce parçalar, sonra az bağımlılığı olandan çoğa alt montajlar (iç montaj dıştakinden önce).
            return result
                .OrderBy(i => IsAssemblyPath(i.RelativePath) ? 1 : 0)
                .ThenBy(i => i.DependencyCount)
                .ThenBy(i => i.RelativePath, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }

        /// <summary>
        /// Montajı <paramref name="sourceVersion"/> sürümünden devam ettirir; içindeki parça ve alt montajları da montajın o
        /// sürümünde kayıtlı sürümlerine döndürür (her biri için ayrı "devam et"). Önce tüm dosyalar denetlenir; biri bile
        /// geri alınamıyorsa hiçbir şeye dokunulmaz. Parçalar montajdan önce yüklenir ki montajın yeni listesi onların yeni
        /// sürümlerini göstersin (montaj "güncellenmeli" olarak işaretlenmez). Tüm dosyalar kullanıcıda check-out kalır.
        /// </summary>
        public async Task<BranchResult> ContinueAssemblyWithChildrenAsync(
            string assemblyRelativePath, int sourceVersion, string? branchLabel, string? note, CancellationToken ct)
        {
            var norm = VaultPathResolver.Normalize(assemblyRelativePath);
            var asmName = Path.GetFileName(norm);
            var plan = await PlanChildRevertAsync(norm, sourceVersion, ct).ConfigureAwait(false);

            var blocked = plan.Where(i => i.Action == ChildRevertAction.Blocked).ToList();
            if (blocked.Count > 0)
            {
                return Fail("Şu dosyalar eski sürümlerine döndürülemediği için hiçbir şey değiştirilmedi:\n" +
                            string.Join("\n", blocked.Select(b => $"• {Path.GetFileName(b.RelativePath)}: {b.Reason}")) +
                            "\n\nİsterseniz \"parçalar güncel sürümlerinde kalsın\" seçeneğiyle yalnızca montajı geri alabilirsiniz.");
            }

            // Parçaların geçmişine "şu montajın şu sürümünden açılan dal yüzünden" bağlantısı.
            var asmFile = _db.GetByRelativePath(norm);
            var asmSource = asmFile == null ? null : await FindVersionAsync(asmFile.FileId, sourceVersion, ct).ConfigureAwait(false);
            var link = new CheckInHistoryExtras
            {
                RelatedFileId = asmFile?.FileId ?? string.Empty,
                RelatedPath = norm,
                RelatedVersion = sourceVersion,
                RelatedKind = HistoryEntry.RelatedKindAssemblyBranch,
                RelatedVersionTimeUtc = asmSource?.TimestampUtc
            };
            var childNote = $"{asmName} v{sourceVersion} ile birlikte" +
                            (string.IsNullOrWhiteSpace(note) ? string.Empty : ": " + note!.Trim());
            var done = new List<string>();
            foreach (var item in plan.Where(i => i.Action == ChildRevertAction.Revert))
            {
                var name = Path.GetFileName(item.RelativePath);
                var r = await ContinueCoreAsync(item.RelativePath, item.RecordedVersion, branchLabel, childNote, link, ct)
                    .ConfigureAwait(false);
                if (r.NothingToDo)
                {
                    done.Add($"{name}: v{item.RecordedVersion} içeriği güncel sürümle aynı, dokunulmadı");
                    continue;
                }
                if (!r.Success)
                {
                    var fail = Fail($"{name} v{item.RecordedVersion} sürümüne döndürülemedi; işlem durduruldu, montaj dosyasına " +
                                    $"dokunulmadı.\n\n{r.Message}" +
                                    (done.Count > 0
                                        ? "\n\nBu arada geri alınmış olanlar (yeni sürüm olarak yüklendi, sizde check-out):\n" +
                                          string.Join("\n", done.Select(d => "• " + d))
                                        : string.Empty));
                    fail.ChildResults.AddRange(done);
                    return fail;
                }
                done.Add($"{name}: v{item.RecordedVersion} → v{r.File?.Version}" + (r.BackupPath != null ? $" (yerel değişiklik yedeği: {Path.GetFileName(r.BackupPath)})" : string.Empty));
            }

            var main = await ContinueFromVersionAsync(norm, sourceVersion, branchLabel, note, ct).ConfigureAwait(false);
            main.ChildResults.AddRange(done);
            if (!main.Success && !main.NothingToDo && done.Count > 0)
            {
                main.Message += "\n\nParçalar geri alındı (yeni sürüm olarak yüklendi, sizde check-out):\n" +
                                string.Join("\n", done.Select(d => "• " + d));
            }
            if (main.NothingToDo)
            {
                // Montaj dosyası aynıysa da parçalar geri alınmış olabilir; bu bir başarıdır.
                main.Success = done.Count > 0;
                main.Message = done.Count > 0
                    ? $"{asmName} v{sourceVersion} montaj dosyası güncel sürümle aynı; yalnızca parçalar geri alındı. Montaj " +
                      "\"güncellenmeli\" görünürse açıp kaydederek check-in yapın."
                    : main.Message;
            }
            return main;
        }

        private static bool IsAssemblyPath(string path) =>
            string.Equals(Path.GetExtension(path), ".sldasm", StringComparison.OrdinalIgnoreCase);

        /// <summary>Sürümün parça listesi; kendi listesi yoksa tarihe göre (bkz. <see cref="HistoricalReferences"/>).</summary>
        private async Task<HistoricalReferences.Result?> TryGetManifestAsync(string fileId, int version, CancellationToken ct)
        {
            try
            {
                return await HistoricalReferences.AtVersionAsync(_remote, fileId, version, ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (!(ex is OperationCanceledException))
            {
                PdmLog.Warn($"Sürümün referans listesi okunamadı ({fileId} v{version}).", ex);
                return null;
            }
        }

        public async Task<BranchResult> ForkToNewFileAsync(
            string sourceRelativePath, int sourceVersion, string targetRelativePath, string? note, CancellationToken ct)
        {
            var srcNorm = VaultPathResolver.Normalize(sourceRelativePath);
            var targetNorm = VaultPathResolver.Normalize(targetRelativePath);
            var src = _db.GetByRelativePath(srcNorm);
            if (src == null || string.IsNullOrEmpty(src.FileId))
                return Fail($"Kaynak dosya kasada değil: {srcNorm}");

            if (!string.Equals(Path.GetExtension(srcNorm), Path.GetExtension(targetNorm), StringComparison.OrdinalIgnoreCase))
                return Fail($"Yeni dosyanın uzantısı aynı kalmalı ({Path.GetExtension(srcNorm)}).");
            var newName = Path.GetFileName(targetNorm);
            if (string.IsNullOrWhiteSpace(Path.GetFileNameWithoutExtension(newName)) ||
                newName.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
                return Fail("Geçerli bir dosya adı girin.");

            var resolver = new VaultPathResolver(_config());
            if (resolver.IsSystemPath(targetNorm) || resolver.IsVersionArchivePath(targetNorm) || !targetNorm.Contains("/"))
                return Fail("Hedef klasör kasa içinde, bir alt takım klasöründe olmalı.");

            // SOLIDWORKS aynı adlı iki dosyayı aynı anda açamaz: adın kasada benzersiz olması gerekir.
            var clash = _db.GetAllFiles().FirstOrDefault(f =>
                string.Equals(Path.GetFileName(f.RelativePath), newName, StringComparison.OrdinalIgnoreCase));
            if (clash != null)
                return Fail($"Kasada zaten '{newName}' adlı bir dosya var ({clash.RelativePath}). SOLIDWORKS aynı adlı " +
                            "dosyaları birlikte açamadığı için farklı bir ad seçin.");
            var targetFull = Full(targetNorm);
            if (File.Exists(targetFull))
                return Fail($"Hedefte zaten bir dosya var: {targetFull}");

            var source = await FindVersionAsync(src.FileId, sourceVersion, ct).ConfigureAwait(false);
            if (source == null)
                return Fail($"v{sourceVersion} sürümünün Drive'da kopyası bulunamadı.");

            await _archive.DownloadVersionToFileAsync(source, targetFull, ct).ConfigureAwait(false);

            var (refs, qty) = await SourceReferencesAsync(src.FileId, sourceVersion, ct).ConfigureAwait(false);
            var comment = $"{Path.GetFileName(srcNorm)} v{sourceVersion}'ten türetildi" +
                          (string.IsNullOrWhiteSpace(note) ? string.Empty : ": " + note!.Trim());
            CheckInResult ci;
            try
            {
                ci = await _checkIn.CheckInAsync(targetNorm, comment, refs, ct, qty, new CheckInHistoryExtras
                {
                    RelatedFileId = src.FileId,
                    RelatedPath = srcNorm,
                    RelatedVersion = sourceVersion
                }).ConfigureAwait(false);
            }
            catch
            {
                TryDeleteFile(targetFull);
                throw;
            }
            if (!ci.IsSuccess || ci.UpdatedFile == null)
            {
                TryDeleteFile(targetFull);
                return Fail("Yeni dosya kasaya yüklenemedi: " + ci.Message);
            }

            var me = _who();
            await _remote.AppendHistoryAsync(src.FileId, new HistoryEntry
            {
                TimestampUtc = _remote.ServerUtcNow,
                EventType = "Fork",
                Version = sourceVersion,
                Revision = source.Revision,
                FromState = src.State,
                ToState = src.State,
                UserEmail = me.Email,
                UserDisplayName = me.EffectiveName,
                Comment = $"v{sourceVersion}'ten yeni dosya oluşturuldu: {newName}" +
                          (string.IsNullOrWhiteSpace(note) ? string.Empty : " — " + note!.Trim()),
                RelatedFileId = ci.UpdatedFile.FileId,
                RelatedPath = targetNorm,
                RelatedVersion = 1
            }, ct).ConfigureAwait(false);

            var result = new BranchResult
            {
                Success = true,
                File = ci.UpdatedFile,
                Message = $"{newName} oluşturuldu ({Path.GetFileName(srcNorm)} v{sourceVersion}'ten)."
            };
            await ReacquireAsync(targetNorm, result, ct).ConfigureAwait(false);
            PdmLog.Info($"Yeni dosya: {srcNorm} v{sourceVersion} → {targetNorm}, {me.Email}");
            return result;
        }

        /// <summary>Check-in kilidi bırakır; kullanıcı hemen çalışmaya devam edebilsin diye yeniden check-out et.</summary>
        private async Task ReacquireAsync(string rel, BranchResult result, CancellationToken ct)
        {
            var fresh = _db.GetByRelativePath(rel);
            if (fresh == null)
                return;
            try
            {
                var res = await _locks.TryAcquireAsync(fresh, ct).ConfigureAwait(false);
                if (res.IsSuccess)
                {
                    result.File = _db.GetByRelativePath(rel) ?? fresh;
                    result.Message += " Dosya sizde check-out, düzenlemeye devam edebilirsiniz.";
                    return;
                }
                result.Message += " (Dosya tekrar check-out edilemedi: " + res.Message + ")";
            }
            catch (Exception ex) when (!(ex is OperationCanceledException))
            {
                PdmLog.Warn($"Dallanma sonrası check-out başarısız: {rel}", ex);
                result.Message += " (Dosya tekrar check-out edilemedi; elle check-out yapın.)";
            }
            result.LockReacquireFailed = true;
        }

        private async Task<HistoryEntry?> FindVersionAsync(string fileId, int version, CancellationToken ct)
        {
            var history = await _remote.GetHistoryAsync(fileId, ct).ConfigureAwait(false);
            return history
                .Where(h => h.EventType == "CheckIn" && h.Version == version &&
                            (!string.IsNullOrEmpty(h.VersionArchiveFileId) || !string.IsNullOrEmpty(h.VersionArchivePath)))
                .OrderBy(h => h.TimestampUtc)
                .LastOrDefault();
        }

        /// <summary>Kaynak sürümün referans listesi (bugünkü yollarla) ve adetleri; montaj/resim değilse ya da liste yoksa boş.</summary>
        private async Task<(List<string>? Refs, Dictionary<string, int>? Qty)> SourceReferencesAsync(
            string fileId, int version, CancellationToken ct)
        {
            AssemblyReferenceManifest? m;
            try
            {
                m = (await HistoricalReferences.AtVersionAsync(_remote, fileId, version, ct).ConfigureAwait(false))?.Manifest;
            }
            catch (Exception ex) when (!(ex is OperationCanceledException))
            {
                PdmLog.Warn($"Kaynak sürümün referans listesi okunamadı ({fileId} v{version}).", ex);
                return (null, null);
            }
            if (m == null || m.Dependencies.Count == 0)
                return (null, null);

            var refs = new List<string>();
            var qty = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            foreach (var d in m.Dependencies)
            {
                var path = (!string.IsNullOrEmpty(d.FileId) ? _db.GetByFileId(d.FileId)?.RelativePath : null) ?? d.RelativePath;
                if (string.IsNullOrEmpty(path))
                    continue;
                refs.Add(path);
                if (d.Quantity > 0)
                    qty[path] = d.Quantity;
            }
            return (refs, qty);
        }

        private async Task ReleaseLockQuietlyAsync(string rel, CancellationToken ct)
        {
            try
            {
                var vf = _db.GetByRelativePath(rel);
                if (vf == null || string.IsNullOrEmpty(vf.LockId))
                    return;
                await _remote.DeleteLockAsync(vf.LockId, ct).ConfigureAwait(false);
                vf.LockId = vf.LockOwnerEmail = vf.LockOwnerDisplayName = vf.LockMachine = string.Empty;
                vf.Status = LocalSyncStatus.Synced;
                _db.UpsertFile(vf);
                var full = Full(rel);
                if (File.Exists(full))
                    SyncEngine.SetFileReadOnly(full, true);
            }
            catch (Exception ex)
            {
                PdmLog.Warn($"Kilit geri bırakılamadı: {rel}", ex);
            }
        }

        private static void TryDeleteDir(string dir)
        {
            try { if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true); } catch { /* geçici */ }
        }

        private static void TryDeleteFile(string path)
        {
            try
            {
                if (File.Exists(path))
                {
                    File.SetAttributes(path, FileAttributes.Normal);
                    File.Delete(path);
                }
            }
            catch (Exception ex)
            {
                PdmLog.Warn($"Yarım kalan dosya silinemedi: {path}", ex);
            }
        }

        private static BranchResult Fail(string message) => new BranchResult { Success = false, Message = message };
    }
}
