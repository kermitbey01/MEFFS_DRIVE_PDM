using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using PdmBridge.Core.Diagnostics;
using PdmBridge.Core.Models;
using PdmBridge.Core.Remote;
using PdmBridge.Core.State;
using PdmBridge.Core.Workflow;

namespace PdmBridge.Core.Vault
{
    /// <summary>Hata düzeltme modu açılırken Drive'a alınan yedeğin içeriği (her dosyanın meta verisi).</summary>
    public sealed class MaintenanceSnapshot
    {
        public DateTime CreatedUtc { get; set; }
        public string CreatedByEmail { get; set; } = string.Empty;
        public string CreatedByName { get; set; } = string.Empty;
        public string MachineName { get; set; } = string.Empty;
        public string Reason { get; set; } = "Hata düzeltme modu açılmadan önce otomatik yedek";
        public List<MaintenanceSnapshotFile> Files { get; set; } = new List<MaintenanceSnapshotFile>();
    }

    public sealed class MaintenanceSnapshotFile
    {
        public string FileId { get; set; } = string.Empty;
        public string RelativePath { get; set; } = string.Empty;
        public string State { get; set; } = string.Empty;
        public string Revision { get; set; } = string.Empty;
        public int Version { get; set; }
        public string Md5 { get; set; } = string.Empty;
        public string HeadRevisionId { get; set; } = string.Empty;
        public long Size { get; set; }
        public DateTime ModifiedUtc { get; set; }
        public string LastCheckInBy { get; set; } = string.Empty;
        public string ApprovedBy { get; set; } = string.Empty;
        public DateTime? ApprovedAtUtc { get; set; }
    }

    public sealed class ManualFixResult
    {
        public bool Success { get; set; }
        public string Message { get; set; } = string.Empty;
        public VaultFile? UpdatedFile { get; set; }
    }

    public sealed class OutdatedAckResult
    {
        public bool Success { get; set; }
        public string Message { get; set; } = string.Empty;
        /// <summary>Drive'a yazılan yeni liste (yerel referans dizinine hemen eklenmesi için).</summary>
        public AssemblyReferenceManifest? Manifest { get; set; }
    }

    /// <summary>
    /// Hata düzeltme modu: yönetici, bir dosyanın revizyon ve sürüm numarasını elle düzeltebilir.
    /// Mod her açıldığında Drive'da .pdmbridge/debug-yedekleri/ altına kasanın tüm meta verisinin
    /// ve vault.json'ın bir yedeği alınır ("debug öncesi" anlık görüntü). Dosya içerikleri zaten Drive
    /// revizyonlarında ve _Versiyonlar klasörlerinde saklandığı için yedeklenen şey, bu modun
    /// değiştirebildiği meta veridir. .pdmbridge sistem klasörü olduğu için yedekler kimsenin
    /// bilgisayarına indirilmez.
    /// </summary>
    public sealed class MaintenanceService
    {
        public const string BackupFolder = "debug-yedekleri";

        private static readonly JsonSerializerOptions JsonOptions = new JsonSerializerOptions { WriteIndented = true };

        private readonly IRemoteStore _remote;
        private readonly LocalStateDb _db;

        public MaintenanceService(IRemoteStore remote, LocalStateDb db)
        {
            _remote = remote ?? throw new ArgumentNullException(nameof(remote));
            _db = db ?? throw new ArgumentNullException(nameof(db));
        }

        public static bool CanUse(VaultConfig config, UserIdentity who) =>
            new RoleResolver(config).IsAdmin(who.Email);

