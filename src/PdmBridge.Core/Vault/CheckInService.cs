using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using PdmBridge.Core.Models;
using PdmBridge.Core.Remote;
using PdmBridge.Core.State;
using PdmBridge.Core.Sync;

namespace PdmBridge.Core.Vault
{
    public enum CheckInOutcome
    {
        Success = 0,
        NotCheckedOutByMe = 1,
        RevisionConflict = 2,
        NamingRuleViolation = 3,
        LocalFileNotFound = 4,
        /// <summary>Dosya Drive'daki son sürümle birebir aynı: yeni sürüm oluşturulmadı, sadece kilit bırakıldı.</summary>
        NoChanges = 5,
        /// <summary>İlk yükleme sanılan dosya Drive'da aynı yolda zaten var (başkası eklemiş): üzerine yazılmadı.</summary>
        AlreadyExistsInVault = 6
    }

    public sealed class CheckInResult
    {
        public CheckInOutcome Outcome { get; set; }
        public VaultFile? UpdatedFile { get; set; }
        public string? ConflictBackupPath { get; set; }
        public string Message { get; set; } = string.Empty;

        public bool IsSuccess => Outcome == CheckInOutcome.Success || Outcome == CheckInOutcome.NoChanges;
    }

    /// <summary>Check-in geçmiş kaydına eklenecek dallanma bilgileri (bkz. <see cref="HistoryEntry.BasedOnVersion"/>).</summary>
    public sealed class CheckInHistoryExtras
    {
        public int BasedOnVersion { get; set; }
        public string BranchLabel { get; set; } = string.Empty;
        public string RelatedFileId { get; set; } = string.Empty;
        public string RelatedPath { get; set; } = string.Empty;
        public int RelatedVersion { get; set; }
        public string RelatedKind { get; set; } = string.Empty;
        public DateTime? RelatedVersionTimeUtc { get; set; }
        public PartPhysicalProperties? Physical { get; set; }
    }

    public sealed class CheckInService
    {
        /// <summary>Bir montajın referans listesi Drive'a yazıldıktan sonra tetiklenir (yerel referans dizini için).</summary>
        public event EventHandler<AssemblyReferenceManifest>? ReferenceManifestSaved;

        private readonly IRemoteStore _remote;
        private readonly LocalStateDb _db;
        private readonly VersionArchive _versionArchive;
        private readonly string _localVaultRoot;
        private UserIdentity _identity;
        private VaultConfig _config;
        private VaultPathResolver _pathResolver;

        public CheckInService(
            IRemoteStore remote,
            LocalStateDb db,
            VersionArchive versionArchive,
            string localVaultRoot,
            UserIdentity identity,
            VaultConfig config)
        {
            _remote = remote ?? throw new ArgumentNullException(nameof(remote));
            _db = db ?? throw new ArgumentNullException(nameof(db));
            _versionArchive = versionArchive ?? throw new ArgumentNullException(nameof(versionArchive));
            _localVaultRoot = localVaultRoot ?? throw new ArgumentNullException(nameof(localVaultRoot));
            _identity = identity ?? throw new ArgumentNullException(nameof(identity));
            _config = config ?? VaultConfig.CreateDefault();
            _pathResolver = new VaultPathResolver(_config);
        }

        public void UpdateConfiguration(VaultConfig config, UserIdentity? identity = null)
        {
            _config = config ?? throw new ArgumentNullException(nameof(config));
            _pathResolver = new VaultPathResolver(_config);
            _versionArchive.UpdatePathResolver(_pathResolver);
            if (identity != null)
                _identity = identity;
        }

