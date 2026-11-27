using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Google;
using Google.Apis.Drive.v3;
using Google.Apis.Upload;
using PdmBridge.Core.Models;
using PdmBridge.Core.Vault;
using DriveFile = Google.Apis.Drive.v3.Data.File;

namespace PdmBridge.Core.Remote
{
    public sealed class GoogleDriveStore : IRemoteStore
    {
        private const string FolderMimeType = "application/vnd.google-apps.folder";
        private const string DefaultFileFields =
            "id,name,parents,mimeType,trashed,md5Checksum,size,modifiedTime,headRevisionId,appProperties";

        private readonly DriveService _service;
        private readonly string _vaultRootFolderId;
        private readonly string? _sharedDriveId;
        private string _systemFolderName;

        public GoogleDriveStore(
            DriveService service,
            string vaultRootFolderId,
            string? sharedDriveId = null,
            string systemFolderName = ".pdmbridge")
        {
            _service = service ?? throw new ArgumentNullException(nameof(service));
            _vaultRootFolderId = string.IsNullOrWhiteSpace(vaultRootFolderId)
                ? throw new ArgumentException("Kasa kök klasör ID'si boş olamaz.", nameof(vaultRootFolderId))
                : vaultRootFolderId;
            _sharedDriveId = string.IsNullOrWhiteSpace(sharedDriveId) ? null : sharedDriveId;
            _systemFolderName = string.IsNullOrWhiteSpace(systemFolderName) ? ".pdmbridge" : systemFolderName;
        }

        public async Task<VaultConfig?> TryLoadVaultConfigAsync(CancellationToken ct)
        {
            var cfgItem = await GetFileByRelativePathAsync($"{_systemFolderName}/vault.json", ct).ConfigureAwait(false);
            if (cfgItem == null)
                return null;

            using var ms = new MemoryStream();
            await DownloadAsync(cfgItem.FileId, ms, ct).ConfigureAwait(false);
            var json = Encoding.UTF8.GetString(ms.ToArray());
            var cfg = VaultConfig.FromJson(json);
            if (!string.IsNullOrWhiteSpace(cfg.SystemFolder))
                _systemFolderName = cfg.SystemFolder;
            return cfg;
        }

        public async Task SaveVaultConfigAsync(VaultConfig config, CancellationToken ct)
        {
            if (!string.IsNullOrWhiteSpace(config.SystemFolder))
                _systemFolderName = config.SystemFolder;

            VaultSecurity.SignVaultConfig(config);

            var jsonBytes = Encoding.UTF8.GetBytes(config.ToJson());
            using var ms = new MemoryStream(jsonBytes);
            await CreateOrUpdateFileByPathAsync(
                $"{_systemFolderName}/vault.json",
                ms,
                WorkflowState.Calismada,
                config.InitialRevision,
                1,
                "system",
                ct).ConfigureAwait(false);
        }

        public async Task<string> EnsureFolderByPathAsync(string relativeFolderPath, CancellationToken ct)
        {
            var norm = VaultPathResolver.Normalize(relativeFolderPath);
            if (string.IsNullOrEmpty(norm))
                return _vaultRootFolderId;

            var segments = norm.Split(new[] { '/' }, StringSplitOptions.RemoveEmptyEntries);
            var currentParentId = _vaultRootFolderId;

            foreach (var seg in segments)
            {
                var existing = await FindChildAsync(currentParentId, seg, onlyFolder: true, ct).ConfigureAwait(false);
                if (existing != null)
                {
                    currentParentId = existing.Id;
                }
                else
                {
                    var folderMeta = new DriveFile
                    {
                        Name = seg,
                        MimeType = FolderMimeType,
                        Parents = new List<string> { currentParentId }
                    };
                    var createReq = _service.Files.Create(folderMeta);
                    createReq.SupportsAllDrives = true;
                    createReq.Fields = "id,name";
                    var created = await ExecuteWithRetryAsync(() => createReq.ExecuteAsync(ct), ct).ConfigureAwait(false);
                    currentParentId = created.Id;
                }
            }

            return currentParentId;
        }

        public async Task<string> GetStartPageTokenAsync(CancellationToken ct)
        {
            var req = _service.Changes.GetStartPageToken();
            req.SupportsAllDrives = true;
            if (!string.IsNullOrEmpty(_sharedDriveId))
                req.DriveId = _sharedDriveId;

            var res = await ExecuteWithRetryAsync(() => req.ExecuteAsync(ct), ct).ConfigureAwait(false);
            return res.StartPageTokenValue;
        }