        /// <summary>Kasadaki tüm dosyaların meta verisini ve vault.json'ı Drive'a yedekler; yedek klasörünün yolunu döner.</summary>
        public async Task<string> CreateSnapshotAsync(VaultConfig config, UserIdentity who, CancellationToken ct)
        {
            if (!CanUse(config, who))
                throw new UnauthorizedAccessException("Hata düzeltme modunu yalnızca Yöneticiler kullanabilir.");

            var systemFolder = VaultPathResolver.Normalize(string.IsNullOrWhiteSpace(config.SystemFolder) ? ".pdmbridge" : config.SystemFolder);
            var resolver = new VaultPathResolver(config);

            // Taze liste: yedek, ekrandaki önbellekten değil Drive'ın şu anki hâlinden alınır.
            var tree = await _remote.ListTreeAsync(ct).ConfigureAwait(false);
            var nowUtc = _remote.ServerUtcNow;

            var snapshot = new MaintenanceSnapshot
            {
                CreatedUtc = nowUtc,
                CreatedByEmail = who.Email,
                CreatedByName = who.EffectiveName,
                MachineName = who.MachineName,
                Files = tree
                    .Where(i => !i.IsFolder && !resolver.IsSystemPath(i.RelativePath))
                    .OrderBy(i => i.RelativePath, StringComparer.OrdinalIgnoreCase)
                    .Select(i => new MaintenanceSnapshotFile
                    {
                        FileId = i.FileId,
                        RelativePath = i.RelativePath,
                        State = i.State.ToString(),
                        Revision = i.Revision,
                        Version = i.Version,
                        Md5 = i.Md5Checksum,
                        HeadRevisionId = i.HeadRevisionId,
                        Size = i.Size,
                        ModifiedUtc = i.ModifiedTimeUtc,
                        LastCheckInBy = i.LastCheckInBy,
                        ApprovedBy = i.ApprovedBy,
                        ApprovedAtUtc = i.ApprovedAtUtc
                    })
                    .ToList()
            };

            var safeUser = new string((who.Email ?? "kullanici").Split('@')[0]
                .Where(c => char.IsLetterOrDigit(c) || c == '-' || c == '_').ToArray());
            if (string.IsNullOrEmpty(safeUser))
                safeUser = "kullanici";

            var stamp = nowUtc.ToLocalTime().ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture);
            var folder = $"{systemFolder}/{BackupFolder}/{stamp}_{safeUser}";

            using (var ms = new MemoryStream(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(snapshot, JsonOptions))))
            {
                await _remote.CreateOrUpdateFileByPathAsync(
                    $"{folder}/meta-veri.json", ms, WorkflowState.Calismada, "00", 1, who.Email ?? string.Empty, ct).ConfigureAwait(false);
            }

            // vault.json'ın birebir kopyası (rol ve klasör ayarları da yanlışlıkla bozulursa geri alınabilsin).
            var vaultJson = await _remote.GetFileByRelativePathAsync($"{systemFolder}/vault.json", ct).ConfigureAwait(false);
            if (vaultJson != null)
            {
                using var raw = new MemoryStream();
                await _remote.DownloadAsync(vaultJson.FileId, raw, ct).ConfigureAwait(false);
                raw.Position = 0;
                await _remote.CreateOrUpdateFileByPathAsync(
                    $"{folder}/vault.json", raw, WorkflowState.Calismada, "00", 1, who.Email ?? string.Empty, ct).ConfigureAwait(false);
            }

