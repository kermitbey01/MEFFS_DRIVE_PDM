using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using PdmBridge.Core.Models;
using PdmBridge.Core.Remote;
using PdmBridge.Core.Vault;

namespace PdmBridge.Core.Tests
{
    public sealed class FakeRemoteStore : IRemoteStore
    {
        private readonly object _gate = new object();
        private readonly Dictionary<string, RemoteItem> _itemsById = new Dictionary<string, RemoteItem>(StringComparer.Ordinal);
        private readonly Dictionary<string, byte[]> _contentById = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        private readonly Dictionary<string, LockRecord> _locksById = new Dictionary<string, LockRecord>(StringComparer.Ordinal);
        private readonly Dictionary<string, List<HistoryEntry>> _historyByFileId = new Dictionary<string, List<HistoryEntry>>(StringComparer.Ordinal);
        private readonly Dictionary<string, AssemblyReferenceManifest> _refsByKey = new Dictionary<string, AssemblyReferenceManifest>(StringComparer.Ordinal);
        private readonly Dictionary<string, RegisteredUserRecord> _usersByEmail = new Dictionary<string, RegisteredUserRecord>(StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<string> _folders = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        private VaultConfig? _vaultConfig;
        private int _revCounter = 100;

        public DateTime ServerUtcNow => DateTime.UtcNow;

        public IReadOnlyCollection<string> CreatedFolders
        {
            get { lock (_gate) return _folders.ToList(); }
        }

        public Task<VaultConfig?> TryLoadVaultConfigAsync(CancellationToken ct)
        {
            lock (_gate) return Task.FromResult(_vaultConfig);
        }

        public Task SaveVaultConfigAsync(VaultConfig config, CancellationToken ct)
        {
            lock (_gate) _vaultConfig = config;
            return Task.CompletedTask;
        }

        public Task<string> EnsureFolderByPathAsync(string relativeFolderPath, CancellationToken ct)
        {
            var norm = VaultPathResolver.Normalize(relativeFolderPath);
            lock (_gate)
            {
                if (!string.IsNullOrEmpty(norm))
                    _folders.Add(norm);
            }
            return Task.FromResult("folder:" + norm);
        }

        public Task<string> GetStartPageTokenAsync(CancellationToken ct) =>
            Task.FromResult("token-1");

        public Task<IReadOnlyList<RemoteItem>> ListTreeAsync(CancellationToken ct)
        {
            lock (_gate)
            {
                ListTreeCallCount++;
                var list = _itemsById.Values
                    .Where(x => !x.IsTrashed)
                    .Select(CloneItem)
                    .ToList();
                return Task.FromResult<IReadOnlyList<RemoteItem>>(list);
            }
        }

        public int ListTreeCallCount { get; private set; }

        public Task<IReadOnlyList<RemoteItem>> GetCachedTreeAsync(CancellationToken ct)
        {
            lock (_gate)
            {
                var list = _itemsById.Values
                    .Where(x => !x.IsTrashed)
                    .Select(CloneItem)
                    .ToList();
                return Task.FromResult<IReadOnlyList<RemoteItem>>(list);
            }
        }

        public Task<ChangeBatch> GetChangesAsync(string pageToken, CancellationToken ct)
        {
            lock (_gate)
            {
                return Task.FromResult(new ChangeBatch
                {
                    NextPageToken = "token-next",
                    ChangedItems = _itemsById.Values.Select(CloneItem).ToList(),
                    LocksChanged = true
                });
            }
        }

        /// <summary>Test: Drive'dan dosya silinmesini taklit eder.</summary>
        public void RemoveItem(string fileId)
        {
            lock (_gate)
            {
                _itemsById.Remove(fileId);
                _contentById.Remove(fileId);
            }
        }

        public Task<RemoteItem?> GetFileItemAsync(string fileId, CancellationToken ct)
        {
            lock (_gate)
            {
                return Task.FromResult(_itemsById.TryGetValue(fileId, out var it) ? CloneItem(it) : null);
            }
        }

        public Task<RemoteItem?> GetFileByRelativePathAsync(string relativePath, CancellationToken ct)
        {
            var norm = VaultPathResolver.Normalize(relativePath);
            lock (_gate)
            {
                var found = _itemsById.Values.FirstOrDefault(x =>
                    !x.IsTrashed &&
                    string.Equals(x.RelativePath, norm, StringComparison.OrdinalIgnoreCase));
                return Task.FromResult(found != null ? CloneItem(found) : null);
            }
        }

        public Task<RemoteRevision> GetHeadRevisionAsync(string fileId, CancellationToken ct)
        {
            lock (_gate)
            {
                if (!_itemsById.TryGetValue(fileId, out var item))
                    throw new FileNotFoundException(fileId);

                return Task.FromResult(new RemoteRevision
                {
                    Id = item.HeadRevisionId,
                    Md5Checksum = item.Md5Checksum,
                    ModifiedTimeUtc = item.ModifiedTimeUtc,
                    Size = item.Size
                });
            }
        }

        public int DownloadCallCount { get; private set; }

        public Task DownloadAsync(string fileId, Stream target, CancellationToken ct)
        {
            byte[] bytes;
            lock (_gate)
            {
                DownloadCallCount++;
                if (!_contentById.TryGetValue(fileId, out bytes!))
                    throw new FileNotFoundException(fileId);
            }
            target.Write(bytes, 0, bytes.Length);
            return Task.CompletedTask;
        }

        public Task<RemoteItem> UploadNewRevisionAsync(
            string fileId,
            Stream content,
            WorkflowState state,
            string revision,
            int version,
            string checkInByEmail,
            CancellationToken ct)
        {
            var bytes = ReadBytes(content);
            var md5 = ComputeMd5(bytes);

            lock (_gate)
            {
                if (!_itemsById.TryGetValue(fileId, out var item))
                    throw new FileNotFoundException(fileId);

                var revId = "rev-" + Interlocked.Increment(ref _revCounter);
                item.Md5Checksum = md5;
                item.Size = bytes.Length;
                item.ModifiedTimeUtc = DateTime.UtcNow;
                item.HeadRevisionId = revId;
                item.State = state;
                item.Revision = revision;
                item.Version = version;
                item.LastCheckInBy = checkInByEmail;

                _contentById[fileId] = bytes;
                return Task.FromResult(CloneItem(item));
            }
        }

        public int CopyCallCount { get; private set; }

        public Task<RemoteItem?> CopyFileToPathAsync(
            string sourceFileId,
            string targetRelativePath,
            WorkflowState state,
            string revision,
            int version,
            string checkInByEmail,
            CancellationToken ct)
        {
            var norm = VaultPathResolver.Normalize(targetRelativePath);
            byte[] bytes;
            lock (_gate)
            {
                CopyCallCount++;
                if (_itemsById.Values.Any(x => !x.IsTrashed && string.Equals(x.RelativePath, norm, StringComparison.OrdinalIgnoreCase)))
                    return Task.FromResult<RemoteItem?>(null);
                if (!_contentById.TryGetValue(sourceFileId, out bytes!))
                    throw new FileNotFoundException(sourceFileId);
            }
            return CreateOrUpdateFileByPathAsync(norm, new MemoryStream(bytes), state, revision, version, checkInByEmail, ct)
                .ContinueWith(t => (RemoteItem?)t.Result, TaskScheduler.Default);
        }

        public Task<RemoteItem> CreateOrUpdateFileByPathAsync(
            string relativePath,
            Stream content,
            WorkflowState state,
            string revision,
            int version,
            string checkInByEmail,
            CancellationToken ct)
        {
            var norm = VaultPathResolver.Normalize(relativePath);
            var bytes = ReadBytes(content);
            var md5 = ComputeMd5(bytes);

            lock (_gate)
            {
                var existing = _itemsById.Values.FirstOrDefault(x =>
                    !x.IsTrashed &&
                    string.Equals(x.RelativePath, norm, StringComparison.OrdinalIgnoreCase));

                var revId = "rev-" + Interlocked.Increment(ref _revCounter);
                if (existing != null)
                {
                    existing.Md5Checksum = md5;
                    existing.Size = bytes.Length;
                    existing.ModifiedTimeUtc = DateTime.UtcNow;
                    existing.HeadRevisionId = revId;
                    existing.State = state;
                    existing.Revision = revision;
                    existing.Version = version;
                    existing.LastCheckInBy = checkInByEmail;
                    _contentById[existing.FileId] = bytes;
                    return Task.FromResult(CloneItem(existing));
                }

                var newId = "file-" + Guid.NewGuid().ToString("N");
                var created = new RemoteItem
                {
                    FileId = newId,
                    Name = Path.GetFileName(norm),
                    RelativePath = norm,
                    IsFolder = false,
                    Md5Checksum = md5,
                    Size = bytes.Length,
                    ModifiedTimeUtc = DateTime.UtcNow,
                    HeadRevisionId = revId,
                    State = state,
                    Revision = revision,
                    Version = version,
                    LastCheckInBy = checkInByEmail
                };
                _itemsById[newId] = created;
                _contentById[newId] = bytes;
                return Task.FromResult(CloneItem(created));
            }
        }

        public Task<RemoteItem> UpdateMetadataAsync(
            string fileId,
            WorkflowState state,
            string revision,
            int version,
            string? checkInByEmail,
            string? approvedByEmail,
            DateTime? approvedAtUtc,
            CancellationToken ct,
            string? rejectedFor = null)
        {
            lock (_gate)
            {
                if (!_itemsById.TryGetValue(fileId, out var item))
                    throw new FileNotFoundException(fileId);

                item.State = state;
                item.Revision = revision;
                item.Version = version;
                if (checkInByEmail != null)
                    item.LastCheckInBy = checkInByEmail;
                if (approvedByEmail != null)
                    item.ApprovedBy = approvedByEmail;
                if (approvedAtUtc.HasValue)
                    item.ApprovedAtUtc = approvedAtUtc;
                if (rejectedFor != null)
                    item.RejectedFor = rejectedFor;
                item.ModifiedTimeUtc = DateTime.UtcNow;

                return Task.FromResult(CloneItem(item));
            }
        }

        public Task<IReadOnlyList<LockRecord>> ListLocksAsync(string fileId, CancellationToken ct)
        {
            lock (_gate)
            {
                var list = _locksById.Values
                    .Where(l => string.Equals(l.FileId, fileId, StringComparison.Ordinal))
                    .OrderBy(l => l.CreatedTimeUtc)
                    .ThenBy(l => l.LockId, StringComparer.Ordinal)
                    .ToList();
                return Task.FromResult<IReadOnlyList<LockRecord>>(list);
            }
        }

        public Task<IReadOnlyList<LockRecord>> ListAllLocksAsync(CancellationToken ct)
        {
            lock (_gate)
            {
                var list = _locksById.Values
                    .OrderBy(l => l.CreatedTimeUtc)
                    .ThenBy(l => l.LockId, StringComparer.Ordinal)
                    .ToList();
                return Task.FromResult<IReadOnlyList<LockRecord>>(list);
            }
        }

        public Task<LockRecord> CreateLockAsync(string fileId, string relativePath, UserIdentity who, CancellationToken ct)
        {
            lock (_gate)
            {
                var lockRec = new LockRecord
                {
                    LockId = "lock-" + Guid.NewGuid().ToString("N"),
                    FileId = fileId,
                    RelativePath = VaultPathResolver.Normalize(relativePath),
                    OwnerEmail = who.Email,
                    OwnerDisplayName = who.EffectiveName,
                    MachineName = who.MachineName,
                    CreatedTimeUtc = DateTime.UtcNow
                };
                _locksById[lockRec.LockId] = lockRec;
                return Task.FromResult(lockRec);
            }
        }

        public Task DeleteLockAsync(string lockId, CancellationToken ct)
        {
            lock (_gate)
            {
                _locksById.Remove(lockId);
                return Task.CompletedTask;
            }
        }

        public Task<IReadOnlyList<HistoryEntry>> GetHistoryAsync(string fileId, CancellationToken ct)
        {
            lock (_gate)
            {
                if (!_historyByFileId.TryGetValue(fileId, out var list))
                    return Task.FromResult<IReadOnlyList<HistoryEntry>>(Array.Empty<HistoryEntry>());
                return Task.FromResult<IReadOnlyList<HistoryEntry>>(list.OrderByDescending(h => h.TimestampUtc).ToList());
            }
        }

        public Task AppendHistoryAsync(string fileId, HistoryEntry entry, CancellationToken ct)
        {
            lock (_gate)
            {
                if (!_historyByFileId.TryGetValue(fileId, out var list))
                {
                    list = new List<HistoryEntry>();
                    _historyByFileId[fileId] = list;
                }
                list.Add(entry);
                return Task.CompletedTask;
            }
        }

        public Task<AssemblyReferenceManifest?> GetReferenceManifestAsync(string fileId, int? version, CancellationToken ct)
        {
            lock (_gate)
            {
                var key = version.HasValue ? $"{fileId}_v{version.Value}" : $"{fileId}_latest";
                if (_refsByKey.TryGetValue(key, out var m))
                    return Task.FromResult<AssemblyReferenceManifest?>(m);
                if (version.HasValue && _refsByKey.TryGetValue($"{fileId}_latest", out var latest))
                    return Task.FromResult<AssemblyReferenceManifest?>(latest);
                return Task.FromResult<AssemblyReferenceManifest?>(null);
            }
        }

        public Task SaveReferenceManifestAsync(AssemblyReferenceManifest manifest, CancellationToken ct)
        {
            lock (_gate)
            {
                _refsByKey[$"{manifest.ParentFileId}_v{manifest.ParentVersion}"] = manifest;
                _refsByKey[$"{manifest.ParentFileId}_latest"] = manifest;
                return Task.CompletedTask;
            }
        }

        public Task RegisterUserAsync(UserIdentity user, CancellationToken ct)
        {
            if (user != null && !string.IsNullOrWhiteSpace(user.Email))
            {
                lock (_gate)
                {
                    _usersByEmail[user.Email.Trim()] = new RegisteredUserRecord
                    {
                        Email = user.Email.Trim(),
                        DisplayName = user.EffectiveName,
                        MachineName = user.MachineName,
                        LastLoginUtc = DateTime.UtcNow
                    };
                }
            }
            return Task.CompletedTask;
        }

        public Task<IReadOnlyList<RegisteredUserRecord>> ListRegisteredUsersAsync(CancellationToken ct)
        {
            lock (_gate)
            {
                return Task.FromResult<IReadOnlyList<RegisteredUserRecord>>(_usersByEmail.Values.ToList());
            }
        }

        public Task<bool> DeleteFolderIfEmptyAsync(string folderFileId, CancellationToken ct)
        {
            lock (_gate)
            {
                if (_itemsById.TryGetValue(folderFileId, out var folderItem) && folderItem.IsFolder)
                {
                    var prefix = folderItem.RelativePath.TrimEnd('/') + "/";
                    bool hasChildren = _itemsById.Values.Any(x =>
                        !x.IsTrashed &&
                        x.FileId != folderFileId &&
                        x.RelativePath.StartsWith(prefix, StringComparison.OrdinalIgnoreCase));

                    if (hasChildren)
                        return Task.FromResult(false);

                    _itemsById.Remove(folderFileId);
                    _folders.Remove(folderItem.RelativePath);
                    return Task.FromResult(true);
                }

                if (folderFileId.StartsWith("folder:", StringComparison.Ordinal))
                {
                    var rel = folderFileId.Substring("folder:".Length);
                    var prefix = rel.TrimEnd('/') + "/";
                    bool hasFiles = _itemsById.Values.Any(x =>
                        !x.IsTrashed &&
                        (string.Equals(x.RelativePath, rel, StringComparison.OrdinalIgnoreCase) ||
                         x.RelativePath.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)));
                    if (hasFiles)
                        return Task.FromResult(false);

                    _folders.Remove(rel);
                    return Task.FromResult(true);
                }

                return Task.FromResult(false);
            }
        }