        public async Task<IReadOnlyList<RemoteItem>> ListTreeAsync(CancellationToken ct)
        {
            var allFiles = new List<DriveFile>();
            string? pageToken = null;

            do
            {
                var req = _service.Files.List();
                req.SupportsAllDrives = true;
                req.IncludeItemsFromAllDrives = true;
                if (!string.IsNullOrEmpty(_sharedDriveId))
                {
                    req.Corpora = "drive";
                    req.DriveId = _sharedDriveId;
                }
                req.Q = "trashed = false";
                req.Fields = $"nextPageToken, files({DefaultFileFields})";
                req.PageSize = 500;
                req.PageToken = pageToken;

                var res = await ExecuteWithRetryAsync(() => req.ExecuteAsync(ct), ct).ConfigureAwait(false);
                if (res.Files != null)
                    allFiles.AddRange(res.Files);
                pageToken = res.NextPageToken;
            } while (!string.IsNullOrEmpty(pageToken));

            var byId = allFiles.ToDictionary(f => f.Id, f => f);
            var results = new List<RemoteItem>();

            foreach (var f in allFiles)
            {
                if (f.Id == _vaultRootFolderId)
                    continue;

                if (!TryBuildRelativePath(f, byId, out var relPath))
                    continue;

                results.Add(MapToRemoteItem(f, relPath));
            }

            return results;
        }

        public async Task<ChangeBatch> GetChangesAsync(string pageToken, CancellationToken ct)
        {
            var batch = new ChangeBatch { NextPageToken = pageToken };
            var tree = await ListTreeAsync(ct).ConfigureAwait(false);
            var byId = tree.ToDictionary(i => i.FileId, i => i);

            string? currentToken = pageToken;
            while (!string.IsNullOrEmpty(currentToken))
            {
                var req = _service.Changes.List(currentToken);
                req.SupportsAllDrives = true;
                req.IncludeItemsFromAllDrives = true;
                if (!string.IsNullOrEmpty(_sharedDriveId))
                    req.DriveId = _sharedDriveId;
                req.Fields = $"nextPageToken, newStartPageToken, changes(fileId, removed, file({DefaultFileFields}))";
                req.PageSize = 200;

                var res = await ExecuteWithRetryAsync(() => req.ExecuteAsync(ct), ct).ConfigureAwait(false);
                if (res.Changes != null)
                {
                    foreach (var ch in res.Changes)
                    {
                        if (ch.Removed == true || ch.File?.Trashed == true)
                        {
                            batch.RemovedFileIds.Add(ch.FileId);
                        }
                        else if (ch.File != null && byId.TryGetValue(ch.FileId, out var mapped))
                        {
                            batch.ChangedItems.Add(mapped);
                        }
                    }
                }

                if (!string.IsNullOrEmpty(res.NewStartPageToken))
                {
                    batch.NextPageToken = res.NewStartPageToken;
                    break;
                }
                currentToken = res.NextPageToken;
            }

            return batch;
        }

        public async Task<RemoteItem?> GetFileItemAsync(string fileId, CancellationToken ct)
        {
            try
            {
                var req = _service.Files.Get(fileId);
                req.SupportsAllDrives = true;
                req.Fields = DefaultFileFields;
                var f = await ExecuteWithRetryAsync(() => req.ExecuteAsync(ct), ct).ConfigureAwait(false);
                if (f == null || f.Trashed == true)
                    return null;
                return MapToRemoteItem(f, f.Name);
            }
            catch (GoogleApiException ex) when (ex.HttpStatusCode == HttpStatusCode.NotFound)
            {
                return null;
            }
        }

        public async Task<RemoteItem?> GetFileByRelativePathAsync(string relativePath, CancellationToken ct)
        {
            var norm = VaultPathResolver.Normalize(relativePath);
            if (string.IsNullOrEmpty(norm))
                return null;

            var segments = norm.Split(new[] { '/' }, StringSplitOptions.RemoveEmptyEntries);
            var currentParentId = _vaultRootFolderId;

            for (int i = 0; i < segments.Length; i++)
            {
                bool isLast = i == segments.Length - 1;
                var found = await FindChildAsync(currentParentId, segments[i], onlyFolder: !isLast, ct).ConfigureAwait(false);
                if (found == null)
                    return null;
                if (isLast)
                    return MapToRemoteItem(found, norm);
                currentParentId = found.Id;
            }

            return null;
        }

