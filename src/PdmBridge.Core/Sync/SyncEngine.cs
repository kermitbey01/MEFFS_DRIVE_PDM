using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using PdmBridge.Core.Models;
using PdmBridge.Core.Remote;
using PdmBridge.Core.State;
using PdmBridge.Core.Vault;

namespace PdmBridge.Core.Sync
{
    public sealed class SyncSummary
    {
        public int DownloadedCount { get; set; }
        public int ConflictCount { get; set; }
        public int DeletedCount { get; set; }
        public int LocalOnlyCount { get; set; }
        public bool IsOffline { get; set; }
        public string? ErrorMessage { get; set; }
    }

    public sealed class SyncEngine : IDisposable
    {
        private readonly IRemoteStore _remote;
        private readonly LocalStateDb _db;
        private readonly string _localVaultRoot;
        private UserIdentity _currentUser;
        private VaultConfig _config;
        private VaultPathResolver _pathResolver;
        private string? _trustedAdminPublicKeyXml;
        private readonly SemaphoreSlim _syncMutex = new SemaphoreSlim(1, 1);
        private CancellationTokenSource? _loopCts;
        private FileSystemWatcher? _watcher;

        public event EventHandler<SyncSummary>? SyncCompleted;
        public event EventHandler<string>? NotificationRaised;
        public event EventHandler<bool>? ConnectivityChanged;

        public bool IsOffline { get; private set; }
        public VaultConfig Config => _config;
        public VaultPathResolver PathResolver => _pathResolver;
        public string LocalVaultRoot => _localVaultRoot;

        public SyncEngine(
            IRemoteStore remote,
            LocalStateDb db,
            string localVaultRoot,
            UserIdentity currentUser,
            VaultConfig config,
            string? trustedAdminPublicKeyXml = null)
        {
            _remote = remote ?? throw new ArgumentNullException(nameof(remote));
            _db = db ?? throw new ArgumentNullException(nameof(db));
            _localVaultRoot = localVaultRoot ?? throw new ArgumentNullException(nameof(localVaultRoot));
            _currentUser = currentUser ?? throw new ArgumentNullException(nameof(currentUser));
            _config = config ?? VaultConfig.CreateDefault();
            _pathResolver = new VaultPathResolver(_config);
            _trustedAdminPublicKeyXml = trustedAdminPublicKeyXml;

            Directory.CreateDirectory(_localVaultRoot);
        }

        public void UpdateConfiguration(VaultConfig newConfig, UserIdentity? newUser = null)
        {
            _config = newConfig ?? throw new ArgumentNullException(nameof(newConfig));
            _pathResolver = new VaultPathResolver(_config);
            if (newUser != null)
                _currentUser = newUser;
        }

        public async Task<SyncSummary> RunFullSyncAsync(CancellationToken ct)
        {
            await _syncMutex.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                var remoteCfg = await _remote.TryLoadVaultConfigAsync(ct).ConfigureAwait(false);
                if (remoteCfg != null)
                {
                    bool requireSignature = !string.IsNullOrWhiteSpace(_trustedAdminPublicKeyXml) ||
                                            !string.IsNullOrWhiteSpace(remoteCfg.AdminSignature);

                    if (requireSignature && !VaultSecurity.VerifyVaultConfigSignature(remoteCfg, _trustedAdminPublicKeyXml))
                    {
                        NotificationRaised?.Invoke(
                            this,
                            "🚨 GÜVENLİK UYARISI: Drive'daki vault.json (rol ve klasör ayarları) Yönetici imzası olmadan değiştirilmiş! Yetkisiz değişiklik reddedildi.");
                    }
                    else
                    {
                        _config = remoteCfg;
                        _pathResolver = new VaultPathResolver(_config);
                        if (string.IsNullOrWhiteSpace(_trustedAdminPublicKeyXml) && !string.IsNullOrWhiteSpace(remoteCfg.AdminPublicKeyXml))
                            _trustedAdminPublicKeyXml = remoteCfg.AdminPublicKeyXml;
                    }
                }

                var startToken = await _remote.GetStartPageTokenAsync(ct).ConfigureAwait(false);
                var remoteTree = await _remote.ListTreeAsync(ct).ConfigureAwait(false);
                var activeLocks = await _remote.ListAllLocksAsync(ct).ConfigureAwait(false);
                var dbFiles = _db.GetAllFiles();
                var localFiles = ScanLocalFiles(dbFiles);

                var actions = SyncPlanner.Plan(
                    remoteTree,
                    activeLocks,
                    localFiles,
                    dbFiles,
                    _currentUser,
                    _pathResolver);

                var summary = await ApplyActionsAsync(actions, ct).ConfigureAwait(false);
                _db.SetMeta("changesPageToken", startToken);
                _db.SetMeta("lastSyncUtc", DateTime.UtcNow.ToString("O"));

                SetOfflineState(false);
                SyncCompleted?.Invoke(this, summary);
                return summary;
            }
            catch (Exception ex) when (!(ex is OperationCanceledException))
            {
                SetOfflineState(true);
                var errSummary = new SyncSummary
                {
                    IsOffline = true,
                    ErrorMessage = ex.Message
                };
                SyncCompleted?.Invoke(this, errSummary);
                return errSummary;
            }
            finally
            {
                _syncMutex.Release();
            }
        }