        public Task MoveItemToFolderAsync(string fileId, string newParentFolderPath, CancellationToken ct)
        {
            var normFolder = VaultPathResolver.Normalize(newParentFolderPath);
            lock (_gate)
            {
                if (_itemsById.TryGetValue(fileId, out var item))
                {
                    var fileName = Path.GetFileName(item.RelativePath);
                    item.RelativePath = string.IsNullOrEmpty(normFolder)
                        ? fileName
                        : $"{normFolder}/{fileName}";
                }
            }
            return Task.CompletedTask;
        }

        private static byte[] ReadBytes(Stream s)
        {
            if (s.CanSeek) s.Position = 0;
            using var ms = new MemoryStream();
            s.CopyTo(ms);
            return ms.ToArray();
        }

        private static string ComputeMd5(byte[] bytes)
        {
            using var md5 = MD5.Create();
            var hash = md5.ComputeHash(bytes);
            return BitConverter.ToString(hash).Replace("-", "").ToLowerInvariant();
        }

        private static RemoteItem CloneItem(RemoteItem r) => new RemoteItem
        {
            FileId = r.FileId,
            Name = r.Name,
            ParentId = r.ParentId,
            RelativePath = r.RelativePath,
            IsFolder = r.IsFolder,
            IsTrashed = r.IsTrashed,
            Md5Checksum = r.Md5Checksum,
            Size = r.Size,
            ModifiedTimeUtc = r.ModifiedTimeUtc,
            HeadRevisionId = r.HeadRevisionId,
            State = r.State,
            Revision = r.Revision,
            Version = r.Version,
            LastCheckInBy = r.LastCheckInBy,
            ApprovedBy = r.ApprovedBy,
            ApprovedAtUtc = r.ApprovedAtUtc,
            RejectedFor = r.RejectedFor,
            Description = r.Description
        };

