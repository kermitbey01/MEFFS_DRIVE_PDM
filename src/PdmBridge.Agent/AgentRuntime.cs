using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using PdmBridge.Core.Auth;
using PdmBridge.Core.Models;
using PdmBridge.Core.Remote;
using PdmBridge.Core.State;
using PdmBridge.Core.Sync;
using PdmBridge.Core.Vault;
using PdmBridge.Core.Workflow;
using PdmBridge.Ipc;

namespace PdmBridge.Agent
{
    public sealed class AgentRuntime : IDisposable
    {
        private ClientSettings _clientSettings;
        private VaultConfig _vaultConfig;
        private readonly LocalStateDb _db;
        private IRemoteStore? _remote;
        private SyncEngine? _syncEngine;
        private LockService? _lockService;
        private VersionArchive? _versionArchive;
        private CheckInService? _checkInService;
        private WorkflowEngine? _workflowEngine;
        private VaultSetup? _vaultSetup;
        private VaultBackupService? _backupService;
        private StorageMonitor? _storageMonitor;
        private readonly PipeServer _pipeServer;
        private UserIdentity _currentUser;

        public event EventHandler<SyncSummary>? SyncCompleted;
        public event EventHandler<string>? NotificationRaised;
        public event EventHandler<string>? ShowHistoryRequested;
        public event EventHandler? ShowExplorerRequested;

        public ClientSettings ClientSettings => _clientSettings;
        public VaultConfig VaultConfig => _vaultConfig;
        public LocalStateDb Db => _db;
        public UserIdentity CurrentUser => _currentUser;
        public IRemoteStore? Remote => _remote;
        public SyncEngine? SyncEngine => _syncEngine;
        public LockService? LockService => _lockService;
        public VersionArchive? VersionArchive => _versionArchive;
        public CheckInService? CheckInService => _checkInService;
        public WorkflowEngine? WorkflowEngine => _workflowEngine;
        public VaultSetup? VaultSetup => _vaultSetup;
        public VaultBackupService? BackupService => _backupService;
        public StorageMonitor? StorageMonitor => _storageMonitor;
        public bool IsConnected => _remote != null && (_syncEngine == null || !_syncEngine.IsOffline);

        public AgentRuntime(ClientSettings settings)
        {
            _clientSettings = settings ?? throw new ArgumentNullException(nameof(settings));
            _vaultConfig = VaultConfig.CreateDefault();
            _db = new LocalStateDb(ClientSettings.DefaultStateDbPath);
            _currentUser = new UserIdentity
            {
                Email = string.IsNullOrWhiteSpace(settings.ConfiguredUserEmail) ? "yerel@kullanici" : settings.ConfiguredUserEmail,
                DisplayName = string.IsNullOrWhiteSpace(settings.ConfiguredUserDisplayName) ? Environment.UserName : settings.ConfiguredUserDisplayName,
                MachineName = Environment.MachineName
            };

            _pipeServer = new PipeServer(HandleIpcRequestAsync);
            _pipeServer.Start();
        }

