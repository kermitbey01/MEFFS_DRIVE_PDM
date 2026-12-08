using System;
using System.Collections.Generic;
using System.Linq;
using PdmBridge.Core.Models;
using PdmBridge.Core.Vault;

namespace PdmBridge.Core.Sync
{
    public enum SyncActionType
    {
        Download = 0,

        /// <summary>
        /// Drive'da artık olmayan dosya. Yerel kopya silinmez, .pdmtrash/ klasörüne taşınır.
        /// Yerelde değişmiş veya kilidi kullanıcıda olan dosyalar için bu aksiyon üretilmez.
        /// </summary>
        DeleteLocal = 1,
        MarkLocalOnly = 2,
        Conflict = 3,
        SetReadOnly = 4,
        ClearReadOnly = 5,
        UpdateDbStateOnly = 6,

        /// <summary>
        /// Drive'da bulunamayan ama yerelde değiştirilmiş veya kullanıcıda check-out olan dosya:
        /// diske hiç dokunulmaz, sadece durum Çakışma olarak işaretlenir.
        /// </summary>
        KeepOrphanedLocal = 7
    }

    public sealed class LocalDiskFile
    {
        public string RelativePath { get; set; } = string.Empty;
        public string Md5 { get; set; } = string.Empty;
        public long LastWriteTicks { get; set; }
        public long Size { get; set; }
        public bool IsReadOnly { get; set; }
    }

    public sealed class SyncAction
    {
        public SyncActionType Type { get; set; }
        public string RelativePath { get; set; } = string.Empty;
        public RemoteItem? Remote { get; set; }
        public VaultFile UpdatedVaultFile { get; set; } = new VaultFile();
        public string? Reason { get; set; }
    }