        public async Task<bool> TryReserveAsync(string relativePath, string owner, CancellationToken ct)
        {
            var norm = VaultPathResolver.Normalize(relativePath);
            lock (_gate)
            {
                if (_itemsById.Values.Any(x => !x.IsTrashed && string.Equals(x.RelativePath, norm, StringComparison.OrdinalIgnoreCase)))
                    return false;
            }
            await CreateOrUpdateFileByPathAsync(norm, new MemoryStream(), WorkflowState.Calismada, "00", 1, owner, ct);
            return true;
        }

        public Task RenameItemAsync(string fileId, string newName, CancellationToken ct)
        {
            lock (_gate)
            {
                if (_itemsById.TryGetValue(fileId, out var item))
                {
                    var folder = Path.GetDirectoryName(item.RelativePath.Replace('/', Path.DirectorySeparatorChar))?.Replace(Path.DirectorySeparatorChar, '/') ?? string.Empty;
                    item.Name = newName;
                    item.RelativePath = string.IsNullOrEmpty(folder) ? newName : folder + "/" + newName;
                }
            }
            return Task.CompletedTask;
        }

        public Task<RemoteItem> UploadAsGoogleSheetAsync(string folderPath, string name, byte[] xlsx, CancellationToken ct) =>
            CreateOrUpdateFileByPathAsync(VaultPathResolver.Normalize(folderPath) + "/" + name, new MemoryStream(xlsx),
                WorkflowState.Calismada, "00", 1, "system", ct);

        public Task<byte[]?> DownloadSpreadsheetAsXlsxAsync(string fileId, CancellationToken ct)
        {
            lock (_gate)
                return Task.FromResult(_contentById.TryGetValue(fileId, out var b) ? b : null);
        }

        public Task<RemoteItem> UpdateDescriptionAsync(string fileId, string description, CancellationToken ct)
        {
            lock (_gate)
            {
                if (!_itemsById.TryGetValue(fileId, out var item))
                    throw new FileNotFoundException(fileId);
                item.Description = description ?? string.Empty;
                return Task.FromResult(CloneItem(item));
            }
        }
    }
}