        public async Task<bool> InitializeAndStartSyncAsync(CancellationToken ct)
        {
            if (!_clientSettings.IsConfigured)
                return false;

            IAuthProvider authProvider;
            if (_clientSettings.AuthMode == AuthMode.ServiceAccount)
            {
                authProvider = new ServiceAccountProvider(_clientSettings.ServiceAccountJsonPath, _currentUser);
            }
            else
            {
                authProvider = new OAuthUserProvider(
                    _clientSettings.ClientSecretsFilePath,
                    _clientSettings.OAuthClientId,
                    _clientSettings.OAuthClientSecret);
            }

            var driveService = await authProvider.CreateDriveServiceAsync(ct).ConfigureAwait(false);
            _currentUser = await authProvider.GetCurrentUserAsync(driveService, ct).ConfigureAwait(false);

            if (!string.IsNullOrWhiteSpace(_clientSettings.ConfiguredUserDisplayName))
                _currentUser.DisplayName = _clientSettings.ConfiguredUserDisplayName;

            _clientSettings.ConfiguredUserEmail = _currentUser.Email;
            _clientSettings.Save();

            _remote = new GoogleDriveStore(
                driveService,
                _clientSettings.VaultRootFolderId,
                _clientSettings.SharedDriveId,
                _vaultConfig.SystemFolder);

            try
            {
                await _remote.RegisterUserAsync(_currentUser, ct).ConfigureAwait(false);
            }
            catch
            {
                // Ignore transient user registration errors
            }

            var loadedCfg = await _remote.TryLoadVaultConfigAsync(ct).ConfigureAwait(false);
            if (loadedCfg != null)
            {
                bool requireSig = !string.IsNullOrWhiteSpace(_clientSettings.TrustedAdminPublicKeyXml) ||
                                  !string.IsNullOrWhiteSpace(loadedCfg.AdminSignature);

                if (!requireSig || VaultSecurity.VerifyVaultConfigSignature(loadedCfg, _clientSettings.TrustedAdminPublicKeyXml))
                {
                    _vaultConfig = loadedCfg;
                    if (string.IsNullOrWhiteSpace(_clientSettings.TrustedAdminPublicKeyXml) &&
                        !string.IsNullOrWhiteSpace(loadedCfg.AdminPublicKeyXml))
                    {
                        _clientSettings.TrustedAdminPublicKeyXml = loadedCfg.AdminPublicKeyXml;
                        _clientSettings.Save();
                    }
                }
                else
                {
                    NotificationRaised?.Invoke(
                        this,
                        "🚨 GÜVENLİK UYARISI: Drive'daki vault.json / rol dosyası Yönetici dijital imzası olmadan değiştirilmiş! Değişiklik reddedildi.");
                }
            }

            var resolver = new VaultPathResolver(_vaultConfig);
            _versionArchive = new VersionArchive(_remote, resolver);
            _lockService = new LockService(
                _remote,
                _db,
                _clientSettings.LocalVaultPath,
                _currentUser,
                TimeSpan.FromMilliseconds(_vaultConfig.SettleDelayMs));
            _checkInService = new CheckInService(
                _remote,
                _db,
                _versionArchive,
                _clientSettings.LocalVaultPath,
                _currentUser,
                _vaultConfig);
            _workflowEngine = new WorkflowEngine(
                _remote,
                _db,
                _versionArchive,
                _clientSettings.LocalVaultPath,
                _currentUser,
                _vaultConfig);
            _vaultSetup = new VaultSetup(_remote);
            _backupService = new VaultBackupService(_remote);
            _storageMonitor = new StorageMonitor(_remote);

            _syncEngine?.Dispose();
            _syncEngine = new SyncEngine(
                _remote,
                _db,
                _clientSettings.LocalVaultPath,
                _currentUser,
                _vaultConfig,
                _clientSettings.TrustedAdminPublicKeyXml);

            _syncEngine.SyncCompleted += (s, sum) =>
            {
                _vaultConfig = _syncEngine.Config;
                _checkInService?.UpdateConfiguration(_vaultConfig, _currentUser);
                _workflowEngine?.UpdateConfiguration(_vaultConfig, _currentUser);
                SyncCompleted?.Invoke(this, sum);
            };
            _syncEngine.NotificationRaised += (s, msg) => NotificationRaised?.Invoke(this, msg);

            _syncEngine.StartBackgroundLoop();
            return true;
        }

        public void ApplyUpdatedSettings(ClientSettings newSettings, VaultConfig? newVaultConfig = null)
        {
            _clientSettings = newSettings;
            _clientSettings.Save();
            if (newVaultConfig != null)
            {
                _vaultConfig = newVaultConfig;
                _syncEngine?.UpdateConfiguration(_vaultConfig, _currentUser);
                _checkInService?.UpdateConfiguration(_vaultConfig, _currentUser);
                _workflowEngine?.UpdateConfiguration(_vaultConfig, _currentUser);
            }
        }