    public static class SyncPlanner
    {
        public static IReadOnlyList<SyncAction> Plan(
            IReadOnlyList<RemoteItem> remoteItems,
            IReadOnlyList<LockRecord> activeLocks,
            IReadOnlyList<LocalDiskFile> localFiles,
            IReadOnlyList<VaultFile> dbFiles,
            UserIdentity currentUser,
            VaultPathResolver pathResolver)
        {
            var actions = new List<SyncAction>();

            var remoteByPath = remoteItems
                .Where(r => !r.IsFolder && !r.IsTrashed && !pathResolver.IsIgnored(r.RelativePath))
                .ToDictionary(r => VaultPathResolver.Normalize(r.RelativePath), r => r, StringComparer.OrdinalIgnoreCase);

            var locksByFileId = activeLocks
                .GroupBy(l => l.FileId, StringComparer.Ordinal)
                .ToDictionary(
                    g => g.Key,
                    g => g.OrderBy(x => x.CreatedTimeUtc).ThenBy(x => x.LockId, StringComparer.Ordinal).First(),
                    StringComparer.Ordinal);

            var localByPath = localFiles
                .Where(l => !pathResolver.IsIgnored(l.RelativePath))
                .ToDictionary(l => VaultPathResolver.Normalize(l.RelativePath), l => l, StringComparer.OrdinalIgnoreCase);

            var dbByPath = dbFiles
                .Where(d => !pathResolver.IsIgnored(d.RelativePath))
                .ToDictionary(d => VaultPathResolver.Normalize(d.RelativePath), d => d, StringComparer.OrdinalIgnoreCase);

            // 1) Process all remote files
            foreach (var kv in remoteByPath)
            {
                var relPath = kv.Key;
                var remote = kv.Value;
                localByPath.TryGetValue(relPath, out var local);
                dbByPath.TryGetValue(relPath, out var db);
                locksByFileId.TryGetValue(remote.FileId, out var activeLock);

                bool lockedByMe = activeLock != null &&
                                  string.Equals(activeLock.OwnerEmail, currentUser.Email, StringComparison.OrdinalIgnoreCase);
                bool lockedByOther = activeLock != null && !lockedByMe;

                var remoteRevId = string.IsNullOrEmpty(remote.HeadRevisionId)
                    ? remote.Md5Checksum
                    : remote.HeadRevisionId;

                var updated = new VaultFile
                {
                    FileId = remote.FileId,
                    RelativePath = relPath,
                    BaseRevisionId = db?.BaseRevisionId ?? remoteRevId,
                    RemoteRevisionId = remoteRevId,
                    Md5 = remote.Md5Checksum,
                    LocalMtimeTicks = local?.LastWriteTicks ?? 0,
                    Size = remote.Size,
                    LockId = activeLock?.LockId ?? string.Empty,
                    LockOwnerEmail = activeLock?.OwnerEmail ?? string.Empty,
                    LockOwnerDisplayName = activeLock?.OwnerDisplayName ?? string.Empty,
                    LockMachine = activeLock?.MachineName ?? string.Empty,
                    State = remote.State,
                    Revision = remote.Revision,
                    Version = remote.Version,
                    LastCheckInBy = remote.LastCheckInBy,
                    ApprovedBy = remote.ApprovedBy,
                    ApprovedAtUtc = remote.ApprovedAtUtc,
                    RejectedFor = remote.RejectedFor,
                    Description = remote.Description,
                    LastUpdatedUtc = remote.ModifiedTimeUtc
                };

                bool shouldBeEditable = lockedByMe && remote.State == WorkflowState.Calismada;

                if (local == null)
                {
                    updated.BaseRevisionId = remoteRevId;
                    updated.Status = lockedByMe
                        ? LocalSyncStatus.CheckedOutByMe
                        : (lockedByOther ? LocalSyncStatus.CheckedOutByOther : LocalSyncStatus.Synced);

                    actions.Add(new SyncAction
                    {
                        Type = SyncActionType.Download,
                        RelativePath = relPath,
                        Remote = remote,
                        UpdatedVaultFile = updated,
                        Reason = "Dosya yerelde yok, indiriliyor."
                    });
                    continue;
                }

                // Yerel kayıt yok ya da kayıt "henüz kasada değil" (FileId boş): elimizde ortak bir taban yok.
                // Olabilecekler: state.db silindi/yeniden kurulum, ya da başka biri aynı yola aynı adla dosya ekledi.
                // İçerik aynıysa dosya benimsenir (indirme gereksiz); farklıysa Drive'dakini sessizce yazmak yerel işi
                // silerdi → çakışma (kullanıcı hangisinin kalacağını seçer).
                bool hasBaseline = db != null && !string.IsNullOrEmpty(db.FileId);
                if (!hasBaseline)
                {
                    updated.BaseRevisionId = remoteRevId;
                    bool sameContent = !string.IsNullOrEmpty(remote.Md5Checksum) &&
                                       string.Equals(local.Md5, remote.Md5Checksum, StringComparison.OrdinalIgnoreCase);
                    if (!sameContent && !string.IsNullOrEmpty(remote.Md5Checksum) && !string.IsNullOrEmpty(local.Md5))
                    {
                        updated.Status = LocalSyncStatus.Conflict;
                        actions.Add(new SyncAction
                        {
                            Type = SyncActionType.Conflict,
                            RelativePath = relPath,
                            Remote = remote,
                            UpdatedVaultFile = updated,
                            Reason = "Yerel dosya kasadaki aynı adlı dosyadan farklı (yerelde eşleşen kayıt yok)."
                        });
                        continue;
                    }
                }

                bool localModifiedSinceBase = hasBaseline &&
                                              !string.IsNullOrEmpty(db!.Md5) &&
                                              !string.IsNullOrEmpty(local.Md5) &&
                                              !string.Equals(local.Md5, db.Md5, StringComparison.OrdinalIgnoreCase);

                bool remoteChangedSinceBase = hasBaseline
                    ? !string.Equals(remoteRevId, db!.BaseRevisionId, StringComparison.Ordinal) &&
                      !string.Equals(remote.Md5Checksum, db.Md5, StringComparison.OrdinalIgnoreCase)
                    : !string.Equals(local.Md5, remote.Md5Checksum, StringComparison.OrdinalIgnoreCase);

                if (localModifiedSinceBase && !lockedByMe)
                {
                    updated.Status = LocalSyncStatus.Conflict;
                    actions.Add(new SyncAction
                    {
                        Type = SyncActionType.Conflict,
                        RelativePath = relPath,
                        Remote = remote,
                        UpdatedVaultFile = updated,
                        Reason = "Dosya check-out edilmeden yerelde değiştirilmiş."
                    });
                    continue;
                }

                if (remoteChangedSinceBase)
                {
                    if (lockedByMe && localModifiedSinceBase)
                    {
                        updated.Status = LocalSyncStatus.Conflict;
                        actions.Add(new SyncAction
                        {
                            Type = SyncActionType.Conflict,
                            RelativePath = relPath,
                            Remote = remote,
                            UpdatedVaultFile = updated,
                            Reason = "Hem yerelde hem Drive'da farklı değişiklik tespit edildi."
                        });
                        continue;
                    }

                    updated.BaseRevisionId = remoteRevId;
                    updated.Status = lockedByMe
                        ? LocalSyncStatus.CheckedOutByMe
                        : (lockedByOther ? LocalSyncStatus.CheckedOutByOther : LocalSyncStatus.Synced);

                    actions.Add(new SyncAction
                    {
                        Type = SyncActionType.Download,
                        RelativePath = relPath,
                        Remote = remote,
                        UpdatedVaultFile = updated,
                        Reason = "Drive'da yeni sürüm var, indiriliyor."
                    });
                    continue;
                }

                // File content matches; check read-only attribute and metadata
                updated.Status = lockedByMe
                    ? LocalSyncStatus.CheckedOutByMe
                    : (lockedByOther ? LocalSyncStatus.CheckedOutByOther : LocalSyncStatus.Synced);
                if (localModifiedSinceBase)
                {
                    // Check-out'taki dosya düzenlenmiş: Md5 taban (kasadaki) içerik olarak kalmalı. Yerel MD5 yazılırsa
                    // kilit check-in/undo dışında düşünce (ör. yönetici kilidi kaldırdı) değişiklik "yok" sayılır ve Drive'a
                    // gelen bir sonraki sürüm yerel işi yedeksiz ezerdi. Değişme zamanı da tabanınki kalır ki tarama
                    // önbelleği bu dosyanın MD5'ini her seferinde yeniden hesaplasın.
                    updated.Md5 = db!.Md5;
                    updated.LocalMtimeTicks = db.LocalMtimeTicks;
                    updated.Size = db.Size;
                }
                else
                {
                    updated.Md5 = local.Md5;
                }

                if (shouldBeEditable && local.IsReadOnly)
                {
                    actions.Add(new SyncAction
                    {
                        Type = SyncActionType.ClearReadOnly,
                        RelativePath = relPath,
                        Remote = remote,
                        UpdatedVaultFile = updated,
                        Reason = "Kilit sizde ve durum Çalışmada: salt-okunur kaldırılıyor."
                    });
                }
                else if (!shouldBeEditable && !local.IsReadOnly)
                {
                    actions.Add(new SyncAction
                    {
                        Type = SyncActionType.SetReadOnly,
                        RelativePath = relPath,
                        Remote = remote,
                        UpdatedVaultFile = updated,
                        Reason = "Dosya sizde kilitli değil veya onaylı: salt-okunur yapılıyor."
                    });
                }
                else
                {
                    actions.Add(new SyncAction
                    {
                        Type = SyncActionType.UpdateDbStateOnly,
                        RelativePath = relPath,
                        Remote = remote,
                        UpdatedVaultFile = updated
                    });
                }
            }

            // 2) Files in DB that no longer appear on remote.
            //    "Görünmüyor" her zaman "silindi" demek değil (yol çözülemedi, liste eksik geldi vb.),
            //    bu yüzden asla kalıcı silme yapılmaz:
            //    - Uzak liste tamamen boşsa (muhtemelen listeleme hatası) hiçbir şeye dokunulmaz.
            //    - Yerelde değişmiş veya kilidi bende olan dosyaya dokunulmaz (KeepOrphanedLocal).
            //    - Kalanlar .pdmtrash/ klasörüne taşınır (DeleteLocal).
            bool remoteListingLooksEmpty = remoteByPath.Count == 0;

            foreach (var kv in dbByPath)
            {
                var relPath = kv.Key;
                var db = kv.Value;
                if (remoteByPath.ContainsKey(relPath) || string.IsNullOrEmpty(db.FileId))
                    continue;

                if (remoteListingLooksEmpty)
                    continue;

                localByPath.TryGetValue(relPath, out var local);
                if (local == null)
                {
                    // Diskte dosya yok: sadece DB kaydı temizlenir.
                    actions.Add(new SyncAction
                    {
                        Type = SyncActionType.DeleteLocal,
                        RelativePath = relPath,
                        UpdatedVaultFile = db,
                        Reason = "Dosya Drive kasasında yok; yerel kayıt temizleniyor."
                    });
                    continue;
                }

                bool lockedByMe =
                    db.IsLockedBy(currentUser.Email) ||
                    db.Status == LocalSyncStatus.CheckedOutByMe ||
                    activeLocks.Any(l =>
                        string.Equals(l.FileId, db.FileId, StringComparison.Ordinal) &&
                        string.Equals(l.OwnerEmail, currentUser.Email, StringComparison.OrdinalIgnoreCase));

                bool locallyModified =
                    string.IsNullOrEmpty(db.Md5) ||
                    string.IsNullOrEmpty(local.Md5) ||
                    !string.Equals(local.Md5, db.Md5, StringComparison.OrdinalIgnoreCase);

                if (lockedByMe || locallyModified)
                {
                    var kept = db.Clone();
                    kept.Status = LocalSyncStatus.Conflict;
                    actions.Add(new SyncAction
                    {
                        Type = SyncActionType.KeepOrphanedLocal,
                        RelativePath = relPath,
                        UpdatedVaultFile = kept,
                        Reason = lockedByMe
                            ? "Dosya Drive'da bulunamadı ama check-out sizde; yerel dosyaya dokunulmadı."
                            : "Dosya Drive'da bulunamadı ama yerelde değiştirilmiş; yerel dosyaya dokunulmadı."
                    });
                    continue;
                }

                actions.Add(new SyncAction
                {
                    Type = SyncActionType.DeleteLocal,
                    RelativePath = relPath,
                    UpdatedVaultFile = db,
                    Reason = "Dosya Drive kasasından silinmiş; yerel kopya .pdmtrash/ klasörüne taşınıyor."
                });
            }

            // 3) Local files that are not on remote and were not previously deleted from remote
            foreach (var kv in localByPath)
            {
                var relPath = kv.Key;
                var local = kv.Value;
                if (remoteByPath.ContainsKey(relPath))
                    continue;

                if (dbByPath.TryGetValue(relPath, out var existingDb) && !string.IsNullOrEmpty(existingDb.FileId))
                    continue; // Already scheduled for DeleteLocal above

                var localOnlyVaultFile = new VaultFile
                {
                    FileId = string.Empty,
                    RelativePath = relPath,
                    Md5 = local.Md5,
                    LocalMtimeTicks = local.LastWriteTicks,
                    Size = local.Size,
                    State = WorkflowState.Calismada,
                    Revision = "00",
                    Version = 0,
                    Status = LocalSyncStatus.LocalOnly,
                    LastUpdatedUtc = DateTime.UtcNow
                };

                actions.Add(new SyncAction
                {
                    Type = SyncActionType.MarkLocalOnly,
                    RelativePath = relPath,
                    UpdatedVaultFile = localOnlyVaultFile,
                    Reason = "Henüz kasaya check-in yapılmamış yeni yerel dosya."
                });
            }

            return actions;
        }
    }
}