        /// <summary>
        /// Değişmemiş dosyanın check-in'i: yükleme yok, sürüm artmaz. Kilit bırakılır, dosya salt-okunur olur ve
        /// geçmişe kilidin değişiklik olmadan bırakıldığı yazılır (Undo Check-out ile aynı olay türü).
        /// </summary>
        private async Task<CheckInResult> ReleaseUnchangedAsync(
            VaultFile vf, LockRecord myLock, RemoteItem remoteItem, string fullLocalPath, string localMd5, CancellationToken ct,
            PartPhysicalProperties? physical = null)
        {
            // Kilidi bırakma ve geçmiş kaydı bağımsız: paralel.
            var releaseTask = _remote.DeleteLockAsync(myLock.LockId, ct);

            var headRev = string.IsNullOrEmpty(remoteItem.HeadRevisionId) ? localMd5 : remoteItem.HeadRevisionId;
            var fi = new FileInfo(fullLocalPath);
            vf.BaseRevisionId = headRev;
            vf.RemoteRevisionId = headRev;
            vf.Md5 = localMd5;
            vf.LocalMtimeTicks = fi.LastWriteTimeUtc.Ticks;
            vf.Size = fi.Length;
            vf.LockId = string.Empty;
            vf.LockOwnerEmail = string.Empty;
            vf.LockOwnerDisplayName = string.Empty;
            vf.LockMachine = string.Empty;
            vf.Status = LocalSyncStatus.Synced;
            var historyTask = _remote.AppendHistoryAsync(vf.FileId, new HistoryEntry
            {
                TimestampUtc = _remote.ServerUtcNow,
                EventType = "UndoCheckOut",
                Version = vf.Version,
                Revision = vf.Revision,
                FromState = vf.State,
                ToState = vf.State,
                UserEmail = _identity.Email,
                UserDisplayName = _identity.EffectiveName,
                Comment = "Check-in: dosya değişmemişti, yeni sürüm oluşturulmadı; kilit bırakıldı.",
                // Sürüm aynı kalsa da SOLIDWORKS'ün okuduğu malzeme/ağırlık bu sürüme işlenir (Detaylar gösterir).
                Physical = physical
            }, ct);
            await Task.WhenAll(releaseTask, historyTask).ConfigureAwait(false);

            SyncEngine.SetFileReadOnly(fullLocalPath, true);
            _db.UpsertFile(vf);

            return new CheckInResult
            {
                Outcome = CheckInOutcome.NoChanges,
                UpdatedFile = vf,
                Message = $"Değişiklik yok: yeni sürüm oluşturulmadı (v{vf.Version} olarak kaldı), kilit bırakıldı."
            };
        }