        public async Task<RemoteRevision> GetHeadRevisionAsync(string fileId, CancellationToken ct)
        {
            var item = await GetFileItemAsync(fileId, ct).ConfigureAwait(false)
                       ?? throw new FileNotFoundException($"Drive dosyası bulunamadı: {fileId}");

            return new RemoteRevision
            {
                Id = string.IsNullOrEmpty(item.HeadRevisionId) ? item.Md5Checksum : item.HeadRevisionId,
                Md5Checksum = item.Md5Checksum,
                ModifiedTimeUtc = item.ModifiedTimeUtc,
                Size = item.Size
            };
        }

        public async Task DownloadAsync(string fileId, Stream target, CancellationToken ct)
        {
            var req = _service.Files.Get(fileId);
            req.SupportsAllDrives = true;
            var progress = await req.DownloadAsync(target, ct).ConfigureAwait(false);
            if (progress.Exception != null)
                throw progress.Exception;
        }

        public async Task<RemoteItem> UploadNewRevisionAsync(
            string fileId,
            Stream content,
            WorkflowState state,
            string revision,
            int version,
            string checkInByEmail,
            CancellationToken ct)
        {
            var meta = new DriveFile
            {
                AppProperties = BuildAppProperties(state, revision, version, checkInByEmail, null, null)
            };

            var updateReq = _service.Files.Update(meta, fileId, content, "application/octet-stream");
            updateReq.SupportsAllDrives = true;
            updateReq.KeepRevisionForever = true;
            updateReq.Fields = DefaultFileFields;

            var uploadProgress = await updateReq.UploadAsync(ct).ConfigureAwait(false);
            if (uploadProgress.Status == UploadStatus.Failed)
                throw uploadProgress.Exception ?? new IOException("Drive dosya güncellemesi başarısız oldu.");

            return MapToRemoteItem(updateReq.ResponseBody, updateReq.ResponseBody.Name);
        }

        public async Task<RemoteItem> CreateOrUpdateFileByPathAsync(
            string relativePath,
            Stream content,
            WorkflowState state,
            string revision,
            int version,
            string checkInByEmail,
            CancellationToken ct)
        {
            var norm = VaultPathResolver.Normalize(relativePath);
            var existing = await GetFileByRelativePathAsync(norm, ct).ConfigureAwait(false);
            if (existing != null)
            {
                var updated = await UploadNewRevisionAsync(existing.FileId, content, state, revision, version, checkInByEmail, ct)
                    .ConfigureAwait(false);
                updated.RelativePath = norm;
                return updated;
            }

            var folderPath = VaultPathResolver.Normalize(Path.GetDirectoryName(norm) ?? string.Empty);
            var fileName = Path.GetFileName(norm);
            var parentId = await EnsureFolderByPathAsync(folderPath, ct).ConfigureAwait(false);

            var meta = new DriveFile
            {
                Name = fileName,
                Parents = new List<string> { parentId },
                AppProperties = BuildAppProperties(state, revision, version, checkInByEmail, null, null)
            };

            var createReq = _service.Files.Create(meta, content, "application/octet-stream");
            createReq.SupportsAllDrives = true;
            createReq.KeepRevisionForever = true;
            createReq.Fields = DefaultFileFields;

            var progress = await createReq.UploadAsync(ct).ConfigureAwait(false);
            if (progress.Status == UploadStatus.Failed)
                throw progress.Exception ?? new IOException($"Drive dosyası oluşturulamadı: {norm}");

            var item = MapToRemoteItem(createReq.ResponseBody, norm);
            return item;
        }

        public async Task<RemoteItem> UpdateMetadataAsync(
            string fileId,
            WorkflowState state,
            string revision,
            int version,
            string? checkInByEmail,
            string? approvedByEmail,
            DateTime? approvedAtUtc,
            CancellationToken ct)
        {
            var meta = new DriveFile
            {
                AppProperties = BuildAppProperties(state, revision, version, checkInByEmail, approvedByEmail, approvedAtUtc)
            };

            var req = _service.Files.Update(meta, fileId);
            req.SupportsAllDrives = true;
            req.Fields = DefaultFileFields;

            var updated = await ExecuteWithRetryAsync(() => req.ExecuteAsync(ct), ct).ConfigureAwait(false);
            return MapToRemoteItem(updated, updated.Name);
        }

