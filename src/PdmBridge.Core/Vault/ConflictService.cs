using System;
using System.Collections.Concurrent;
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
    /// <summary>Çakışma penceresinde gösterilen iki taraf.</summary>
    public sealed class ConflictInfo
    {
        public string RelativePath { get; set; } = string.Empty;
        public string Reason { get; set; } = string.Empty;

        // Bilgisayardaki
        public bool LocalExists { get; set; }
        public DateTime? LocalModified { get; set; }
        public long LocalSize { get; set; }
        /// <summary>Bilgisayardaki halin üzerine kurulduğu (son eşitlenen) sürüm.</summary>
        public int LocalBaseVersion { get; set; }

        // Kasadaki
        public int RemoteVersion { get; set; }
        public string RemoteRevision { get; set; } = "00";
        public WorkflowState RemoteState { get; set; }
        public string RemoteCheckInBy { get; set; } = string.Empty;
        public DateTime? RemoteModified { get; set; }
        public long RemoteSize { get; set; }
        public string LockHolder { get; set; } = string.Empty;
        public bool LockedByMe { get; set; }

        /// <summary>Bilgisayardaki sürüm kasaya atılabilir mi; değilse neden.</summary>
        public bool CanUseLocal { get; set; }
        public string UseLocalBlockedReason { get; set; } = string.Empty;
    }

    /// <summary>
    /// Bilgisayardaki dosya Drive'dakinden farklı ve ikisi de değişmiş (ör. elektrik / internet kesintisinde yapılan
    /// düzenleme, check-out edilmeden yapılan değişiklik, siz çalışırken başkasının yüklediği sürüm). Senkron böyle bir
    /// dosyaya kullanıcı karar verene kadar dokunmaz; karar:
    ///  - <see cref="UseLocalAsync"/>: bilgisayardaki sürüm yeni sürüm olarak kasaya yüklenir (kasadaki geçmişte kalır),
    ///  - <see cref="KeepRemoteAsync"/>: kasadaki sürüm indirilir, bilgisayardaki hal .conflict kopyası olarak saklanır.
    /// Her iki yolda da hiçbir sürüm kaybolmaz.
    /// </summary>
    public sealed class ConflictService
    {
        private readonly IRemoteStore _remote;
        private readonly LocalStateDb _db;
        private readonly CheckInService _checkIn;
        private readonly LockService _locks;
        private readonly string _localVaultRoot;
        private readonly Func<UserIdentity> _who;
        private readonly ConcurrentDictionary<string, string> _pending =
            new ConcurrentDictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        /// <summary>Yeni çakışma (karar bekliyor). Arka plan thread'inden gelebilir.</summary>
        public event EventHandler<string>? ConflictDetected;

        public ConflictService(IRemoteStore remote, LocalStateDb db, CheckInService checkIn, LockService locks,
            string localVaultRoot, Func<UserIdentity> who)
        {
            _remote = remote;
            _db = db;
            _checkIn = checkIn;
            _locks = locks;
            _localVaultRoot = localVaultRoot;
            _who = who;
        }

        public IReadOnlyList<string> Pending => _pending.Keys.OrderBy(k => k).ToList();

        public bool IsPending(string relativePath) => _pending.ContainsKey(VaultPathResolver.Normalize(relativePath));

        /// <summary>Çakışmayı karar bekleyenlere ekler; yeniyse olay tetiklenir. true: senkron dosyaya dokunmasın.</summary>
        public bool Register(string relativePath, string reason)
        {
            var norm = VaultPathResolver.Normalize(relativePath);
            if (_pending.TryAdd(norm, reason ?? string.Empty))
            {
                PdmLog.Warn($"Çakışma, kullanıcı kararı bekliyor: {norm} ({reason})");
                ConflictDetected?.Invoke(this, norm);
            }
            return true;
        }

        private string Full(string norm) => Path.Combine(_localVaultRoot, norm.Replace('/', Path.DirectorySeparatorChar));

        public async Task<ConflictInfo> DescribeAsync(string relativePath, CancellationToken ct)
        {
            var norm = VaultPathResolver.Normalize(relativePath);
            var vf = _db.GetByRelativePath(norm);
            var info = new ConflictInfo
            {
                RelativePath = norm,
                Reason = _pending.TryGetValue(norm, out var r) ? r : string.Empty,
                LocalBaseVersion = vf?.Version ?? 0
            };
            var fi = new FileInfo(Full(norm));
            info.LocalExists = fi.Exists;
            if (fi.Exists)
            {
                info.LocalModified = fi.LastWriteTime;
                info.LocalSize = fi.Length;
            }
            if (vf == null || string.IsNullOrEmpty(vf.FileId))
            {
                info.UseLocalBlockedReason = "Dosya kasada değil.";
                return info;
            }

            var itemTask = _remote.GetFileItemAsync(vf.FileId, ct);
            var locksTask = _remote.ListLocksAsync(vf.FileId, ct);
            await Task.WhenAll(itemTask, locksTask).ConfigureAwait(false);
            var item = itemTask.Result;
            var holder = locksTask.Result.OrderBy(l => l.CreatedTimeUtc).ThenBy(l => l.LockId, StringComparer.Ordinal).FirstOrDefault();
            var me = _who();
            if (item != null)
            {
                info.RemoteVersion = item.Version;
                info.RemoteRevision = item.Revision;
                info.RemoteState = item.State;
                info.RemoteCheckInBy = item.LastCheckInBy;
                info.RemoteModified = item.ModifiedTimeUtc.ToLocalTime();
                info.RemoteSize = item.Size;
            }
            if (holder != null)
            {
                info.LockedByMe = string.Equals(holder.OwnerEmail, me.Email, StringComparison.OrdinalIgnoreCase);
                info.LockHolder = string.IsNullOrEmpty(holder.OwnerDisplayName) ? holder.OwnerEmail : holder.OwnerDisplayName;
            }

            if (!info.LocalExists)
                info.UseLocalBlockedReason = "Bilgisayarda dosya yok.";
            else if (item == null)
                info.UseLocalBlockedReason = "Drive'daki dosya bulunamadı.";
            else if (holder != null && !info.LockedByMe)
                info.UseLocalBlockedReason = $"Dosya şu an {info.LockHolder} tarafından check-out edilmiş; o check-in yapmadan kasaya yüklenemez.";
            else if (item.State != WorkflowState.Calismada)
                info.UseLocalBlockedReason = $"Kasadaki dosya '{item.State.ToDisplayText()}' durumunda; yeni sürüm yüklenemez.";
            else
                info.CanUseLocal = true;
            return info;
        }

        /// <summary>Bilgisayardaki sürüm kasaya yeni sürüm olarak yüklenir; kasadaki sürüm geçmişte kalır.</summary>
        public async Task<(bool Success, string Message)> UseLocalAsync(string relativePath, CancellationToken ct)
        {
            var norm = VaultPathResolver.Normalize(relativePath);
            using var operation = _db.Operations.Begin(norm);
            var info = await DescribeAsync(norm, ct).ConfigureAwait(false);
            if (!info.CanUseLocal)
                return (false, info.UseLocalBlockedReason);

            var vf = _db.GetByRelativePath(norm)!;
            var item = await _remote.GetFileItemAsync(vf.FileId, ct).ConfigureAwait(false);
            if (item == null)
                return (false, "Drive'daki dosya bulunamadı.");

            // Bilerek kasadaki son sürümün üzerine yazılıyor: temel olarak Drive'daki son sürüm alınır ki kilit ve
            // check-in "son sürüm değil" diye reddetmesin, sürüm numarası da kasadakinin devamı olsun.
            var head = string.IsNullOrEmpty(item.HeadRevisionId) ? item.Md5Checksum : item.HeadRevisionId;
            vf.BaseRevisionId = head;
            vf.RemoteRevisionId = head;
            vf.Version = item.Version;
            vf.Revision = item.Revision;
            vf.State = item.State;
            _db.UpsertFile(vf);

            if (!info.LockedByMe)
            {
                var lockRes = await _locks.TryAcquireAsync(vf, ct).ConfigureAwait(false);
                if (!lockRes.IsSuccess)
                    return (false, "Check-out yapılamadı: " + lockRes.Message);
            }

            var comment = $"Çakışma çözümü: bilgisayardaki sürüm kasaya yüklendi (kasadaki v{item.Version} geçmişte duruyor).";
            var ci = await _checkIn.CheckInAsync(norm, comment, null, ct).ConfigureAwait(false);
            if (!ci.IsSuccess)
                return (false, "Yüklenemedi: " + ci.Message);

            _pending.TryRemove(norm, out _);
            PdmLog.Info($"Çakışma çözüldü (bilgisayardaki yüklendi): {norm} → v{ci.UpdatedFile?.Version}");
            return (true, ci.Outcome == CheckInOutcome.NoChanges
                ? $"{Path.GetFileName(norm)}: bilgisayardaki sürüm kasadakiyle aynıymış; yeni sürüm gerekmedi."
                : $"{Path.GetFileName(norm)}: bilgisayardaki sürüm v{ci.UpdatedFile?.Version} olarak kasaya yüklendi. Kasadaki v{item.Version} sürüm geçmişinde duruyor.");
        }

        /// <summary>Kasadaki sürüm indirilir; bilgisayardaki hal .conflict kopyası olarak yanına saklanır.</summary>
        public async Task<(bool Success, string Message)> KeepRemoteAsync(string relativePath, CancellationToken ct)
        {
            var norm = VaultPathResolver.Normalize(relativePath);
            using var operation = _db.Operations.Begin(norm);
            var vf = _db.GetByRelativePath(norm);
            if (vf == null || string.IsNullOrEmpty(vf.FileId))
                return (false, "Dosya kasada değil.");
            var item = await _remote.GetFileItemAsync(vf.FileId, ct).ConfigureAwait(false);
            if (item == null)
                return (false, "Drive'daki dosya bulunamadı.");

            var full = Full(norm);
            var me = _who();
            string? backup = null;
            var temp = Path.Combine(Path.GetTempPath(), "PdmBridgeCakisma", Guid.NewGuid().ToString("N"), Path.GetFileName(full));
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(temp)!);
                using (var fs = File.Create(temp))
                    await _remote.DownloadAsync(item.FileId, fs, ct).ConfigureAwait(false);

                // İçerik zaten aynıysa yedeğe gerek yok.
                if (File.Exists(full) &&
                    !string.Equals(SyncEngine.ComputeFileMd5(full), item.Md5Checksum, StringComparison.OrdinalIgnoreCase))
                {
                    backup = SyncEngine.BuildConflictFilePath(full, me.EffectiveName);
                    File.Copy(full, backup, overwrite: false);
                    SyncEngine.SetFileReadOnly(backup, false);
                }
                Directory.CreateDirectory(Path.GetDirectoryName(full)!);
                // Kasa dosyaları salt-okunurdur; salt-okunur hedefin üzerine kopyalama UnauthorizedAccessException verirdi.
                SyncEngine.SetFileReadOnly(full, false);
                File.Copy(temp, full, overwrite: true);
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
            {
                return (false, $"{Path.GetFileName(norm)} yazılamadı; dosya SOLIDWORKS'te açık olabilir. Kapatıp tekrar deneyin.\n({ex.Message})");
            }
            finally
            {
                try { Directory.Delete(Path.GetDirectoryName(temp)!, true); } catch { /* geçici */ }
            }

            var locks = await _remote.ListLocksAsync(item.FileId, ct).ConfigureAwait(false);
            var holder = locks.OrderBy(l => l.CreatedTimeUtc).FirstOrDefault();
            bool mine = holder != null && string.Equals(holder.OwnerEmail, me.Email, StringComparison.OrdinalIgnoreCase);
            var head = string.IsNullOrEmpty(item.HeadRevisionId) ? item.Md5Checksum : item.HeadRevisionId;
            var fi = new FileInfo(full);
            vf.Md5 = SyncEngine.ComputeFileMd5(full);
            vf.BaseRevisionId = head;
            vf.RemoteRevisionId = head;
            vf.Version = item.Version;
            vf.Revision = item.Revision;
            vf.State = item.State;
            vf.LocalMtimeTicks = fi.LastWriteTimeUtc.Ticks;
            vf.Size = fi.Length;
            vf.Status = mine ? LocalSyncStatus.CheckedOutByMe : holder != null ? LocalSyncStatus.CheckedOutByOther : LocalSyncStatus.Synced;
            _db.UpsertFile(vf);
            SyncEngine.SetFileReadOnly(full, !(mine && item.State == WorkflowState.Calismada));

            _pending.TryRemove(norm, out _);
            PdmLog.Info($"Çakışma çözüldü (kasadaki tutuldu): {norm}, yedek {backup}");
            return (true, $"{Path.GetFileName(norm)}: kasadaki v{item.Version} bilgisayara alındı." +
                          (backup != null ? $"\nBilgisayardaki haliniz kaybolmadı: {Path.GetFileName(backup)} olarak yanında duruyor." : string.Empty));
        }
    }
}