        public async Task<CheckInResult> CheckInAsync(
            string relativePath,
            string comment,
            IReadOnlyList<string>? referencedRelativePaths,
            CancellationToken ct,
            IReadOnlyDictionary<string, int>? referenceQuantities = null,
            CheckInHistoryExtras? extras = null)
        {
            var norm = VaultPathResolver.Normalize(relativePath);
            var fullLocalPath = Path.Combine(_localVaultRoot, norm.Replace('/', Path.DirectorySeparatorChar));
            // Yükleme sürerken arka plan senkronu Drive'daki yeni sürümü görüp bunu çakışma sanmasın / eski kilit bilgisini
            // kayda geri yazmasın.
            using var operation = _db.Operations.Begin(norm);

            if (!File.Exists(fullLocalPath))
            {
                return new CheckInResult
                {
                    Outcome = CheckInOutcome.LocalFileNotFound,
                    Message = $"Yerel dosya bulunamadı: {norm}"
                };
            }

            var namingCheck = _pathResolver.ValidateFileNaming(norm);
            if (!namingCheck.IsValid)
            {
                return new CheckInResult
                {
                    Outcome = CheckInOutcome.NamingRuleViolation,
                    Message = namingCheck.ErrorMessage ?? "Dosya isimlendirme kuralı hatası."
                };
            }

            var vf = _db.GetByRelativePath(norm);
            bool isFirstUpload = vf == null || string.IsNullOrEmpty(vf.FileId);
            LockRecord? myLock = null;
            int remoteVersion = 0;
            string? remoteRevision = null;

            if (isFirstUpload)
            {
                // İlk yükleme sanılan dosya Drive'da aynı yolda zaten varsa (başka biri aynı adla eklemiş ya da yerel kayıt
                // senkrondan önce): "oluştur veya güncelle" kilitsiz yeni sürüm yazıp başkasının dosyasını ezerdi.
                var existing = await _remote.GetFileByRelativePathAsync(norm, ct).ConfigureAwait(false);
                if (existing != null)
                {
                    var conflictPath = SyncEngine.BuildConflictFilePath(fullLocalPath, _identity.EffectiveName);
                    File.Copy(fullLocalPath, conflictPath, overwrite: true);
                    SyncEngine.SetFileReadOnly(conflictPath, false);
                    return new CheckInResult
                    {
                        Outcome = CheckInOutcome.AlreadyExistsInVault,
                        ConflictBackupPath = conflictPath,
                        Message = $"Kasada bu yolda zaten bir dosya var (Rev {existing.Revision} · v{existing.Version}, son check-in: " +
                                  $"{(string.IsNullOrEmpty(existing.LastCheckInBy) ? "—" : existing.LastCheckInBy)}). Üzerine yazılmadı; " +
                                  $"dosyanız '{Path.GetFileName(conflictPath)}' olarak yedeklendi. Farklı bir adla kaydedin ya da " +
                                  "kasadakini kullanmak için Son Sürümü Al yapın."
                    };
                }
            }

            if (!isFirstUpload)
            {
                // Kilit sahipliği ve Drive'daki son sürüm birbirinden bağımsız: paralel sorgulanır.
                var locksTask = _remote.ListLocksAsync(vf!.FileId, ct);
                var remoteItemTask = _remote.GetFileItemAsync(vf.FileId, ct);
                await Task.WhenAll(locksTask, remoteItemTask).ConfigureAwait(false);
                var locks = locksTask.Result;
                var winner = locks
                    .OrderBy(l => l.CreatedTimeUtc)
                    .ThenBy(l => l.LockId, StringComparer.Ordinal)
                    .FirstOrDefault();

                if (winner == null || !string.Equals(winner.OwnerEmail, _identity.Email, StringComparison.OrdinalIgnoreCase))
                {
                    return new CheckInResult
                    {
                        Outcome = CheckInOutcome.NotCheckedOutByMe,
                        Message = winner == null
                            ? "Bu dosya check-out edilmemiş. Önce Check-out yapmalısınız."
                            : $"Bu dosya '{winner.OwnerDisplayName}' tarafından kilitli."
                    };
                }
                myLock = winner;

                // Layer 3: Verify head revision matches BaseRevisionId before uploading
                var remoteItem = remoteItemTask.Result;
                if (remoteItem != null)
                {
                    remoteVersion = remoteItem.Version;
                    remoteRevision = remoteItem.Revision;
                    var headRev = string.IsNullOrEmpty(remoteItem.HeadRevisionId)
                        ? remoteItem.Md5Checksum
                        : remoteItem.HeadRevisionId;

                    if (!string.IsNullOrEmpty(vf.BaseRevisionId) &&
                        !string.Equals(headRev, vf.BaseRevisionId, StringComparison.Ordinal) &&
                        !string.Equals(remoteItem.Md5Checksum, vf.Md5, StringComparison.OrdinalIgnoreCase))
                    {
                        var conflictPath = SyncEngine.BuildConflictFilePath(fullLocalPath, _identity.EffectiveName);
                        SyncEngine.SetFileReadOnly(fullLocalPath, false);
                        File.Copy(fullLocalPath, conflictPath, overwrite: true);

                        return new CheckInResult
                        {
                            Outcome = CheckInOutcome.RevisionConflict,
                            ConflictBackupPath = conflictPath,
                            Message = $"Drive'daki sürüm siz çalışırken değişmiş! Veri kaybını önlemek için dosyanız '{Path.GetFileName(conflictPath)}' olarak yedeklendi."
                        };
                    }

                    // Değişmemiş dosya: içerik (MD5) Drive'daki son sürümle birebir aynıysa yeni sürüm oluşturma, sadece
                    // kilidi bırak. "Ne olur ne olmaz" diye check-out edilip dokunulmayan parçalar sürüm atlatıp onları
                    // kullanan montajları gereksiz yere "güncellenmeli" (turuncu) yapmasın.
                    if (!string.IsNullOrEmpty(remoteItem.Md5Checksum))
                    {
                        var localMd5 = SyncEngine.ComputeFileMd5(fullLocalPath);
                        if (string.Equals(localMd5, remoteItem.Md5Checksum, StringComparison.OrdinalIgnoreCase))
                            return await ReleaseUnchangedAsync(vf, myLock!, remoteItem, fullLocalPath, localMd5, ct, extras?.Physical).ConfigureAwait(false);
                    }
                }
            }

            // Drive'daki sürüm esas alınır: yerel kayıt geride kalmışsa (senkron gecikmesi) aynı sürüm numarası iki kez verilmesin.
            int nextVersion = isFirstUpload ? 1 : (Math.Max(vf!.Version, remoteVersion) + 1);
            string currentRevision = isFirstUpload
                ? _config.InitialRevision
                : !string.IsNullOrWhiteSpace(remoteRevision)
                    ? remoteRevision!
                    : string.IsNullOrWhiteSpace(vf?.Revision) ? _config.InitialRevision : vf!.Revision;
            var currentState = WorkflowState.Calismada;

            RemoteItem uploadedWorking;
            using (var workingStream = new FileStream(fullLocalPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
            {
                if (isFirstUpload)
                {
                    uploadedWorking = await _remote.CreateOrUpdateFileByPathAsync(
                        norm,
                        workingStream,
                        currentState,
                        currentRevision,
                        nextVersion,
                        _identity.Email,
                        ct).ConfigureAwait(false);
                }
                else
                {
                    uploadedWorking = await _remote.UploadNewRevisionAsync(
                        vf!.FileId,
                        workingStream,
                        currentState,
                        currentRevision,
                        nextVersion,
                        _identity.Email,
                        ct).ConfigureAwait(false);
                    uploadedWorking.RelativePath = norm;
                }
            }

            // Yükleme bitti; bundan sonraki Drive işleri birbirinden bağımsız ve paralel:
            //  - _Versiyonlar arşiv kopyası (sunucu tarafı kopya; içerik yeniden yüklenmez),
            //  - montajın referans listesi,
            //  - bırakılacak kilitlerin listesi.
            // Geçmiş kaydı arşiv kopyasının kimliğini içerdiği için onlardan sonra, kilit bırakmayla birlikte yazılır.
            var archiveTask = _versionArchive.SaveVersionSnapshotFromRemoteAsync(
                norm,
                uploadedWorking.FileId,
                () => new FileStream(fullLocalPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite),
                currentState,
                currentRevision,
                nextVersion,
                _identity.Email,
                ct);
            var locksToReleaseTask = _remote.ListLocksAsync(uploadedWorking.FileId, ct);
            Task manifestTask = Task.CompletedTask;
            AssemblyReferenceManifest? savedManifest = null;

            if (referencedRelativePaths != null && referencedRelativePaths.Count > 0)
            {
                var qtyByPath = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
                if (referenceQuantities != null)
                {
                    foreach (var kv in referenceQuantities)
                        qtyByPath[VaultPathResolver.Normalize(kv.Key)] = kv.Value;
                }

                var deps = new List<FileReferenceRecord>();
                foreach (var refPath in referencedRelativePaths)
                {
                    var refNorm = VaultPathResolver.Normalize(refPath);
                    // Bir dosya kendine referans veremez; böyle bir satır, başka dosyanın listesinin yanlışlıkla
                    // gönderildiğini gösterir (çoklu check-in). Kendini listeye yazma.
                    if (string.Equals(refNorm, norm, StringComparison.OrdinalIgnoreCase))
                        continue;
                    var refVf = _db.GetByRelativePath(refNorm);
                    qtyByPath.TryGetValue(refNorm, out var qty);
                    deps.Add(new FileReferenceRecord
                    {
                        FileId = refVf?.FileId ?? string.Empty,
                        RelativePath = refNorm,
                        Version = refVf?.Version ?? 1,
                        Revision = refVf?.Revision ?? _config.InitialRevision,
                        Quantity = qty
                    });
                }

                if (deps.Count > 0)
                {
                    var manifest = new AssemblyReferenceManifest
                    {
                        ParentFileId = uploadedWorking.FileId,
                        ParentRelativePath = norm,
                        ParentVersion = nextVersion,
                        ParentRevision = currentRevision,
                        UpdatedUtc = _remote.ServerUtcNow,
                        Dependencies = deps
                    };
                    manifestTask = _remote.SaveReferenceManifestAsync(manifest, ct);
                    savedManifest = manifest;
                }
            }

            await Task.WhenAll(archiveTask, locksToReleaseTask, manifestTask).ConfigureAwait(false);
            var archiveCopy = archiveTask.Result;
            if (savedManifest != null)
                ReferenceManifestSaved?.Invoke(this, savedManifest);

            var historyTask = _remote.AppendHistoryAsync(uploadedWorking.FileId, new HistoryEntry
            {
                TimestampUtc = _remote.ServerUtcNow,
                EventType = "CheckIn",
                Version = nextVersion,
                Revision = currentRevision,
                FromState = currentState,
                ToState = currentState,
                UserEmail = _identity.Email,
                UserDisplayName = _identity.EffectiveName,
                Comment = string.IsNullOrWhiteSpace(comment) ? $"v{nextVersion} check-in" : comment,
                DriveRevisionId = uploadedWorking.HeadRevisionId,
                VersionArchiveFileId = archiveCopy.ArchiveFileId,
                VersionArchivePath = archiveCopy.ArchiveRelativePath,
                BasedOnVersion = extras?.BasedOnVersion ?? 0,
                BranchLabel = extras?.BranchLabel ?? string.Empty,
                RelatedFileId = extras?.RelatedFileId ?? string.Empty,
                RelatedPath = extras?.RelatedPath ?? string.Empty,
                RelatedVersion = extras?.RelatedVersion ?? 0,
                RelatedKind = extras?.RelatedKind ?? string.Empty,
                RelatedVersionTimeUtc = extras?.RelatedVersionTimeUtc,
                Physical = extras?.Physical
            }, ct);

            var releaseTasks = locksToReleaseTask.Result
                .Where(x => string.Equals(x.OwnerEmail, _identity.Email, StringComparison.OrdinalIgnoreCase))
                .Select(l => _remote.DeleteLockAsync(l.LockId, ct))
                .ToList();
            await Task.WhenAll(releaseTasks.Append(historyTask)).ConfigureAwait(false);

            // Make local file read-only and update local SQLite state
            SyncEngine.SetFileReadOnly(fullLocalPath, true);
            var fi = new FileInfo(fullLocalPath);
            var md5 = SyncEngine.ComputeFileMd5(fullLocalPath);
            long localMtimeTicks = fi.LastWriteTimeUtc.Ticks;
            if (!string.IsNullOrEmpty(uploadedWorking.Md5Checksum) &&
                !string.Equals(md5, uploadedWorking.Md5Checksum, StringComparison.OrdinalIgnoreCase))
            {
                // Yükleme sürerken dosya yeniden kaydedildi: kasaya giden içerik yereldekinden farklı. Kayıt kasadakini
                // göstersin, MD5 önbelleği bu yerel dosyayı tanımasın (mtime 0): senkron farkı yakalayıp kullanıcıya sorar.
                md5 = uploadedWorking.Md5Checksum;
                localMtimeTicks = 0;
            }
            var newRevId = string.IsNullOrEmpty(uploadedWorking.HeadRevisionId) ? md5 : uploadedWorking.HeadRevisionId;

            var updatedVaultFile = new VaultFile
            {
                FileId = uploadedWorking.FileId,
                RelativePath = norm,
                BaseRevisionId = newRevId,
                RemoteRevisionId = newRevId,
                Md5 = md5,
                LocalMtimeTicks = localMtimeTicks,
                Size = fi.Length,
                LockId = string.Empty,
                LockOwnerEmail = string.Empty,
                LockOwnerDisplayName = string.Empty,
                LockMachine = string.Empty,
                State = currentState,
                Revision = currentRevision,
                Version = nextVersion,
                LastCheckInBy = _identity.Email,
                ApprovedBy = vf?.ApprovedBy ?? string.Empty,
                ApprovedAtUtc = vf?.ApprovedAtUtc,
                RejectedFor = vf?.RejectedFor ?? string.Empty, // uyarı, dosya tekrar kontrole gönderilene kadar kalır
                Description = string.IsNullOrEmpty(uploadedWorking.Description) ? vf?.Description ?? string.Empty : uploadedWorking.Description,
                LastUpdatedUtc = DateTime.UtcNow,
                Status = LocalSyncStatus.Synced
            };

            _db.UpsertFile(updatedVaultFile);

            return new CheckInResult
            {
                Outcome = CheckInOutcome.Success,
                UpdatedFile = updatedVaultFile,
                Message = $"Check-in tamamlandı ({updatedVaultFile.FormattedRevVer}). Sürüm arşive kopyalandı: {archiveCopy.ArchiveRelativePath}"
            };
        }
    }
}