        public async Task<IReadOnlyList<LockRecord>> ListLocksAsync(string fileId, CancellationToken ct)
        {
            var locksFolderId = await EnsureFolderByPathAsync($"{_systemFolderName}/locks", ct).ConfigureAwait(false);
            var req = _service.Files.List();
            req.SupportsAllDrives = true;
            req.IncludeItemsFromAllDrives = true;
            req.Q = $"'{locksFolderId}' in parents and trashed = false and appProperties has {{ key='pdmLockTarget' and value='{EscapeQueryValue(fileId)}' }}";
            req.Fields = "files(id,name,createdTime,appProperties)";

            var res = await ExecuteWithRetryAsync(() => req.ExecuteAsync(ct), ct).ConfigureAwait(false);
            return res.Files?
                       .Where(IsLockFileActive)
                       .Select(MapToLockRecord)
                       .OrderBy(l => l.CreatedTimeUtc)
                       .ToList()
                   ?? new List<LockRecord>();
        }

        public async Task<IReadOnlyList<LockRecord>> ListAllLocksAsync(CancellationToken ct)
        {
            var locksFolderId = await EnsureFolderByPathAsync($"{_systemFolderName}/locks", ct).ConfigureAwait(false);
            var req = _service.Files.List();
            req.SupportsAllDrives = true;
            req.IncludeItemsFromAllDrives = true;
            req.Q = $"'{locksFolderId}' in parents and trashed = false";
            req.Fields = "files(id,name,createdTime,appProperties)";

            var res = await ExecuteWithRetryAsync(() => req.ExecuteAsync(ct), ct).ConfigureAwait(false);
            return res.Files?
                       .Where(IsLockFileActive)
                       .Select(MapToLockRecord)
                       .OrderBy(l => l.CreatedTimeUtc)
                       .ToList()
                   ?? new List<LockRecord>();
        }

