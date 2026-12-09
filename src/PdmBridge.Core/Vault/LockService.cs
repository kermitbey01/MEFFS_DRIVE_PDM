using System;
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
    public enum LockOutcome
    {
        Acquired = 0,
        AlreadyHeldByMe = 1,
        HeldByOther = 2,
        NotLatestRevision = 3,
        WrongWorkflowState = 4,
        NotFoundInVault = 5
    }

    public sealed class LockResult
    {
        public LockOutcome Outcome { get; set; }
        public LockRecord? WinningLock { get; set; }
        public string Message { get; set; } = string.Empty;

        public bool IsSuccess =>
            Outcome == LockOutcome.Acquired || Outcome == LockOutcome.AlreadyHeldByMe;

        public static LockResult Acquired(LockRecord l) => new LockResult
        {
            Outcome = LockOutcome.Acquired,
            WinningLock = l,
            Message = "Check-out başarılı. Dosya düzenlenebilir."
        };

        public static LockResult AlreadyMine(LockRecord l) => new LockResult
        {
            Outcome = LockOutcome.AlreadyHeldByMe,
            WinningLock = l,
            Message = "Dosya zaten sizde check-out durumunda."
        };

        public static LockResult HeldBy(LockRecord l) => new LockResult
        {
            Outcome = LockOutcome.HeldByOther,
            WinningLock = l,
            Message = $"Dosya '{l.OwnerDisplayName}' ({l.OwnerEmail}) tarafından kilitlenmiş."
        };

        public static LockResult NotLatest() => new LockResult
        {
            Outcome = LockOutcome.NotLatestRevision,
            Message = "Yerel dosyanız güncel değil. Lütfen önce 'Son Sürümü Al (Get Latest)' yapın."
        };

        public static LockResult WrongState(WorkflowState state) => new LockResult
        {
            Outcome = LockOutcome.WrongWorkflowState,
            Message = $"Dosya '{state.ToDisplayText()}' durumunda olduğu için check-out yapılamaz (sadece 'Çalışmada' durumunda yapılabilir)."
        };

        public static LockResult NotFound(string path) => new LockResult
        {
            Outcome = LockOutcome.NotFoundInVault,
            Message = $"Dosya henüz kasada değil: {path}. İlk kez eklemek için Check-in yapın."
        };
    }

    public sealed class UndoCheckOutResult
    {
        /// <summary>Yerel dosya Drive'dakinden farklıysa alınan .conflict-* yedeğinin tam yolu; yoksa null.</summary>
        public string? ConflictBackupPath { get; set; }
    }

    public sealed class LockService
    {
        private readonly IRemoteStore _remote;
        private readonly LocalStateDb _db;
        private readonly string _localVaultRoot;
        private UserIdentity _identity;
        private TimeSpan _settleDelay;

        public LockService(
            IRemoteStore remote,
            LocalStateDb db,
            string localVaultRoot,
            UserIdentity identity,
            TimeSpan? settleDelay = null)
        {
            _remote = remote ?? throw new ArgumentNullException(nameof(remote));
            _db = db ?? throw new ArgumentNullException(nameof(db));
            _localVaultRoot = localVaultRoot ?? throw new ArgumentNullException(nameof(localVaultRoot));
            _identity = identity ?? throw new ArgumentNullException(nameof(identity));
            _settleDelay = settleDelay ?? TimeSpan.FromMilliseconds(1500);
        }

        public void UpdateIdentity(UserIdentity identity, TimeSpan? settleDelay = null)
        {
            _identity = identity ?? throw new ArgumentNullException(nameof(identity));
            if (settleDelay.HasValue)
                _settleDelay = settleDelay.Value;
        }

        public async Task<LockResult> TryAcquireAsync(VaultFile file, CancellationToken ct)
        {
            if (file == null || string.IsNullOrEmpty(file.FileId))
                return LockResult.NotFound(file?.RelativePath ?? string.Empty);
            using var operation = _db.Operations.Begin(file.RelativePath);

            // Layer 1: Pre-check existing locks, state, and latest revision
            // (iki bağımsız Drive sorgusu paralel gönderilir)
            var existingTask = _remote.ListLocksAsync(file.FileId, ct);
            var remoteItemTask = _remote.GetFileItemAsync(file.FileId, ct);
            await Task.WhenAll(existingTask, remoteItemTask).ConfigureAwait(false);

            var existing = existingTask.Result;
            if (existing.Count > 0)
            {
                var first = existing
                    .OrderBy(l => l.CreatedTimeUtc)
                    .ThenBy(l => l.LockId, StringComparer.Ordinal)
                    .First();

                if (string.Equals(first.OwnerEmail, _identity.Email, StringComparison.OrdinalIgnoreCase))
                {
                    MarkLocalCheckedOut(file, first);
                    return LockResult.AlreadyMine(first);
                }

                return LockResult.HeldBy(first);
            }

            var remoteItem = remoteItemTask.Result;
            if (remoteItem == null)
                return LockResult.NotFound(file.RelativePath);

            if (remoteItem.State != WorkflowState.Calismada)
                return LockResult.WrongState(remoteItem.State);

            var headRevId = string.IsNullOrEmpty(remoteItem.HeadRevisionId)
                ? remoteItem.Md5Checksum
                : remoteItem.HeadRevisionId;

            if (!string.IsNullOrEmpty(file.BaseRevisionId) &&
                !string.Equals(headRevId, file.BaseRevisionId, StringComparison.Ordinal) &&
                !string.Equals(remoteItem.Md5Checksum, file.Md5, StringComparison.OrdinalIgnoreCase))
            {
                return LockResult.NotLatest();
            }

            // Layer 2: Create lock, wait settle delay, re-verify earliest lock wins
            var mine = await _remote.CreateLockAsync(file.FileId, file.RelativePath, _identity, ct).ConfigureAwait(false);
            if (_settleDelay > TimeSpan.Zero)
                await Task.Delay(_settleDelay, ct).ConfigureAwait(false);

            var all = await _remote.ListLocksAsync(file.FileId, ct).ConfigureAwait(false);
            var winner = all
                .OrderBy(l => l.CreatedTimeUtc)
                .ThenBy(l => l.LockId, StringComparer.Ordinal)
                .FirstOrDefault() ?? mine;

            if (!string.Equals(winner.LockId, mine.LockId, StringComparison.Ordinal))
            {
                await _remote.DeleteLockAsync(mine.LockId, ct).ConfigureAwait(false);
                return LockResult.HeldBy(winner);
            }

            MarkLocalCheckedOut(file, mine);
            return LockResult.Acquired(mine);
        }

        /// <summary>
        /// Check-out'u iptal eder ve Drive'daki sürümü geri yükler. Yerel dosya Drive'dakinden farklıysa
        /// ezilmeden önce yanına .conflict-* yedeği alınır; yedek yolu sonuçta döner.
        /// Onay (kullanıcıya sorma) çağıran UI'nin sorumluluğundadır.
        /// </summary>
        public async Task<UndoCheckOutResult> UndoCheckOutAsync(string relativePath, CancellationToken ct)
        {
            var norm = VaultPathResolver.Normalize(relativePath);
            var vf = _db.GetByRelativePath(norm)
                     ?? throw new InvalidOperationException($"Dosya kaydı bulunamadı: {norm}");
            using var operation = _db.Operations.Begin(norm);

            if (string.IsNullOrEmpty(vf.FileId))
                throw new InvalidOperationException("Henüz kasaya eklenmemiş dosyada Undo Check-out yapılamaz.");

            var locks = await _remote.ListLocksAsync(vf.FileId, ct).ConfigureAwait(false);
            var myLocks = locks
                .Where(l => string.Equals(l.OwnerEmail, _identity.Email, StringComparison.OrdinalIgnoreCase))
                .ToList();

            if (myLocks.Count == 0)
                throw new InvalidOperationException("Bu dosya sizde check-out durumunda değil.");

            var result = new UndoCheckOutResult();
            var remoteItem = await _remote.GetFileItemAsync(vf.FileId, ct).ConfigureAwait(false);
            var fullPath = Path.Combine(_localVaultRoot, norm.Replace('/', Path.DirectorySeparatorChar));
            var tempPath = fullPath + ".pdmtemp";

            // 1) Önce Drive sürümünü geçici dosyaya indir: indirme başarısız olursa kilit ve yerel dosya yerinde kalır.
            if (remoteItem != null)
            {
                if (File.Exists(tempPath))
                {
                    SyncEngine.SetFileReadOnly(tempPath, false);
                    File.Delete(tempPath);
                }
                using (var fs = new FileStream(tempPath, FileMode.Create, FileAccess.Write, FileShare.None))
                {
                    await _remote.DownloadAsync(vf.FileId, fs, ct).ConfigureAwait(false);
                }
            }

            // 2) Yerel değişiklik varsa ezmeden önce yedekle.
            if (remoteItem != null && File.Exists(fullPath))
            {
                var localMd5 = SyncEngine.ComputeFileMd5(fullPath);
                var remoteMd5 = SyncEngine.ComputeFileMd5(tempPath);
                if (!string.Equals(localMd5, remoteMd5, StringComparison.OrdinalIgnoreCase))
                {
                    var backupPath = SyncEngine.BuildConflictFilePath(fullPath, _identity.EffectiveName);
                    File.Copy(fullPath, backupPath, overwrite: false);
                    SyncEngine.SetFileReadOnly(backupPath, false);
                    result.ConflictBackupPath = backupPath;
                    PdmLog.Info($"Undo Check-out öncesi yerel değişiklik yedeklendi: {norm} -> {backupPath}");
                }
            }

            // 3) Temiz Drive sürümünü yerine koy ve salt-okunur yap. Kilitten ÖNCE: dosya SOLIDWORKS'te açıksa burada
            //    durulur ve kilit sende kalır (önceden kilit bırakılıp değiştirilmiş dosya "senkron" görünüyordu).
            if (remoteItem != null)
            {
                if (File.Exists(fullPath))
                {
                    try
                    {
                        SyncEngine.SetFileReadOnly(fullPath, false);
                        File.Delete(fullPath);
                    }
                    catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
                    {
                        try { File.Delete(tempPath); } catch (Exception) { /* geçici dosya: bir sonraki denemede silinir */ }
                        throw new IOException(
                            $"'{Path.GetFileName(fullPath)}' başka bir program (ör. SOLIDWORKS) tarafından açık. Dosyayı kapatıp " +
                            "Undo Check-out'u tekrar deneyin; check-out sizde kalmaya devam ediyor.", ex);
                    }
                }
                File.Move(tempPath, fullPath);
                SyncEngine.SetFileReadOnly(fullPath, true);

                var fi = new FileInfo(fullPath);
                var md5 = SyncEngine.ComputeFileMd5(fullPath);
                var revId = string.IsNullOrEmpty(remoteItem.HeadRevisionId) ? md5 : remoteItem.HeadRevisionId;

                vf.BaseRevisionId = revId;
                vf.RemoteRevisionId = revId;
                vf.Md5 = md5;
                vf.LocalMtimeTicks = fi.LastWriteTimeUtc.Ticks;
                vf.Size = fi.Length;
            }

            // 4) Kilitleri bırak.
            foreach (var l in myLocks)
                await _remote.DeleteLockAsync(l.LockId, ct).ConfigureAwait(false);

            vf.LockId = string.Empty;
            vf.LockOwnerEmail = string.Empty;
            vf.LockOwnerDisplayName = string.Empty;
            vf.LockMachine = string.Empty;
            vf.Status = LocalSyncStatus.Synced;
            _db.UpsertFile(vf);

            await _remote.AppendHistoryAsync(vf.FileId, new HistoryEntry
            {
                TimestampUtc = _remote.ServerUtcNow,
                EventType = "UndoCheckOut",
                Version = vf.Version,
                Revision = vf.Revision,
                FromState = vf.State,
                ToState = vf.State,
                UserEmail = _identity.Email,
                UserDisplayName = _identity.EffectiveName,
                Comment = result.ConflictBackupPath == null
                    ? "Check-out iptal edildi."
                    : $"Check-out iptal edildi (yerel değişiklikler yedeklendi: {Path.GetFileName(result.ConflictBackupPath)})."
            }, ct).ConfigureAwait(false);

            return result;
        }

        public async Task ForceUnlockAsync(string fileId, string reason, bool isAdmin, CancellationToken ct)
        {
            if (!isAdmin)
                throw new UnauthorizedAccessException("Zorla kilit açma (Force Unlock) işlemini yalnızca Yöneticiler yapabilir.");

            var locks = await _remote.ListLocksAsync(fileId, ct).ConfigureAwait(false);
            foreach (var l in locks)
                await _remote.DeleteLockAsync(l.LockId, ct).ConfigureAwait(false);

            var vf = _db.GetByFileId(fileId);
            if (vf != null)
            {
                vf.LockId = string.Empty;
                vf.LockOwnerEmail = string.Empty;
                vf.LockOwnerDisplayName = string.Empty;
                vf.LockMachine = string.Empty;
                vf.Status = LocalSyncStatus.Synced;
                _db.UpsertFile(vf);
            }

            await _remote.AppendHistoryAsync(fileId, new HistoryEntry
            {
                TimestampUtc = _remote.ServerUtcNow,
                EventType = "ForceUnlock",
                Version = vf?.Version ?? 1,
                Revision = vf?.Revision ?? "00",
                FromState = vf?.State ?? WorkflowState.Calismada,
                ToState = vf?.State ?? WorkflowState.Calismada,
                UserEmail = _identity.Email,
                UserDisplayName = _identity.EffectiveName,
                Comment = string.IsNullOrWhiteSpace(reason) ? "Yönetici tarafından kilit kaldırıldı." : reason
            }, ct).ConfigureAwait(false);
        }

        private void MarkLocalCheckedOut(VaultFile file, LockRecord mine)
        {
            var fullPath = Path.Combine(_localVaultRoot, file.RelativePath.Replace('/', Path.DirectorySeparatorChar));
            if (File.Exists(fullPath))
                SyncEngine.SetFileReadOnly(fullPath, false);

            file.LockId = mine.LockId;
            file.LockOwnerEmail = mine.OwnerEmail;
            file.LockOwnerDisplayName = mine.OwnerDisplayName;
            file.LockMachine = mine.MachineName;
            file.Status = LocalSyncStatus.CheckedOutByMe;
            _db.UpsertFile(file);
        }
    }
}