        public async Task<SyncSummary> PollChangesAsync(CancellationToken ct)
        {
            var token = _db.GetMeta("changesPageToken");
            if (string.IsNullOrEmpty(token))
                return await RunFullSyncAsync(ct).ConfigureAwait(false);

            await _syncMutex.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                var batch = await _remote.GetChangesAsync(token!, ct).ConfigureAwait(false);
                // Perform full tree reconciliation whenever changes arrive or locks change
                var remoteTree = await _remote.ListTreeAsync(ct).ConfigureAwait(false);
                var activeLocks = await _remote.ListAllLocksAsync(ct).ConfigureAwait(false);
                var dbFiles = _db.GetAllFiles();
                var localFiles = ScanLocalFiles(dbFiles);

                var actions = SyncPlanner.Plan(
                    remoteTree,
                    activeLocks,
                    localFiles,
                    dbFiles,
                    _currentUser,
                    _pathResolver);

                var summary = await ApplyActionsAsync(actions, ct).ConfigureAwait(false);
                if (!string.IsNullOrEmpty(batch.NextPageToken))
                    _db.SetMeta("changesPageToken", batch.NextPageToken);
                _db.SetMeta("lastSyncUtc", DateTime.UtcNow.ToString("O"));

                SetOfflineState(false);
                SyncCompleted?.Invoke(this, summary);
                return summary;
            }
            catch (Exception ex) when (!(ex is OperationCanceledException))
            {
                SetOfflineState(true);
                var errSummary = new SyncSummary
                {
                    IsOffline = true,
                    ErrorMessage = ex.Message
                };
                SyncCompleted?.Invoke(this, errSummary);
                return errSummary;
            }
            finally
            {
                _syncMutex.Release();
            }
        }

        public async Task GetLatestForFileAsync(string relativePath, CancellationToken ct)
        {
            var norm = VaultPathResolver.Normalize(relativePath);
            var item = await _remote.GetFileByRelativePathAsync(norm, ct).ConfigureAwait(false)
                       ?? throw new FileNotFoundException($"Dosya Drive'da bulunamadı: {norm}");

            var locks = await _remote.ListLocksAsync(item.FileId, ct).ConfigureAwait(false);
            var activeLock = locks.OrderBy(l => l.CreatedTimeUtc).FirstOrDefault();
            bool lockedByMe = activeLock != null &&
                              string.Equals(activeLock.OwnerEmail, _currentUser.Email, StringComparison.OrdinalIgnoreCase);

            var fullLocalPath = GetFullLocalPath(norm);
            await DownloadFileToDiskAsync(item.FileId, fullLocalPath, editable: lockedByMe && item.State == WorkflowState.Calismada, ct)
                .ConfigureAwait(false);

            var fi = new FileInfo(fullLocalPath);
            var md5 = ComputeFileMd5(fullLocalPath);
            var revId = string.IsNullOrEmpty(item.HeadRevisionId) ? md5 : item.HeadRevisionId;

            _db.UpsertFile(new VaultFile
            {
                FileId = item.FileId,
                RelativePath = norm,
                BaseRevisionId = revId,
                RemoteRevisionId = revId,
                Md5 = md5,
                LocalMtimeTicks = fi.LastWriteTimeUtc.Ticks,
                Size = fi.Length,
                LockId = activeLock?.LockId ?? string.Empty,
                LockOwnerEmail = activeLock?.OwnerEmail ?? string.Empty,
                LockOwnerDisplayName = activeLock?.OwnerDisplayName ?? string.Empty,
                LockMachine = activeLock?.MachineName ?? string.Empty,
                State = item.State,
                Revision = item.Revision,
                Version = item.Version,
                LastCheckInBy = item.LastCheckInBy,
                ApprovedBy = item.ApprovedBy,
                ApprovedAtUtc = item.ApprovedAtUtc,
                LastUpdatedUtc = item.ModifiedTimeUtc,
                Status = lockedByMe
                    ? LocalSyncStatus.CheckedOutByMe
                    : (activeLock != null ? LocalSyncStatus.CheckedOutByOther : LocalSyncStatus.Synced)
            });
        }

        public void StartBackgroundLoop()
        {
            StopBackgroundLoop();
            _loopCts = new CancellationTokenSource();
            var ct = _loopCts.Token;

            _watcher = new FileSystemWatcher(_localVaultRoot)
            {
                IncludeSubdirectories = true,
                EnableRaisingEvents = true
            };
            _watcher.Created += (_, e) => OnLocalFsCreated(e.FullPath);

            _ = Task.Run(async () =>
            {
                await RunFullSyncAsync(ct).ConfigureAwait(false);
                while (!ct.IsCancellationRequested)
                {
                    var delaySec = Math.Max(5, _config.PollSeconds);
                    await Task.Delay(TimeSpan.FromSeconds(delaySec), ct).ConfigureAwait(false);
                    await PollChangesAsync(ct).ConfigureAwait(false);
                }
            }, ct);
        }

        public void StopBackgroundLoop()
        {
            try
            {
                _watcher?.Dispose();
                _watcher = null;
                _loopCts?.Cancel();
                _loopCts?.Dispose();
                _loopCts = null;
            }
            catch
            {
                // Ignore cleanup exceptions
            }
        }

        public string GetFullLocalPath(string relativePath)
        {
            var norm = VaultPathResolver.Normalize(relativePath);
            return Path.Combine(_localVaultRoot, norm.Replace('/', Path.DirectorySeparatorChar));
        }

        public string? TryGetRelativePath(string fullOrRelativePath)
        {
            if (string.IsNullOrWhiteSpace(fullOrRelativePath))
                return null;

            var fullRoot = Path.GetFullPath(_localVaultRoot).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            if (Path.IsPathRooted(fullOrRelativePath))
            {
                var fullCandidate = Path.GetFullPath(fullOrRelativePath);
                if (!fullCandidate.StartsWith(fullRoot + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                    return null;

                var rel = fullCandidate.Substring(fullRoot.Length + 1);
                return VaultPathResolver.Normalize(rel);
            }

            return VaultPathResolver.Normalize(fullOrRelativePath);
        }

        private async Task<SyncSummary> ApplyActionsAsync(IReadOnlyList<SyncAction> actions, CancellationToken ct)
        {
            var summary = new SyncSummary();
            var maxParallel = Math.Max(1, _config.MaxParallelDownloads);
            using var downloadLimiter = new SemaphoreSlim(maxParallel, maxParallel);

            var downloadActions = actions.Where(a => a.Type == SyncActionType.Download).ToList();
            var downloadTasks = downloadActions.Select(async action =>
            {
                await downloadLimiter.WaitAsync(ct).ConfigureAwait(false);
                try
                {
                    var fullPath = GetFullLocalPath(action.RelativePath);
                    bool editable = action.UpdatedVaultFile.Status == LocalSyncStatus.CheckedOutByMe &&
                                    action.UpdatedVaultFile.State == WorkflowState.Calismada;

                    await DownloadFileToDiskAsync(action.UpdatedVaultFile.FileId, fullPath, editable, ct).ConfigureAwait(false);

                    var fi = new FileInfo(fullPath);
                    action.UpdatedVaultFile.Md5 = ComputeFileMd5(fullPath);
                    action.UpdatedVaultFile.LocalMtimeTicks = fi.LastWriteTimeUtc.Ticks;
                    action.UpdatedVaultFile.Size = fi.Length;
                    _db.UpsertFile(action.UpdatedVaultFile);

                    NotificationRaised?.Invoke(this,
                        $"Güncellendi: {action.RelativePath} ({action.UpdatedVaultFile.FormattedRevVer})");
                }
                finally
                {
                    downloadLimiter.Release();
                }
            });

            await Task.WhenAll(downloadTasks).ConfigureAwait(false);
            summary.DownloadedCount = downloadActions.Count;

            foreach (var action in actions.Where(a => a.Type != SyncActionType.Download))
            {
                var fullPath = GetFullLocalPath(action.RelativePath);
                switch (action.Type)
                {
                    case SyncActionType.Conflict:
                    {
                        summary.ConflictCount++;
                        if (File.Exists(fullPath))
                        {
                            var conflictPath = BuildConflictFilePath(fullPath, _currentUser.EffectiveName);
                            SetFileReadOnly(fullPath, false);
                            File.Copy(fullPath, conflictPath, overwrite: true);

                            if (action.Remote != null)
                            {
                                await DownloadFileToDiskAsync(action.Remote.FileId, fullPath, editable: false, ct)
                                    .ConfigureAwait(false);
                                var fi = new FileInfo(fullPath);
                                action.UpdatedVaultFile.Md5 = ComputeFileMd5(fullPath);
                                action.UpdatedVaultFile.LocalMtimeTicks = fi.LastWriteTimeUtc.Ticks;
                                action.UpdatedVaultFile.BaseRevisionId = action.UpdatedVaultFile.RemoteRevisionId;
                            }
                            NotificationRaised?.Invoke(this,
                                $"Çakışma korundu: {Path.GetFileName(conflictPath)} oluşturuldu.");
                        }
                        _db.UpsertFile(action.UpdatedVaultFile);
                        break;
                    }

                    case SyncActionType.DeleteLocal:
                    {
                        summary.DeletedCount++;
                        if (File.Exists(fullPath))
                        {
                            SetFileReadOnly(fullPath, false);
                            File.Delete(fullPath);
                        }
                        _db.DeleteByRelativePath(action.RelativePath);
                        break;
                    }

                    case SyncActionType.MarkLocalOnly:
                    {
                        summary.LocalOnlyCount++;
                        _db.UpsertFile(action.UpdatedVaultFile);
                        break;
                    }

                    case SyncActionType.SetReadOnly:
                    {
                        SetFileReadOnly(fullPath, true);
                        _db.UpsertFile(action.UpdatedVaultFile);
                        break;
                    }

                    case SyncActionType.ClearReadOnly:
                    {
                        SetFileReadOnly(fullPath, false);
                        _db.UpsertFile(action.UpdatedVaultFile);
                        break;
                    }

                    case SyncActionType.UpdateDbStateOnly:
                    {
                        _db.UpsertFile(action.UpdatedVaultFile);
                        break;
                    }
                }
            }

            return summary;
        }

        private async Task DownloadFileToDiskAsync(string fileId, string fullPath, bool editable, CancellationToken ct)
        {
            var dir = Path.GetDirectoryName(fullPath);
            if (!string.IsNullOrEmpty(dir))
                Directory.CreateDirectory(dir);

            var tempPath = fullPath + ".pdmtemp";
            if (File.Exists(tempPath))
            {
                SetFileReadOnly(tempPath, false);
                File.Delete(tempPath);
            }

            using (var fs = new FileStream(tempPath, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                await _remote.DownloadAsync(fileId, fs, ct).ConfigureAwait(false);
            }

            if (File.Exists(fullPath))
            {
                SetFileReadOnly(fullPath, false);
                File.Delete(fullPath);
            }

            File.Move(tempPath, fullPath);
            SetFileReadOnly(fullPath, !editable);
        }

        private IReadOnlyList<LocalDiskFile> ScanLocalFiles(IReadOnlyList<VaultFile> dbFiles)
        {
            var list = new List<LocalDiskFile>();
            if (!Directory.Exists(_localVaultRoot))
                return list;

            var dbByPath = dbFiles.ToDictionary(
                d => VaultPathResolver.Normalize(d.RelativePath),
                d => d,
                StringComparer.OrdinalIgnoreCase);

            var rootFull = Path.GetFullPath(_localVaultRoot)
                .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

            foreach (var filePath in Directory.EnumerateFiles(rootFull, "*", SearchOption.AllDirectories))
            {
                if (filePath.EndsWith(".pdmtemp", StringComparison.OrdinalIgnoreCase))
                    continue;

                var rel = VaultPathResolver.Normalize(filePath.Substring(rootFull.Length + 1));
                if (_pathResolver.IsIgnored(rel))
                    continue;

                var fi = new FileInfo(filePath);
                string md5;
                if (dbByPath.TryGetValue(rel, out var cached) &&
                    cached.LocalMtimeTicks == fi.LastWriteTimeUtc.Ticks &&
                    cached.Size == fi.Length &&
                    !string.IsNullOrEmpty(cached.Md5))
                {
                    md5 = cached.Md5;
                }
                else
                {
                    md5 = ComputeFileMd5(filePath);
                }

                list.Add(new LocalDiskFile
                {
                    RelativePath = rel,
                    Md5 = md5,
                    LastWriteTicks = fi.LastWriteTimeUtc.Ticks,
                    Size = fi.Length,
                    IsReadOnly = fi.IsReadOnly
                });
            }

            return list;
        }

        private void OnLocalFsCreated(string fullPath)
        {
            try
            {
                if (!File.Exists(fullPath) || fullPath.EndsWith(".pdmtemp", StringComparison.OrdinalIgnoreCase))
                    return;

                var rel = TryGetRelativePath(fullPath);
                if (string.IsNullOrEmpty(rel) || _pathResolver.IsIgnored(rel!))
                    return;

                var existing = _db.GetByRelativePath(rel!);
                if (existing != null)
                    return;

                var fi = new FileInfo(fullPath);
                _db.UpsertFile(new VaultFile
                {
                    FileId = string.Empty,
                    RelativePath = rel!,
                    Md5 = ComputeFileMd5(fullPath),
                    LocalMtimeTicks = fi.LastWriteTimeUtc.Ticks,
                    Size = fi.Length,
                    State = WorkflowState.Calismada,
                    Revision = _config.InitialRevision,
                    Version = 0,
                    Status = LocalSyncStatus.LocalOnly,
                    LastUpdatedUtc = DateTime.UtcNow
                });
            }
            catch
            {
                // Ignore transient file creation races
            }
        }

        private void SetOfflineState(bool offline)
        {
            if (IsOffline != offline)
            {
                IsOffline = offline;
                ConnectivityChanged?.Invoke(this, !offline);
            }
        }

        public static string BuildConflictFilePath(string originalFullPath, string userLabel)
        {
            var dir = Path.GetDirectoryName(originalFullPath) ?? string.Empty;
            var nameNoExt = Path.GetFileNameWithoutExtension(originalFullPath);
            var ext = Path.GetExtension(originalFullPath);
            var safeUser = new string((userLabel ?? "user")
                .Where(c => char.IsLetterOrDigit(c) || c == '-' || c == '_')
                .ToArray());
            if (string.IsNullOrEmpty(safeUser))
                safeUser = "user";

            var stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss");
            return Path.Combine(dir, $"{nameNoExt}.conflict-{safeUser}-{stamp}{ext}");
        }

        public static void SetFileReadOnly(string fullPath, bool readOnly)
        {
            if (!File.Exists(fullPath))
                return;

            var attrs = File.GetAttributes(fullPath);
            if (readOnly)
                File.SetAttributes(fullPath, attrs | FileAttributes.ReadOnly);
            else if ((attrs & FileAttributes.ReadOnly) != 0)
                File.SetAttributes(fullPath, attrs & ~FileAttributes.ReadOnly);
        }

        public static string ComputeFileMd5(string fullPath)
        {
            using var md5 = MD5.Create();
            using var stream = new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            var hash = md5.ComputeHash(stream);
            return BitConverter.ToString(hash).Replace("-", "").ToLowerInvariant();
        }

        public void Dispose()
        {
            StopBackgroundLoop();
            _syncMutex.Dispose();
        }
    }
}