        private static bool IsLockFileActive(DriveFile f)
        {
            if (f.AppProperties != null &&
                f.AppProperties.TryGetValue("pdmLockActive", out var activeVal) &&
                string.Equals(activeVal, "false", StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
            return true;
        }

        public async Task<LockRecord> CreateLockAsync(string fileId, string relativePath, UserIdentity who, CancellationToken ct)
        {
            var locksFolderId = await EnsureFolderByPathAsync($"{_systemFolderName}/locks", ct).ConfigureAwait(false);
            var nowUtc = DateTime.UtcNow;

            var meta = new DriveFile
            {
                Name = $"{fileId}_{Guid.NewGuid():N}.lock",
                Parents = new List<string> { locksFolderId },
                AppProperties = new Dictionary<string, string>
                {
                    ["pdmLockActive"] = "true",
                    ["pdmLockTarget"] = fileId,
                    ["pdmLockPath"] = VaultPathResolver.Normalize(relativePath),
                    ["pdmLockEmail"] = who.Email,
                    ["pdmLockName"] = who.EffectiveName,
                    ["pdmLockMachine"] = who.MachineName,
                    ["pdmLockUtc"] = nowUtc.ToString("O", CultureInfo.InvariantCulture)
                }
            };

            using var emptyStream = new MemoryStream(Encoding.UTF8.GetBytes($"{who.Email}|{nowUtc:O}"));
            var req = _service.Files.Create(meta, emptyStream, "text/plain");
            req.SupportsAllDrives = true;
            req.Fields = "id,name,createdTime,appProperties";

            var progress = await req.UploadAsync(ct).ConfigureAwait(false);
            if (progress.Status == UploadStatus.Failed)
                throw progress.Exception ?? new IOException("Kilit dosyası oluşturulamadı.");

            return MapToLockRecord(req.ResponseBody);
        }

        public async Task DeleteLockAsync(string lockId, CancellationToken ct)
        {
            try
            {
                var req = _service.Files.Delete(lockId);
                req.SupportsAllDrives = true;
                await ExecuteWithRetryAsync(() => req.ExecuteAsync(ct), ct).ConfigureAwait(false);
            }
            catch (GoogleApiException ex) when (ex.HttpStatusCode == HttpStatusCode.NotFound)
            {
                // Already deleted
            }
            catch (GoogleApiException ex) when (ex.HttpStatusCode == HttpStatusCode.Forbidden)
            {
                // User has Shared Drive 'Contributor' role (cannot delete files on Drive!).
                // Mark lock inactive via appProperties so Check-in / Undo Check-out succeeds cleanly!
                var deactivateMeta = new DriveFile
                {
                    AppProperties = new Dictionary<string, string>
                    {
                        ["pdmLockActive"] = "false"
                    }
                };
                var updateReq = _service.Files.Update(deactivateMeta, lockId);
                updateReq.SupportsAllDrives = true;
                await ExecuteWithRetryAsync(() => updateReq.ExecuteAsync(ct), ct).ConfigureAwait(false);
            }
        }

        public async Task<IReadOnlyList<HistoryEntry>> GetHistoryAsync(string fileId, CancellationToken ct)
        {
            var historyPath = $"{_systemFolderName}/history/{fileId}.jsonl";
            var existing = await GetFileByRelativePathAsync(historyPath, ct).ConfigureAwait(false);
            if (existing == null)
                return Array.Empty<HistoryEntry>();

            using var ms = new MemoryStream();
            await DownloadAsync(existing.FileId, ms, ct).ConfigureAwait(false);
            var content = Encoding.UTF8.GetString(ms.ToArray());
            var entries = new List<HistoryEntry>();

            using var reader = new StringReader(content);
            string? line;
            while ((line = reader.ReadLine()) != null)
            {
                if (string.IsNullOrWhiteSpace(line)) continue;
                var entry = JsonSerializer.Deserialize<HistoryEntry>(line);
                if (entry != null)
                    entries.Add(entry);
            }

            return entries.OrderByDescending(e => e.TimestampUtc).ToList();
        }

        public async Task AppendHistoryAsync(string fileId, HistoryEntry entry, CancellationToken ct)
        {
            var historyPath = $"{_systemFolderName}/history/{fileId}.jsonl";
            var existing = await GetFileByRelativePathAsync(historyPath, ct).ConfigureAwait(false);
            var builder = new StringBuilder();

            if (existing != null)
            {
                using var ms = new MemoryStream();
                await DownloadAsync(existing.FileId, ms, ct).ConfigureAwait(false);
                builder.Append(Encoding.UTF8.GetString(ms.ToArray()));
                if (builder.Length > 0 && builder[builder.Length - 1] != '\n')
                    builder.AppendLine();
            }

            builder.AppendLine(JsonSerializer.Serialize(entry));
            using var uploadStream = new MemoryStream(Encoding.UTF8.GetBytes(builder.ToString()));
            await CreateOrUpdateFileByPathAsync(
                historyPath,
                uploadStream,
                WorkflowState.Calismada,
                "00",
                1,
                entry.UserEmail,
                ct).ConfigureAwait(false);
        }

        public async Task<AssemblyReferenceManifest?> GetReferenceManifestAsync(string fileId, int? version, CancellationToken ct)
        {
            var suffix = version.HasValue ? $"v{version.Value:D3}" : "latest";
            var refPath = $"{_systemFolderName}/refs/{fileId}_{suffix}.json";
            var item = await GetFileByRelativePathAsync(refPath, ct).ConfigureAwait(false);
            if (item == null && version.HasValue)
                item = await GetFileByRelativePathAsync($"{_systemFolderName}/refs/{fileId}_latest.json", ct).ConfigureAwait(false);

            if (item == null)
                return null;

            using var ms = new MemoryStream();
            await DownloadAsync(item.FileId, ms, ct).ConfigureAwait(false);
            var json = Encoding.UTF8.GetString(ms.ToArray());
            return JsonSerializer.Deserialize<AssemblyReferenceManifest>(json);
        }

        public async Task SaveReferenceManifestAsync(AssemblyReferenceManifest manifest, CancellationToken ct)
        {
            var jsonBytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(manifest, new JsonSerializerOptions { WriteIndented = true }));

            using (var ms1 = new MemoryStream(jsonBytes))
            {
                await CreateOrUpdateFileByPathAsync(
                    $"{_systemFolderName}/refs/{manifest.ParentFileId}_v{manifest.ParentVersion:D3}.json",
                    ms1,
                    WorkflowState.Calismada,
                    manifest.ParentRevision,
                    manifest.ParentVersion,
                    "system",
                    ct).ConfigureAwait(false);
            }

            using (var ms2 = new MemoryStream(jsonBytes))
            {
                await CreateOrUpdateFileByPathAsync(
                    $"{_systemFolderName}/refs/{manifest.ParentFileId}_latest.json",
                    ms2,
                    WorkflowState.Calismada,
                    manifest.ParentRevision,
                    manifest.ParentVersion,
                    "system",
                    ct).ConfigureAwait(false);
            }
        }

        public async Task RegisterUserAsync(UserIdentity user, CancellationToken ct)
        {
            if (user == null || string.IsNullOrWhiteSpace(user.Email) ||
                string.Equals(user.Email, "yerel@kullanici", StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            var usersFolderId = await EnsureFolderByPathAsync($"{_systemFolderName}/users", ct).ConfigureAwait(false);
            var safeFileName = new string(user.Email.Trim().ToLowerInvariant()
                .Select(c => char.IsLetterOrDigit(c) || c == '@' || c == '.' || c == '-' || c == '_' ? c : '_')
                .ToArray()) + ".user";

            var nowUtc = DateTime.UtcNow;
            var props = new Dictionary<string, string>
            {
                ["pdmUserEmail"] = user.Email.Trim(),
                ["pdmUserName"] = user.EffectiveName,
                ["pdmUserMachine"] = user.MachineName ?? string.Empty,
                ["pdmUserLoginUtc"] = nowUtc.ToString("O", CultureInfo.InvariantCulture)
            };

            var existing = await FindChildAsync(usersFolderId, safeFileName, onlyFolder: false, ct).ConfigureAwait(false);
            if (existing != null)
            {
                var updateMeta = new DriveFile { AppProperties = props };
                var updateReq = _service.Files.Update(updateMeta, existing.Id);
                updateReq.SupportsAllDrives = true;
                await ExecuteWithRetryAsync(() => updateReq.ExecuteAsync(ct), ct).ConfigureAwait(false);
                return;
            }

            var createMeta = new DriveFile
            {
                Name = safeFileName,
                Parents = new List<string> { usersFolderId },
                AppProperties = props
            };
            using var content = new MemoryStream(Encoding.UTF8.GetBytes($"{user.Email}|{user.EffectiveName}|{nowUtc:O}"));
            var createReq = _service.Files.Create(createMeta, content, "text/plain");
            createReq.SupportsAllDrives = true;
            await createReq.UploadAsync(ct).ConfigureAwait(false);
        }

        public async Task<IReadOnlyList<RegisteredUserRecord>> ListRegisteredUsersAsync(CancellationToken ct)
        {
            var usersFolderId = await EnsureFolderByPathAsync($"{_systemFolderName}/users", ct).ConfigureAwait(false);
            var req = _service.Files.List();
            req.SupportsAllDrives = true;
            req.IncludeItemsFromAllDrives = true;
            req.Q = $"'{usersFolderId}' in parents and trashed = false";
            req.Fields = "files(id,name,modifiedTime,appProperties)";
            req.PageSize = 200;

            var res = await ExecuteWithRetryAsync(() => req.ExecuteAsync(ct), ct).ConfigureAwait(false);
            var list = new List<RegisteredUserRecord>();

            if (res.Files != null)
            {
                foreach (var f in res.Files)
                {
                    var p = f.AppProperties;
                    var email = p != null && p.TryGetValue("pdmUserEmail", out var em) ? em : string.Empty;
                    if (string.IsNullOrWhiteSpace(email))
                        continue;

                    var name = p != null && p.TryGetValue("pdmUserName", out var nm) ? nm : email;
                    var machine = p != null && p.TryGetValue("pdmUserMachine", out var mc) ? mc : string.Empty;
                    var dt = f.ModifiedTimeDateTimeOffset?.UtcDateTime ?? DateTime.UtcNow;
                    if (p != null && p.TryGetValue("pdmUserLoginUtc", out var lu) &&
                        DateTime.TryParse(lu, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var parsedDt))
                    {
                        dt = parsedDt;
                    }

                    list.Add(new RegisteredUserRecord
                    {
                        Email = email,
                        DisplayName = name,
                        MachineName = machine,
                        LastLoginUtc = dt
                    });
                }
            }

            return list.OrderBy(u => u.DisplayName, StringComparer.OrdinalIgnoreCase).ToList();
        }

        public async Task<bool> DeleteFolderIfEmptyAsync(string folderFileId, CancellationToken ct)
        {
            if (string.IsNullOrWhiteSpace(folderFileId) || folderFileId == _vaultRootFolderId)
                return false;

            // Safety verification on Drive: check if folder has ANY children (files or folders)
            var checkReq = _service.Files.List();
            checkReq.SupportsAllDrives = true;
            checkReq.IncludeItemsFromAllDrives = true;
            checkReq.Q = $"'{EscapeQueryValue(folderFileId)}' in parents and trashed = false";
            checkReq.Fields = "files(id,name,mimeType)";
            checkReq.PageSize = 10;

            var children = await ExecuteWithRetryAsync(() => checkReq.ExecuteAsync(ct), ct).ConfigureAwait(false);
            if (children.Files != null && children.Files.Count > 0)
            {
                // Never delete a folder that still contains any item!
                return false;
            }

            try
            {
                var delReq = _service.Files.Delete(folderFileId);
                delReq.SupportsAllDrives = true;
                await ExecuteWithRetryAsync(() => delReq.ExecuteAsync(ct), ct).ConfigureAwait(false);
                return true;
            }
            catch (GoogleApiException ex) when (ex.HttpStatusCode == HttpStatusCode.NotFound)
            {
                return true;
            }
        }

        public async Task MoveItemToFolderAsync(string fileId, string newParentFolderPath, CancellationToken ct)
        {
            var getReq = _service.Files.Get(fileId);
            getReq.SupportsAllDrives = true;
            getReq.Fields = "id,parents";
            var current = await ExecuteWithRetryAsync(() => getReq.ExecuteAsync(ct), ct).ConfigureAwait(false);
            if (current == null)
                return;

            var targetFolderId = await EnsureFolderByPathAsync(newParentFolderPath, ct).ConfigureAwait(false);
            var prevParents = current.Parents != null ? string.Join(",", current.Parents) : string.Empty;

            var updateReq = _service.Files.Update(new DriveFile(), fileId);
            updateReq.SupportsAllDrives = true;
            updateReq.AddParents = targetFolderId;
            if (!string.IsNullOrEmpty(prevParents))
                updateReq.RemoveParents = prevParents;
            updateReq.Fields = "id,parents";

            await ExecuteWithRetryAsync(() => updateReq.ExecuteAsync(ct), ct).ConfigureAwait(false);
        }

        private async Task<DriveFile?> FindChildAsync(string parentId, string name, bool onlyFolder, CancellationToken ct)
        {
            var req = _service.Files.List();
            req.SupportsAllDrives = true;
            req.IncludeItemsFromAllDrives = true;
            var folderClause = onlyFolder ? $" and mimeType = '{FolderMimeType}'" : "";
            req.Q = $"'{parentId}' in parents and name = '{EscapeQueryValue(name)}' and trashed = false{folderClause}";
            req.Fields = $"files({DefaultFileFields})";
            req.PageSize = 5;

            var res = await ExecuteWithRetryAsync(() => req.ExecuteAsync(ct), ct).ConfigureAwait(false);
            return res.Files?.FirstOrDefault();
        }

        private bool TryBuildRelativePath(DriveFile file, Dictionary<string, DriveFile> byId, out string relativePath)
        {
            var parts = new Stack<string>();
            var current = file;
            var guard = 0;

            while (current != null && guard++ < 64)
            {
                parts.Push(current.Name);
                var parentId = current.Parents?.FirstOrDefault();
                if (string.IsNullOrEmpty(parentId))
                {
                    relativePath = string.Empty;
                    return false;
                }

                if (parentId == _vaultRootFolderId)
                {
                    relativePath = string.Join("/", parts);
                    return true;
                }

                if (!byId.TryGetValue(parentId!, out current))
                {
                    relativePath = string.Empty;
                    return false;
                }
            }

            relativePath = string.Empty;
            return false;
        }

        private static RemoteItem MapToRemoteItem(DriveFile f, string relativePath)
        {
            var props = f.AppProperties;
            var state = props != null && props.TryGetValue("pdmState", out var st)
                ? WorkflowStateExtensions.ParseOrDefault(st)
                : WorkflowState.Calismada;
            var rev = props != null && props.TryGetValue("pdmRev", out var rv) && !string.IsNullOrWhiteSpace(rv)
                ? rv
                : "00";
            var ver = props != null && props.TryGetValue("pdmVer", out var vr) && int.TryParse(vr, out var parsedVer)
                ? parsedVer
                : 1;
            var checkInBy = props != null && props.TryGetValue("pdmCheckInBy", out var cb) ? cb : string.Empty;
            var approvedBy = props != null && props.TryGetValue("pdmApprovedBy", out var ab) ? ab : string.Empty;
            DateTime? approvedAt = null;
            if (props != null && props.TryGetValue("pdmApprovedAt", out var aa) &&
                DateTime.TryParse(aa, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var parsedDt))
            {
                approvedAt = parsedDt;
            }

            return new RemoteItem
            {
                FileId = f.Id,
                Name = f.Name,
                ParentId = f.Parents?.FirstOrDefault() ?? string.Empty,
                RelativePath = VaultPathResolver.Normalize(relativePath),
                IsFolder = string.Equals(f.MimeType, FolderMimeType, StringComparison.OrdinalIgnoreCase),
                IsTrashed = f.Trashed == true,
                Md5Checksum = f.Md5Checksum ?? string.Empty,
                Size = f.Size ?? 0,
                ModifiedTimeUtc = f.ModifiedTimeDateTimeOffset?.UtcDateTime ?? DateTime.UtcNow,
                HeadRevisionId = f.HeadRevisionId ?? f.Md5Checksum ?? string.Empty,
                State = state,
                Revision = rev,
                Version = ver,
                LastCheckInBy = checkInBy,
                ApprovedBy = approvedBy,
                ApprovedAtUtc = approvedAt
            };
        }

        private static LockRecord MapToLockRecord(DriveFile f)
        {
            var p = f.AppProperties;
            var created = f.CreatedTimeDateTimeOffset?.UtcDateTime ?? DateTime.UtcNow;
            if (p != null && p.TryGetValue("pdmLockUtc", out var utcStr) &&
                DateTime.TryParse(utcStr, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var parsedUtc))
            {
                created = parsedUtc;
            }

            return new LockRecord
            {
                LockId = f.Id,
                FileId = p != null && p.TryGetValue("pdmLockTarget", out var t) ? t : string.Empty,
                RelativePath = p != null && p.TryGetValue("pdmLockPath", out var rp) ? rp : string.Empty,
                OwnerEmail = p != null && p.TryGetValue("pdmLockEmail", out var em) ? em : string.Empty,
                OwnerDisplayName = p != null && p.TryGetValue("pdmLockName", out var nm) ? nm : string.Empty,
                MachineName = p != null && p.TryGetValue("pdmLockMachine", out var mc) ? mc : string.Empty,
                CreatedTimeUtc = created
            };
        }

        private static IDictionary<string, string> BuildAppProperties(
            WorkflowState state,
            string revision,
            int version,
            string? checkInByEmail,
            string? approvedByEmail,
            DateTime? approvedAtUtc)
        {
            var dict = new Dictionary<string, string>
            {
                ["pdmState"] = state.ToString(),
                ["pdmRev"] = string.IsNullOrWhiteSpace(revision) ? "00" : revision,
                ["pdmVer"] = version.ToString(CultureInfo.InvariantCulture)
            };

            if (checkInByEmail != null)
                dict["pdmCheckInBy"] = checkInByEmail;
            if (approvedByEmail != null)
                dict["pdmApprovedBy"] = approvedByEmail;
            if (approvedAtUtc.HasValue)
                dict["pdmApprovedAt"] = approvedAtUtc.Value.ToString("O", CultureInfo.InvariantCulture);

            return dict;
        }

        private static string EscapeQueryValue(string value) =>
            value.Replace("\\", "\\\\").Replace("'", "\\'");

        private static async Task<T> ExecuteWithRetryAsync<T>(Func<Task<T>> operation, CancellationToken ct)
        {
            int attempt = 0;
            int delayMs = 500;

            while (true)
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    return await operation().ConfigureAwait(false);
                }
                catch (GoogleApiException ex) when (
                    attempt < 4 &&
                    ((int)ex.HttpStatusCode == 429 || (int)ex.HttpStatusCode >= 500))
                {
                    attempt++;
                    await Task.Delay(delayMs, ct).ConfigureAwait(false);
                    delayMs *= 2;
                }
            }
        }
    }
}