            PdmLog.Info($"Hata düzeltme yedeği alındı: {folder} ({snapshot.Files.Count} dosya), {who.Email}");
            return folder;
        }

        /// <summary>
        /// Bir dosyanın revizyon ve sürüm numarasını elle düzeltir. Dosya o anda check-out edilmişse reddedilir.
        /// Değişiklik dosyanın geçmişine "ManualFix" olayı olarak (önce → sonra ve gerekçe) yazılır.
        /// </summary>
        public async Task<ManualFixResult> ApplyManualFixAsync(
            VaultConfig config,
            UserIdentity who,
            string relativePath,
            string newRevision,
            int newVersion,
            string reason,
            CancellationToken ct)
        {
            if (!CanUse(config, who))
                return Fail("Hata düzeltme yalnızca Yöneticiler tarafından yapılabilir.");

            if (string.IsNullOrWhiteSpace(newRevision))
                return Fail("Revizyon boş olamaz.");
            if (newVersion < 1)
                return Fail("Sürüm 1 veya daha büyük olmalı.");
            if (string.IsNullOrWhiteSpace(reason))
                return Fail("Düzeltmenin gerekçesini yazın; dosyanın geçmişine kaydedilir.");

            var norm = VaultPathResolver.Normalize(relativePath);
            var vf = _db.GetByRelativePath(norm);
            if (vf == null || string.IsNullOrEmpty(vf.FileId))
                return Fail($"Dosya henüz kasada değil: {norm}");

            var locksTask = _remote.ListLocksAsync(vf.FileId, ct);
            var remoteTask = _remote.GetFileItemAsync(vf.FileId, ct);
            await Task.WhenAll(locksTask, remoteTask).ConfigureAwait(false);

            var holder = locksTask.Result.OrderBy(l => l.CreatedTimeUtc).FirstOrDefault();
            if (holder != null)
                return Fail($"Dosya şu an '{holder.OwnerDisplayName}' tarafından check-out edilmiş. Önce check-in veya Undo yapılmalı.");

            var remote = remoteTask.Result;
            if (remote == null)
                return Fail($"Drive dosyası bulunamadı: {norm}");

            var cleanRevision = newRevision.Trim();
            if (string.Equals(remote.Revision, cleanRevision, StringComparison.OrdinalIgnoreCase) && remote.Version == newVersion)
                return Fail("Değişiklik yok: revizyon ve sürüm zaten bu değerlerde.");

            var updated = await _remote.UpdateMetadataAsync(
                vf.FileId,
                remote.State,
                cleanRevision,
                newVersion,
                remote.LastCheckInBy,
                remote.ApprovedBy,
                remote.ApprovedAtUtc,
                ct).ConfigureAwait(false);

            await _remote.AppendHistoryAsync(vf.FileId, new HistoryEntry
            {
                TimestampUtc = _remote.ServerUtcNow,
                EventType = "ManualFix",
                Version = newVersion,
                Revision = cleanRevision,
                FromState = remote.State,
                ToState = remote.State,
                UserEmail = who.Email,
                UserDisplayName = who.EffectiveName,
                Comment = $"Hata düzeltme: Rev {remote.Revision} → {cleanRevision}, v{remote.Version} → v{newVersion}. Gerekçe: {reason.Trim()}",
                DriveRevisionId = updated.HeadRevisionId
            }, ct).ConfigureAwait(false);

            vf.Revision = cleanRevision;
            vf.Version = newVersion;
            vf.State = remote.State;
            _db.UpsertFile(vf);

            PdmLog.Warn($"Elle düzeltme: {norm} Rev {remote.Revision}→{cleanRevision}, v{remote.Version}→v{newVersion} ({who.Email}). Gerekçe: {reason.Trim()}");
            return new ManualFixResult
            {
                Success = true,
                UpdatedFile = vf,
                Message = $"{Path.GetFileName(norm)}: Rev {remote.Revision} → {cleanRevision}, v{remote.Version} → v{newVersion} olarak düzeltildi."
            };
        }

        /// <summary>
        /// "Güncellenmeli" (turuncu) işaretini kaldırır: montajın son referans listesindeki alt dosya sürümlerini bugünkü
        /// sürümlerle yeniden yazar, böylece montaj "alt dosyaları değişti" sayılmaz. Montaj dosyasına dokunulmaz.
        /// Yalnızca &lt;sistem&gt;/refs/&lt;id&gt;_latest.json güncellenir; sürüme ait liste (_vNNN) değişmez, çünkü geçmişten
        /// montaj dışa aktarılırken o günkü alt sürümler oradan okunur. İşlem montajın geçmişine "ManualFix" olarak yazılır.
        /// </summary>
        public async Task<OutdatedAckResult> AcknowledgeOutdatedAsync(
            VaultConfig config,
            UserIdentity who,
            string relativePath,
            string reason,
            CancellationToken ct)
        {
            if (!CanUse(config, who))
                return AckFail("Hata düzeltme yalnızca Yöneticiler tarafından yapılabilir.");
            if (string.IsNullOrWhiteSpace(reason))
                return AckFail("Gerekçeyi yazın; montajın geçmişine kaydedilir.");

            var norm = VaultPathResolver.Normalize(relativePath);
            var vf = _db.GetByRelativePath(norm);
            if (vf == null || string.IsNullOrEmpty(vf.FileId))
                return AckFail($"Dosya henüz kasada değil: {norm}");

            // Drive'daki güncel liste esas alınır (yerel dizin bir senkron geride olabilir).
            var manifest = await _remote.GetReferenceManifestAsync(vf.FileId, null, ct).ConfigureAwait(false);
            if (manifest == null || manifest.Dependencies.Count == 0)
                return AckFail($"{Path.GetFileName(norm)} için referans listesi yok; kaldırılacak işaret de yok.");

            var changes = new List<string>();
            var deps = new List<FileReferenceRecord>();
            foreach (var d in manifest.Dependencies)
            {
                var current = string.IsNullOrEmpty(d.FileId) ? null : _db.GetByFileId(d.FileId);
                var copy = new FileReferenceRecord
                {
                    FileId = d.FileId,
                    RelativePath = current?.RelativePath ?? d.RelativePath,
                    Version = d.Version,
                    Revision = d.Revision,
                    Quantity = d.Quantity
                };
                if (current != null && d.Version > 0 && current.Version > d.Version)
                {
                    changes.Add($"{Path.GetFileName(copy.RelativePath)} v{d.Version}→v{current.Version}");
                    copy.Version = current.Version;
                    copy.Revision = current.Revision;
                }
                deps.Add(copy);
            }

            if (changes.Count == 0)
                return AckFail($"{Path.GetFileName(norm)} zaten güncel görünüyor; kaldırılacak işaret yok.");

            var updatedManifest = new AssemblyReferenceManifest
            {
                ParentFileId = manifest.ParentFileId,
                ParentRelativePath = norm,
                ParentVersion = manifest.ParentVersion,
                ParentRevision = manifest.ParentRevision,
                UpdatedUtc = _remote.ServerUtcNow,
                Dependencies = deps
            };

            var systemFolder = VaultPathResolver.Normalize(string.IsNullOrWhiteSpace(config.SystemFolder) ? ".pdmbridge" : config.SystemFolder);
            using (var ms = new MemoryStream(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(updatedManifest, JsonOptions))))
            {
                await _remote.CreateOrUpdateFileByPathAsync(
                    $"{systemFolder}/refs/{updatedManifest.ParentFileId}_latest.json",
                    ms, WorkflowState.Calismada, updatedManifest.ParentRevision, updatedManifest.ParentVersion, "system", ct)
                    .ConfigureAwait(false);
            }

            var changeText = string.Join(", ", changes);
            await _remote.AppendHistoryAsync(vf.FileId, new HistoryEntry
            {
                TimestampUtc = _remote.ServerUtcNow,
                EventType = "ManualFix",
                Version = vf.Version,
                Revision = vf.Revision,
                FromState = vf.State,
                ToState = vf.State,
                UserEmail = who.Email,
                UserDisplayName = who.EffectiveName,
                Comment = $"Hata düzeltme: 'Güncellenmeli' işareti kaldırıldı ({changeText}). Gerekçe: {reason.Trim()}"
            }, ct).ConfigureAwait(false);

            PdmLog.Warn($"'Güncellenmeli' işareti kaldırıldı: {norm} ({changeText}) — {who.Email}. Gerekçe: {reason.Trim()}");
            return new OutdatedAckResult
            {
                Success = true,
                Manifest = updatedManifest,
                Message = $"{Path.GetFileName(norm)}: işaret kaldırıldı ({changeText})."
            };
        }

        private static OutdatedAckResult AckFail(string message) => new OutdatedAckResult { Success = false, Message = message };

        /// <summary>Açılır liste için revizyon seçenekleri: başlangıç revizyonundan itibaren, mevcut değer + 10'a kadar.</summary>
        public static IReadOnlyList<string> RevisionOptions(VaultConfig config, string current)
        {
            // En az 30 seçenek; mevcut revizyon listedeyse ondan sonra en az 10 seçenek daha. Üst sınır 100.
            var list = new List<string>();
            var rev = string.IsNullOrWhiteSpace(config.InitialRevision) ? "00" : config.InitialRevision;
            int afterCurrent = -1;

            for (int i = 0; i < 100; i++)
            {
                list.Add(rev);
                if (afterCurrent >= 0)
                    afterCurrent++;
                else if (string.Equals(rev, current, StringComparison.OrdinalIgnoreCase))
                    afterCurrent = 0;

                if (list.Count >= 30 && afterCurrent >= 10)
                    break;

                rev = RevisionScheme.NextRevision(rev, config.RevisionScheme);
            }

            // Şemaya uymayan (elle bozulmuş) bir değer varsa da seçilebilir kalsın.
            if (!string.IsNullOrWhiteSpace(current) && !list.Contains(current, StringComparer.OrdinalIgnoreCase))
                list.Insert(0, current);

            return list.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        }

        /// <summary>Açılır liste için sürüm seçenekleri: 1'den mevcut sürüm + 10'a (en az 20'ye) kadar.</summary>
        public static IReadOnlyList<int> VersionOptions(int current) =>
            Enumerable.Range(1, Math.Max(20, current + 10)).ToList();

        private static ManualFixResult Fail(string message) => new ManualFixResult { Success = false, Message = message };
    }
}