        public async Task<IpcResponse> HandleIpcRequestAsync(IpcRequest req, CancellationToken ct)
        {
            var resp = new IpcResponse
            {
                IsOffline = _syncEngine?.IsOffline ?? true,
                CurrentUserEmail = _currentUser.Email,
                CurrentUserDisplayName = _currentUser.EffectiveName,
                LocalVaultRoot = _clientSettings.LocalVaultPath
            };

            if (req.Command == IpcCommandType.ShowExplorerWindow)
            {
                ShowExplorerRequested?.Invoke(this, EventArgs.Empty);
                resp.Success = true;
                resp.Message = "Kasa Gezgini açıldı.";
                return resp;
            }

            if (req.Command == IpcCommandType.ShowHistoryDialog)
            {
                var target = req.FilePaths.FirstOrDefault() ?? string.Empty;
                ShowHistoryRequested?.Invoke(this, target);
                resp.Success = true;
                resp.Message = "Geçmiş penceresi açıldı.";
                return resp;
            }

            if (_remote == null || _syncEngine == null || _lockService == null || _checkInService == null || _workflowEngine == null)
            {
                if (req.Command == IpcCommandType.GetStatus)
                {
                    PopulateFileStatuses(req.FilePaths, resp);
                    resp.Success = true;
                    resp.Message = "Çevrimdışı önbellek durumu.";
                    return resp;
                }

                resp.Success = false;
                resp.Message = "PDM Bridge henüz Google Drive'a bağlı değil. Lütfen Kasa Ayarları'ndan bağlantıyı yapılandırın.";
                return resp;
            }

            var messages = new List<string>();
            bool allOk = true;

            switch (req.Command)
            {
                case IpcCommandType.GetStatus:
                    PopulateFileStatuses(req.FilePaths, resp);
                    resp.Success = true;
                    break;

                case IpcCommandType.SyncNow:
                {
                    var sum = await _syncEngine.RunFullSyncAsync(ct).ConfigureAwait(false);
                    resp.Success = !sum.IsOffline;
                    resp.Message = sum.IsOffline
                        ? $"Senkron hatası (Çevrimdışı): {sum.ErrorMessage}"
                        : $"Senkron tamamlandı ({sum.DownloadedCount} dosya indirildi).";
                    break;
                }

                case IpcCommandType.CheckOut:
                {
                    if (_syncEngine.IsOffline)
                    {
                        resp.Success = false;
                        resp.Message = "Çevrimdışı modda yeni Check-out yapılamaz (önceden check-out edilmiş dosyaları düzenleyebilirsiniz).";
                        return resp;
                    }

                    foreach (var rawPath in req.FilePaths)
                    {
                        var rel = ToRelativePath(rawPath);
                        if (string.IsNullOrEmpty(rel)) continue;
                        var vf = _db.GetByRelativePath(rel!);
                        if (vf == null)
                        {
                            allOk = false;
                            messages.Add($"{rel}: Kasada bulunamadı.");
                            continue;
                        }
                        var res = await _lockService.TryAcquireAsync(vf, ct).ConfigureAwait(false);
                        if (!res.IsSuccess) allOk = false;
                        messages.Add($"{Path.GetFileName(rel)}: {res.Message}");
                    }
                    PopulateFileStatuses(req.FilePaths, resp);
                    resp.Success = allOk;
                    resp.Message = string.Join("\n", messages);
                    break;
                }

                case IpcCommandType.CheckIn:
                {
                    if (_syncEngine.IsOffline)
                    {
                        resp.Success = false;
                        resp.Message = "Çevrimdışı modda Check-in yapılamaz. İnternet bağlantısı geldiğinde tekrar deneyin.";
                        return resp;
                    }

                    var refRels = req.ReferencePaths
                        .Select(ToRelativePath)
                        .Where(r => !string.IsNullOrEmpty(r))
                        .Cast<string>()
                        .ToList();

                    foreach (var rawPath in req.FilePaths)
                    {
                        var rel = ToRelativePath(rawPath);
                        if (string.IsNullOrEmpty(rel)) continue;
                        var res = await _checkInService.CheckInAsync(rel!, req.Comment, refRels, ct).ConfigureAwait(false);
                        if (!res.IsSuccess) allOk = false;
                        messages.Add($"{Path.GetFileName(rel)}: {res.Message}");
                    }
                    PopulateFileStatuses(req.FilePaths, resp);
                    resp.Success = allOk;
                    resp.Message = string.Join("\n", messages);
                    break;
                }

                case IpcCommandType.UndoCheckOut:
                {
                    foreach (var rawPath in req.FilePaths)
                    {
                        var rel = ToRelativePath(rawPath);
                        if (string.IsNullOrEmpty(rel)) continue;
                        try
                        {
                            await _lockService.UndoCheckOutAsync(rel!, ct).ConfigureAwait(false);
                            messages.Add($"{Path.GetFileName(rel)}: Check-out iptal edildi.");
                        }
                        catch (Exception ex)
                        {
                            allOk = false;
                            messages.Add($"{Path.GetFileName(rel)}: {ex.Message}");
                        }
                    }
                    PopulateFileStatuses(req.FilePaths, resp);
                    resp.Success = allOk;
                    resp.Message = string.Join("\n", messages);
                    break;
                }

                case IpcCommandType.GetLatest:
                {
                    foreach (var rawPath in req.FilePaths)
                    {
                        var rel = ToRelativePath(rawPath);
                        if (string.IsNullOrEmpty(rel)) continue;
                        try
                        {
                            await _syncEngine.GetLatestForFileAsync(rel!, ct).ConfigureAwait(false);
                            messages.Add($"{Path.GetFileName(rel)}: Son sürüm indirildi.");
                        }
                        catch (Exception ex)
                        {
                            allOk = false;
                            messages.Add($"{Path.GetFileName(rel)}: {ex.Message}");
                        }
                    }
                    PopulateFileStatuses(req.FilePaths, resp);
                    resp.Success = allOk;
                    resp.Message = string.Join("\n", messages);
                    break;
                }

                case IpcCommandType.Transition:
                {
                    var batchRels = req.FilePaths
                        .Select(ToRelativePath)
                        .Where(r => !string.IsNullOrEmpty(r))
                        .Cast<string>()
                        .ToList();

                    foreach (var rel in batchRels)
                    {
                        var res = await _workflowEngine.ExecuteTransitionAsync(
                            rel,
                            req.TransitionAction,
                            req.Comment,
                            batchRels,
                            ct).ConfigureAwait(false);

                        if (!res.IsSuccess) allOk = false;
                        messages.Add($"{Path.GetFileName(rel)}: {res.Message}");
                    }
                    PopulateFileStatuses(req.FilePaths, resp);
                    resp.Success = allOk;
                    resp.Message = string.Join("\n", messages);
                    break;
                }

                case IpcCommandType.GetHistory:
                {
                    var first = req.FilePaths.FirstOrDefault();
                    var rel = first != null ? ToRelativePath(first) : null;
                    if (string.IsNullOrEmpty(rel))
                    {
                        resp.Success = false;
                        resp.Message = "Geçmişi görüntülenecek dosya belirtilmedi.";
                        break;
                    }
                    var vf = _db.GetByRelativePath(rel!);
                    if (vf == null || string.IsNullOrEmpty(vf.FileId))
                    {
                        resp.Success = false;
                        resp.Message = "Dosya henüz kasada değil.";
                        break;
                    }
                    var hist = await _remote.GetHistoryAsync(vf.FileId, ct).ConfigureAwait(false);
                    resp.HistoryEntries.AddRange(hist);
                    resp.Success = true;
                    break;
                }
            }

            return resp;
        }

        public string? ToRelativePath(string fullOrRelativePath)
        {
            if (string.IsNullOrWhiteSpace(fullOrRelativePath))
                return null;

            if (_syncEngine != null)
                return _syncEngine.TryGetRelativePath(fullOrRelativePath);

            var root = Path.GetFullPath(_clientSettings.LocalVaultPath)
                .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            if (Path.IsPathRooted(fullOrRelativePath))
            {
                var full = Path.GetFullPath(fullOrRelativePath);
                if (full.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                    return VaultPathResolver.Normalize(full.Substring(root.Length + 1));
                return null;
            }
            return VaultPathResolver.Normalize(fullOrRelativePath);
        }

        private void PopulateFileStatuses(IEnumerable<string> paths, IpcResponse resp)
        {
            var requested = paths?.ToList() ?? new List<string>();
            if (requested.Count == 0)
            {
                foreach (var vf in _db.GetAllFiles())
                {
                    resp.FileStatuses.Add(MapToStatusDto(vf));
                }
                return;
            }

            foreach (var raw in requested)
            {
                var rel = ToRelativePath(raw);
                if (string.IsNullOrEmpty(rel))
                    continue;

                var vf = _db.GetByRelativePath(rel!);
                if (vf != null)
                {
                    resp.FileStatuses.Add(MapToStatusDto(vf));
                }
                else
                {
                    var full = Path.Combine(_clientSettings.LocalVaultPath, rel!.Replace('/', Path.DirectorySeparatorChar));
                    resp.FileStatuses.Add(new IpcFileStatusDto
                    {
                        RelativePath = rel,
                        FullLocalPath = full,
                        State = WorkflowState.Calismada,
                        Revision = _vaultConfig.InitialRevision,
                        Version = 0,
                        IsUpToDate = true,
                        SyncStatus = File.Exists(full) ? LocalSyncStatus.LocalOnly : LocalSyncStatus.MissingLocal
                    });
                }
            }
        }

        private IpcFileStatusDto MapToStatusDto(VaultFile vf)
        {
            var full = Path.Combine(_clientSettings.LocalVaultPath, vf.RelativePath.Replace('/', Path.DirectorySeparatorChar));
            bool lockedByMe = vf.IsLockedBy(_currentUser.Email);
            bool lockedByOther = vf.IsLocked && !lockedByMe;
            bool upToDate = string.IsNullOrEmpty(vf.RemoteRevisionId) ||
                            string.Equals(vf.BaseRevisionId, vf.RemoteRevisionId, StringComparison.Ordinal);

            return new IpcFileStatusDto
            {
                RelativePath = vf.RelativePath,
                FullLocalPath = full,
                FileId = vf.FileId,
                State = vf.State,
                Revision = vf.Revision,
                Version = vf.Version,
                LockOwnerEmail = vf.LockOwnerEmail,
                LockOwnerDisplayName = vf.LockOwnerDisplayName,
                IsLockedByMe = lockedByMe,
                IsLockedByOther = lockedByOther,
                IsUpToDate = upToDate,
                ApprovedBy = vf.ApprovedBy,
                ApprovedAtUtc = vf.ApprovedAtUtc,
                SyncStatus = vf.Status
            };
        }

        public void Dispose()
        {
            _pipeServer.Dispose();
            _syncEngine?.Dispose();
            _db.Dispose();
        }
    }
}
