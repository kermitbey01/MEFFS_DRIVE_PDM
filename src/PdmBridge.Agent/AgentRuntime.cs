using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using PdmBridge.Core.Auth;
using PdmBridge.Core.Diagnostics;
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
        private MaintenanceService? _maintenanceService;
        private StorageMonitor? _storageMonitor;
        private ReferenceIndex? _referenceIndex;
        private BranchService? _branchService;
        private ConflictService? _conflictService;
        private readonly PipeServer _pipeServer;
        private UserIdentity _currentUser;

        public event EventHandler<SyncSummary>? SyncCompleted;
        public event EventHandler<string>? NotificationRaised;

        /// <summary>Kasa Gezgini'nin sağ altındaki sarı bildirimler (kullanıcı kapatana kadar kalır).</summary>
        public PdmBridge.Core.Notifications.NotificationCenter Notifications { get; } =
            new PdmBridge.Core.Notifications.NotificationCenter(Path.Combine(ClientSettings.DefaultAppDataFolder, "notifications.json"));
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
        public MaintenanceService? MaintenanceService => _maintenanceService;
        public StorageMonitor? StorageMonitor => _storageMonitor;
        /// <summary>Montaj ↔ parça kullanım dizini ("Bu montajda kullanılanlar" / "Kullanıldığı montajlar").</summary>
        public ReferenceIndex? ReferenceIndex => _referenceIndex;

        /// <summary>Parça isimlendirme listeleri (Google Sheet'ten).</summary>
        public NamingCatalogService Naming { get; } = new NamingCatalogService();

        /// <summary>
        /// Seçim ekranı için: liste, takım klasörleri, (takım verildiyse) tahmini numara. ReservePartNumber: numarayı Drive'da
        /// rezerve eder (çevrimdışıyken yapılamaz: iki kişi aynı numarayı alabilirdi).
        /// </summary>
        public async Task<IpcResponse> HandleNamingAsync(IpcRequest req, IpcResponse resp, CancellationToken ct)
        {
            var team = (req.NamingTeam ?? string.Empty).Trim().ToUpperInvariant();
            var localPaths = _db.GetAllFiles().Select(f => f.RelativePath).ToList();
            if (_remote != null)
                await Naming.RefreshAsync(_remote, _vaultConfig, force: false, ct).ConfigureAwait(false);
            var catalog = Naming.Current;
            resp.Naming = catalog;
            resp.TeamFolders = PdmBridge.Core.Naming.NamingFolders.TeamFolders(_vaultConfig, catalog);
            resp.NamingSheetUrl = Naming.SheetUrl ?? string.Empty;
            resp.LocalVaultRoot = _clientSettings.LocalVaultPath;

            try
            {
                if (req.Command == IpcCommandType.ReservePartNumber)
                {
                    if (_remote == null || _syncEngine == null || _syncEngine.IsOffline)
                    {
                        resp.Success = false;
                        resp.Message = "Parça numarası almak için Drive bağlantısı gerekiyor (çevrimdışı).";
                        return resp;
                    }
                    resp.PartNumber = await PdmBridge.Core.Naming.PartNumbers.ReserveAsync(_remote, _vaultConfig, team, localPaths,
                        _currentUser.Email, ct).ConfigureAwait(false);
                }
                else if (team.Length > 0)
                {
                    resp.PartNumber = _remote != null
                        ? await PdmBridge.Core.Naming.PartNumbers.PeekAsync(_remote, _vaultConfig, team, localPaths, ct).ConfigureAwait(false)
                        : PdmBridge.Core.Naming.PartNumbers.NextFree(team, localPaths, Array.Empty<string>(), _vaultConfig);
                }
                resp.Success = true;
                resp.Message = catalog.Source;
            }
            catch (Exception ex) when (!(ex is OperationCanceledException))
            {
                PdmLog.Error($"Parça numarası alınamadı ({team}).", ex);
                resp.Success = false;
                resp.Message = ex.Message;
            }
            return resp;
        }
        /// <summary>Geçmiş sürümden devam etme ve sürümden yeni dosya oluşturma.</summary>
        public BranchService? BranchService => _branchService;

        /// <summary>Karar bekleyen çakışmalar (bilgisayardaki mi, kasadaki mi).</summary>
        public ConflictService? Conflicts => _conflictService;

        /// <summary>Yeni çakışma: kullanıcıya sorulmalı (göreli yol). Arka plan thread'inden gelir.</summary>
        public event EventHandler<string>? ConflictDetected;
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
            catch (Exception ex) when (!(ex is OperationCanceledException))
            {
                // Kullanıcı kaydı sadece rol ekranındaki listeyi besler; başarısızlık bağlantıyı engellememeli.
                PdmLog.Warn($"Kullanıcı kaydı Drive'a yazılamadı ({_currentUser.Email}).", ex);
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
                    PdmLog.Warn($"Başlangıçta vault.json imza doğrulaması başarısız (imza sürümü {loadedCfg.SignatureVersion}).");
                    NotificationRaised?.Invoke(
                        this,
                        VaultSecurity.IsLegacySignature(loadedCfg)
                            ? "⚠️ Drive'daki vault.json eski imza biçiminde ve reddedildi. Yöneticinin Kasa Ayarları'nı bir kez yeniden kaydetmesi gerekiyor."
                            : "🚨 GÜVENLİK UYARISI: Drive'daki vault.json / rol dosyası Yönetici dijital imzası olmadan değiştirilmiş! Değişiklik reddedildi.");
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
            _referenceIndex = new ReferenceIndex(
                _remote,
                _vaultConfig.SystemFolder,
                Path.Combine(
                    Path.GetDirectoryName(ClientSettings.DefaultStateDbPath) ?? string.Empty,
                    $"refs-cache-{SafeFileToken(_clientSettings.VaultRootFolderId)}.json"));
            _checkInService.ReferenceManifestSaved += (_, m) => _referenceIndex?.Upsert(m);
            _branchService = new BranchService(
                _remote, _db, _versionArchive, _checkInService, _lockService,
                _clientSettings.LocalVaultPath, () => _currentUser, () => _vaultConfig);
            _conflictService = new ConflictService(_remote, _db, _checkInService, _lockService,
                _clientSettings.LocalVaultPath, () => _currentUser);
            _conflictService.ConflictDetected += (_, rel) =>
            {
                Notifications.Add(PdmBridge.Core.Notifications.NotificationKind.Conflict, "⚠ Çakışma: karar bekliyor",
                    $"{Path.GetFileName(rel)} bilgisayarda ve kasada farklı. Hangisinin kasaya gideceğini seçmek için tıklayın.", rel);
                ConflictDetected?.Invoke(this, rel);
            };
            _vaultSetup = new VaultSetup(_remote);
            _backupService = new VaultBackupService(_remote);
            _maintenanceService = new MaintenanceService(_remote, _db);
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
                if (!sum.IsOffline)
                {
                    ProcessNotifications();
                    _ = RefreshReferenceIndexSafeAsync();
                }
                // Arayüz en son: bir pencerenin hatası yukarıdaki işleri atlatmasın.
                SyncCompleted?.Invoke(this, sum);
            };
            // Çakışmada senkron dosyaya dokunmaz; kullanıcıya "hangisi kasaya gitsin" diye sorulur.
            _syncEngine.ConflictHandler = (rel, reason) => _conflictService?.Register(rel, reason) ?? false;
            _syncEngine.IsConflictPending = rel => _conflictService?.IsPending(rel) ?? false;
            _syncEngine.NotificationRaised += (s, msg) =>
            {
                NotificationRaised?.Invoke(this, msg);
                // Önemli olanlar sarı bildirim olarak da kalsın (her indirme bildirimi değil).
                if (msg.StartsWith("Çakışma korundu", StringComparison.OrdinalIgnoreCase))
                    Notifications.Add(PdmBridge.Core.Notifications.NotificationKind.Conflict, "⚠ Değişiklik kenara alındı",
                        msg + " Check-out edilmeden değiştirilen dosya Drive'daki sürümle değiştirildi; sizin haliniz bu kopyada.");
                else if (msg.Contains("GÜVENLİK") || msg.Contains("vault.json"))
                    Notifications.Add(PdmBridge.Core.Notifications.NotificationKind.Warning, "⚠ Ayar uyarısı", msg);
            };

            _syncEngine.StartBackgroundLoop();
            return true;
        }

        /// <summary>
        /// Aynı istekteki dosyaları alttan üste sıralar: parçalar, sonra montajlar (az referanslı olan, yani alt montaj önce),
        /// en son resimler. Ana montaj check-in'de alt dosyaların o anki sürümünü kaydeder; alt montaj ondan sonra yüklenirse
        /// ana montaj daha check-in biter bitmez "güncellenmeli" görünürdü.
        /// </summary>
        /// <summary>Senkron sonrası: başkalarının yaptığı değişikliklerden bildirim (check-out, onay, red, onay bekleyen…).</summary>
        private void ProcessNotifications()
        {
            try
            {
                var roles = new RoleResolver(_vaultConfig);
                var me = _currentUser.Email;
                Notifications.ProcessSync(_db.GetAllFiles(), me, f => roles.GetRoleForPath(me, f.RelativePath) != UserRole.Designer);
            }
            catch (Exception ex)
            {
                PdmLog.Warn("Bildirimler hesaplanamadı.", ex);
            }
        }

        /// <summary>Kendi işleminizden sonra o dosyalardan bildirim gelmesin.</summary>
        private void RebaselineNotifications(IEnumerable<string>? paths)
        {
            try
            {
                var touched = (paths ?? Enumerable.Empty<string>())
                    .Select(ToRelativePath)
                    .Where(r => !string.IsNullOrEmpty(r))
                    .Select(r => _db.GetByRelativePath(r!))
                    .Where(v => v != null)
                    .Cast<VaultFile>()
                    .ToList();
                if (touched.Count > 0)
                    Notifications.Rebaseline(touched);
            }
            catch (Exception ex)
            {
                PdmLog.Warn("Bildirim temel durumu güncellenemedi.", ex);
            }
        }

        /// <summary>
        /// Toplu onay katmanları: bir dosya, seçimdeki bağımlılıklarının hepsinden sonraki katmandadır (parçalar 1., onları
        /// kullanan montajlar 2. …). Aynı katmandakiler birbirine bağlı değildir, paralel onaylanabilir.
        /// </summary>
        private List<List<string>> DependencyTiers(IReadOnlyList<string> rels)
        {
            var set = new HashSet<string>(rels, StringComparer.OrdinalIgnoreCase);
            var depsInBatch = rels.ToDictionary(r => r, r =>
            {
                var vf = _db.GetByRelativePath(r);
                if (vf == null || string.IsNullOrEmpty(vf.FileId) || _referenceIndex == null)
                    return new List<string>();
                return _referenceIndex.GetChildren(vf.FileId)
                    .Select(d => (!string.IsNullOrEmpty(d.FileId) ? _db.GetByFileId(d.FileId)?.RelativePath : null) ?? d.RelativePath)
                    .Where(p => !string.IsNullOrEmpty(p) && set.Contains(p) && !string.Equals(p, r, StringComparison.OrdinalIgnoreCase))
                    .ToList();
            }, StringComparer.OrdinalIgnoreCase);

            var tierOf = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            int Tier(string r, HashSet<string> visiting)
            {
                if (tierOf.TryGetValue(r, out var t))
                    return t;
                if (!visiting.Add(r))
                    return 0; // döngü: güvenli taraf
                t = 1 + depsInBatch[r].Select(d => Tier(d, visiting)).DefaultIfEmpty(0).Max();
                visiting.Remove(r);
                tierOf[r] = t;
                return t;
            }
            foreach (var r in rels)
                Tier(r, new HashSet<string>(StringComparer.OrdinalIgnoreCase));
            return rels.GroupBy(r => tierOf[r]).OrderBy(g => g.Key).Select(g => g.ToList()).ToList();
        }

        private IEnumerable<string> OrderForCheckIn(IEnumerable<string> paths, Dictionary<string, List<string>> refsByFile)
        {
            int KindRank(string p)
            {
                switch (Path.GetExtension(p).ToLowerInvariant())
                {
                    case ".sldprt": return 0;
                    case ".sldasm": return 1;
                    case ".slddrw": return 2;
                    default: return 0;
                }
            }

            int RefCount(string p)
            {
                if (refsByFile.TryGetValue(p, out var own))
                    return own.Count;
                var rel = ToRelativePath(p);
                var vf = string.IsNullOrEmpty(rel) ? null : _db.GetByRelativePath(rel!);
                return vf == null ? 0 : _referenceIndex?.GetChildren(vf.FileId).Count ?? 0;
            }

            return paths
                .Select((p, i) => (Path: p, Index: i))
                .OrderBy(x => KindRank(x.Path))
                .ThenBy(x => RefCount(x.Path))
                .ThenBy(x => x.Index)
                .Select(x => x.Path)
                .ToList();
        }

        /// <summary>
        /// Kasa Gezgini'nden (SOLIDWORKS'süz) montaj/resim check-in'inde referanslar okunamaz. Montajı SOLIDWORKS'te kaydeden
        /// kullanıcı alt dosyaların son halini görmüş olduğundan, önceki liste bugünkü yollar ve sürümlerle yeniden yazılır;
        /// böylece "güncellenmeli" işareti temizlenir ve "kullanılanlar" listesi kaybolmaz.
        /// </summary>
        private bool TryCarryOverReferences(string rel, out List<string> refs, out Dictionary<string, int>? quantities)
        {
            refs = new List<string>();
            quantities = null;
            if (!UI.FileUsageQuery.HasChildren(rel) || _referenceIndex == null)
                return false;
            var vf = _db.GetByRelativePath(rel);
            var manifest = vf == null ? null : _referenceIndex.GetManifest(vf.FileId);
            if (manifest == null || manifest.Dependencies.Count == 0)
                return false;

            quantities = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            foreach (var dep in manifest.Dependencies)
            {
                var current = string.IsNullOrEmpty(dep.FileId) ? null : _db.GetByFileId(dep.FileId);
                var path = current?.RelativePath ?? dep.RelativePath;
                if (string.IsNullOrEmpty(path))
                    continue;
                refs.Add(path);
                if (dep.Quantity > 0)
                    quantities[path] = dep.Quantity;
            }
            PdmLog.Info($"SOLIDWORKS'süz check-in: {rel} için önceki referans listesi ({refs.Count} dosya) güncel sürümlerle taşındı.");
            return refs.Count > 0;
        }

        private async Task RefreshReferenceIndexSafeAsync()
        {
            var index = _referenceIndex;
            if (index == null)
                return;
            try
            {
                index.UpdateSystemFolder(_vaultConfig.SystemFolder);
                await index.RefreshAsync(CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                PdmLog.Warn("Referans dizini yenilenemedi.", ex);
            }
        }

        private static string SafeFileToken(string? value)
        {
            var token = new string((value ?? string.Empty).Where(c => char.IsLetterOrDigit(c) || c == '-' || c == '_').ToArray());
            return string.IsNullOrEmpty(token) ? "default" : token;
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
            // GetStatus görev panelinden her 4 sn'de bir gelir; log'u şişirmesin diye sadece işlemler ölçülür.
            if (req.Command == IpcCommandType.GetStatus)
                return await HandleIpcRequestCoreAsync(req, ct).ConfigureAwait(false);

            var sw = System.Diagnostics.Stopwatch.StartNew();
            var resp = await HandleIpcRequestCoreAsync(req, ct).ConfigureAwait(false);
            PdmLog.Info($"İşlem {req.Command} ({req.FilePaths?.Count ?? 0} dosya): {sw.ElapsedMilliseconds} ms, başarılı={resp.Success}.");
            RebaselineNotifications(req.FilePaths);
            return resp;
        }

        private async Task<IpcResponse> HandleIpcRequestCoreAsync(IpcRequest req, CancellationToken ct)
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

            if (req.Command == IpcCommandType.GetNamingCatalog || req.Command == IpcCommandType.ReservePartNumber)
                return await HandleNamingAsync(req, resp, ct).ConfigureAwait(false);

            if (req.Command == IpcCommandType.ResolveMissingReference)
            {
                var missing = req.FilePaths.FirstOrDefault() ?? string.Empty;
                // Yeniden adlandırılan dosyalar: eski ad → FileId kayıtları (Drive ağaç önbelleğinden; ağ çağrısı yok).
                List<(string OldName, string FileId)>? renames = null;
                try
                {
                    if (_remote != null)
                        renames = PdmBridge.Core.Naming.FileRename.ReadMarkers(_vaultConfig, await _remote.GetCachedTreeAsync(ct).ConfigureAwait(false)).ToList();
                }
                catch (Exception ex) when (!(ex is OperationCanceledException))
                {
                    PdmLog.Debug("Yeniden adlandırma kayıtları okunamadı: " + ex.Message);
                }
                var rel = MissingReferenceResolver.Resolve(missing, _clientSettings.LocalVaultPath, _vaultConfig, _db.GetAllFiles(),
                    File.Exists, out var reason, renames);
                if (rel == null)
                {
                    PdmLog.Info($"Eksik referans çözülemedi: {missing} ({reason}).");
                    resp.Success = false;
                    resp.Message = reason;
                    return resp;
                }
                var vf = _db.GetByRelativePath(rel);
                if (vf != null)
                    resp.FileStatuses.Add(MapToStatusDto(vf));
                PdmLog.Info($"Eksik referans kasada bulundu: {missing} -> {rel}");
                resp.Success = vf != null;
                resp.Message = rel;
                return resp;
            }

            if (req.Command == IpcCommandType.GetVaultLayout)
            {
                BuildVaultLayout(resp);
                resp.Success = true;
                resp.Message = $"{resp.VaultFolders.Count} klasör, {resp.VaultFiles.Count} dosya.";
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
                        try
                        {
                            var res = await _lockService.TryAcquireAsync(vf, ct).ConfigureAwait(false);
                            if (!res.IsSuccess) allOk = false;
                            messages.Add($"{Path.GetFileName(rel)}: {res.Message}");
                        }
                        catch (Exception ex) when (!(ex is OperationCanceledException))
                        {
                            allOk = false;
                            PdmLog.Error($"Check-out başarısız: {rel}", ex);
                            messages.Add($"{Path.GetFileName(rel)}: {ex.Message}");
                        }
                    }
                    _syncEngine.MarkLocksDirty();
                    PopulateFileStatuses(req.FilePaths, resp);
                    resp.Success = allOk;
                    resp.Message = string.Join("\n", messages);
                    break;
                }

                case IpcCommandType.GetReferences:
                {
                    var refs = await CollectReferencesAsync(req.FilePaths, ct).ConfigureAwait(false);
                    // Boş listeyle çağrılırsa PopulateFileStatuses kasadaki tüm dosyaları döndürür.
                    if (refs.Count > 0)
                        PopulateFileStatuses(refs, resp);
                    resp.Success = true;
                    resp.Message = $"{resp.FileStatuses.Count} referans.";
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

                    List<string> ToRels(IEnumerable<string> paths) => paths
                        .Select(ToRelativePath)
                        .Where(r => !string.IsNullOrEmpty(r))
                        .Cast<string>()
                        .ToList();
                    var sharedRefRels = ToRels(req.ReferencePaths);
                    var byFile = new Dictionary<string, List<string>>(
                        req.ReferencePathsByFile ?? new Dictionary<string, List<string>>(), StringComparer.OrdinalIgnoreCase);

                    foreach (var rawPath in OrderForCheckIn(req.FilePaths, byFile))
                    {
                        var rel = ToRelativePath(rawPath);
                        if (string.IsNullOrEmpty(rel)) continue;
                        bool refsKnown = byFile.ContainsKey(rawPath) || sharedRefRels.Count > 0;
                        var refRels = byFile.TryGetValue(rawPath, out var own) ? ToRels(own) : sharedRefRels;
                        Dictionary<string, int>? qtyRels = null;
                        if (!refsKnown && TryCarryOverReferences(rel!, out var carried, out var carriedQty))
                        {
                            refRels = carried;
                            qtyRels = carriedQty;
                        }
                        var qtyMap = req.ReferenceQuantitiesByFile?
                            .FirstOrDefault(kv => string.Equals(kv.Key, rawPath, StringComparison.OrdinalIgnoreCase)).Value;
                        if (qtyMap != null && qtyRels == null)
                        {
                            qtyRels = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
                            foreach (var kv in qtyMap)
                            {
                                var r = ToRelativePath(kv.Key);
                                if (!string.IsNullOrEmpty(r))
                                    qtyRels[r!] = kv.Value;
                            }
                        }
                        try
                        {
                            // Parçanın SOLIDWORKS'ten okunan malzeme/kütle/ölçüleri bu sürümün geçmiş kaydına yazılır.
                            var physical = req.PhysicalPropertiesByFile?
                                .FirstOrDefault(kv => string.Equals(kv.Key, rawPath, StringComparison.OrdinalIgnoreCase)).Value;
                            var res = await _checkInService.CheckInAsync(rel!, req.Comment, refRels, ct, qtyRels,
                                physical != null ? new CheckInHistoryExtras { Physical = physical } : null).ConfigureAwait(false);
                            if (!res.IsSuccess) allOk = false;
                            messages.Add($"{Path.GetFileName(rel)}: {res.Message}");
                            if (res.IsSuccess && req.DescriptionsByFile != null &&
                                req.DescriptionsByFile.FirstOrDefault(kv => string.Equals(kv.Key, rawPath, StringComparison.OrdinalIgnoreCase))
                                    is var desc && desc.Key != null)
                            {
                                try
                                {
                                    await FileDescriptions.SetAsync(_remote, _db, _currentUser, rel!, desc.Value, ct).ConfigureAwait(false);
                                }
                                catch (Exception ex) when (!(ex is OperationCanceledException))
                                {
                                    PdmLog.Warn($"Açıklama kaydedilemedi: {rel}", ex);
                                    messages.Add($"{Path.GetFileName(rel)}: açıklama kaydedilemedi ({ex.Message}); Kasa Gezgini'nden tekrar girebilirsiniz.");
                                }
                            }
                            // Teknik resim: eklentinin check-in sırasında ürettiği PDF hazır PDF olarak saklanır (paket / brief
                            // SOLIDWORKS'ü açmadan kullanır).
                            if (res.IsSuccess && req.DrawingPdfPathsByFile != null &&
                                req.DrawingPdfPathsByFile.FirstOrDefault(kv => string.Equals(kv.Key, rawPath, StringComparison.OrdinalIgnoreCase))
                                    is var pdfKv && pdfKv.Key != null)
                            {
                                await StoreCheckInPdfAsync(rel!, pdfKv.Value, ct).ConfigureAwait(false);
                            }
                            // Drive'daki sürüm siz çalışırken değişmiş: hangisinin kasaya gideceği sorulur.
                            if (res.Outcome == CheckInOutcome.RevisionConflict)
                                _conflictService?.Register(rel!, "Siz çalışırken Drive'daki sürüm değişmiş.");
                        }
                        catch (Exception ex) when (!(ex is OperationCanceledException))
                        {
                            allOk = false;
                            PdmLog.Error($"Check-in başarısız: {rel}", ex);
                            messages.Add($"{Path.GetFileName(rel)}: {ex.Message}");
                        }
                    }
                    _syncEngine.MarkLocksDirty();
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
                            var undo = await _lockService.UndoCheckOutAsync(rel!, ct).ConfigureAwait(false);
                            messages.Add(undo.ConflictBackupPath == null
                                ? $"{Path.GetFileName(rel)}: Check-out iptal edildi."
                                : $"{Path.GetFileName(rel)}: Check-out iptal edildi. Yerel değişiklikleriniz yedeklendi: {Path.GetFileName(undo.ConflictBackupPath)}");
                        }
                        catch (Exception ex)
                        {
                            allOk = false;
                            PdmLog.Error($"Undo Check-out başarısız: {rel}", ex);
                            messages.Add($"{Path.GetFileName(rel)}: {ex.Message}");
                        }
                    }
                    _syncEngine.MarkLocksDirty();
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
                            PdmLog.Error($"Son sürümü al başarısız: {rel}", ex);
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
                        .Distinct(StringComparer.OrdinalIgnoreCase)
                        .ToList();

                    // Dosyalar paralel işlenir (her geçiş ~10 Drive isteği; sırayla dosya başına saniyeler sürüyordu).
                    // Onayda bağımlılık katmanları sırayla: önce parçalar, sonra onları kullanan montajlar… Bir katmanda
                    // onaylanamayan dosya "birlikte onaylanıyor" sayılmaz; yoksa üst montaj onaysız parçayla onaylanırdı.
                    var tiers = req.TransitionAction == WorkflowAction.Approve
                        ? DependencyTiers(batchRels)
                        : new List<List<string>> { batchRels };
                    var failed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    var results = new System.Collections.Concurrent.ConcurrentDictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                    using (var throttle = new SemaphoreSlim(4, 4))
                    {
                        foreach (var tier in tiers)
                        {
                            var batchNow = batchRels.Where(r => !failed.Contains(r)).ToList();
                            await Task.WhenAll(tier.Select(async rel =>
                            {
                                await throttle.WaitAsync(ct).ConfigureAwait(false);
                                try
                                {
                                    TransitionResult res;
                                    try
                                    {
                                        res = await _workflowEngine.ExecuteTransitionAsync(
                                            rel, req.TransitionAction, req.Comment, batchNow, ct).ConfigureAwait(false);
                                    }
                                    catch (Exception ex) when (!(ex is OperationCanceledException))
                                    {
                                        PdmLog.Error($"Durum geçişi başarısız: {rel}", ex);
                                        res = new TransitionResult { Outcome = TransitionOutcome.NotFound, Message = ex.Message };
                                    }
                                    if (!res.IsSuccess)
                                    {
                                        lock (failed)
                                            failed.Add(rel);
                                    }
                                    results[rel] = res.Message;
                                }
                                finally
                                {
                                    throttle.Release();
                                }
                            })).ConfigureAwait(false);
                        }
                    }
                    allOk = failed.Count == 0;
                    if (req.TransitionAction == WorkflowAction.SubmitForReview)
                    {
                        // Kontrole gönderdikleriniz onaylanınca bildirim gelsin.
                        Notifications.RememberSubmitted(batchRels.Where(r => !failed.Contains(r))
                            .Select(r => _db.GetByRelativePath(r)?.FileId ?? string.Empty));
                    }
                    foreach (var rel in batchRels)
                        messages.Add($"{Path.GetFileName(rel)}: {(results.TryGetValue(rel, out var m) ? m : "işlenmedi")}");

                    // Kontrolden çıkan dosyayı kullanan, kontrolde bekleyen montajlar otomatik reddedilir (o dosya onaylanmadan
                    // zaten onaylanamazlar); tasarımcıya ne yapacağını söyleyen not düşülür.
                    if ((req.TransitionAction == WorkflowAction.Reject || req.TransitionAction == WorkflowAction.StartNewRevision ||
                         req.TransitionAction == WorkflowAction.MarkObsolete) && _referenceIndex != null)
                    {
                        var autoRejected = new List<string>();
                        var inBatch = new HashSet<string>(batchRels, StringComparer.OrdinalIgnoreCase);
                        foreach (var rel in batchRels.Where(r => !failed.Contains(r)))
                        {
                            var vf = _db.GetByRelativePath(rel);
                            if (vf == null || string.IsNullOrEmpty(vf.FileId))
                                continue;
                            var parents = _referenceIndex.GetParents(vf.FileId, rel)
                                .Select(p => (!string.IsNullOrEmpty(p.FileId) ? _db.GetByFileId(p.FileId)?.RelativePath : null) ?? p.RelativePath)
                                .Where(p => !string.IsNullOrEmpty(p) && !inBatch.Contains(p))
                                .ToList();
                            if (parents.Count == 0)
                                continue;
                            try
                            {
                                foreach (var r in await _workflowEngine.AutoRejectParentsAsync(rel, req.TransitionAction, parents, ct).ConfigureAwait(false))
                                {
                                    if (r.IsSuccess && r.UpdatedFile != null)
                                        autoRejected.Add(Path.GetFileName(r.UpdatedFile.RelativePath));
                                }
                            }
                            catch (Exception ex) when (!(ex is OperationCanceledException))
                            {
                                PdmLog.Error($"Otomatik red başarısız ({rel} kullanan montajlar).", ex);
                                messages.Add($"⚠ {Path.GetFileName(rel)} kullanan montajlar otomatik reddedilemedi: {ex.Message}");
                            }
                        }
                        if (autoRejected.Count > 0)
                        {
                            messages.Add($"↩ Otomatik reddedilen montajlar ({autoRejected.Count}): {string.Join(", ", autoRejected.Distinct())}. " +
                                         "Alt dosyaları onaylanmadan onaylanamazlardı; tasarımcıya not düşüldü.");
                        }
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

        /// <summary>
        /// Montajların son check-in'de Drive'a yazılan referans listelerini (refs/*_latest.json) toplar; alt montajların
        /// listeleri de okunur. Kasa-göreli yollar döner; istenen montajların kendisi listede yer almaz.
        /// Liste yoksa (hiç SOLIDWORKS'ten check-in yapılmamışsa) veya Drive'a ulaşılamazsa boş döner.
        /// </summary>
        private async Task<List<string>> CollectReferencesAsync(IEnumerable<string> assemblyPaths, CancellationToken ct)
        {
            const int maxAssemblies = 100;
            var result = new List<string>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var queue = new Queue<string>();

            foreach (var raw in assemblyPaths)
            {
                var rel = ToRelativePath(raw);
                if (!string.IsNullOrEmpty(rel) && seen.Add(rel!))
                    queue.Enqueue(rel!);
            }

            int visited = 0;
            while (queue.Count > 0 && visited < maxAssemblies)
            {
                var rel = queue.Dequeue();
                if (!AssemblyCheckOutPrompt.IsAssemblyPath(rel))
                    continue;
                var vf = _db.GetByRelativePath(rel);
                if (vf == null || string.IsNullOrEmpty(vf.FileId))
                    continue;
                visited++;

                // Önce yerel referans dizini (anında); yoksa Drive'daki listeyi oku.
                IReadOnlyList<FileReferenceRecord> deps = _referenceIndex?.GetChildren(vf.FileId) ?? Array.Empty<FileReferenceRecord>();
                if (deps.Count == 0)
                {
                    try
                    {
                        var manifest = await _remote!.GetReferenceManifestAsync(vf.FileId, null, ct).ConfigureAwait(false);
                        if (manifest != null)
                        {
                            deps = manifest.Dependencies;
                            _referenceIndex?.Upsert(manifest);
                        }
                    }
                    catch (Exception ex) when (!(ex is OperationCanceledException))
                    {
                        PdmLog.Warn($"Montaj referansları okunamadı: {rel}", ex);
                        continue;
                    }
                }

                foreach (var dep in deps)
                {
                    // Dosya taşınmış olabilir: kayıtlı yol yerine FileId'nin bugünkü yolunu kullan.
                    var current = string.IsNullOrEmpty(dep.FileId) ? null : _db.GetByFileId(dep.FileId);
                    var depRel = ToRelativePath(current?.RelativePath ?? dep.RelativePath);
                    if (string.IsNullOrEmpty(depRel) || !seen.Add(depRel!))
                        continue;
                    result.Add(depRel!);
                    queue.Enqueue(depRel!);
                }
            }

            return result;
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

        /// <summary>
        /// "Kasaya Al" için kasa düzeni: dosya konabilecek klasörler (planlanan yapı + diskteki klasörler) ve mevcut dosyalar
        /// (Drive'dakiler + yerelde olup henüz check-in yapılmamışlar). Sistem, sürüm arşivi ve çöp klasörleri hariç.
        /// </summary>
        private void BuildVaultLayout(IpcResponse resp)
        {
            var resolver = new VaultPathResolver(_vaultConfig);
            var root = _clientSettings.LocalVaultPath;
            var folders = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var files = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            bool Usable(string rel) =>
                !string.IsNullOrEmpty(rel) &&
                !resolver.IsSystemPath(rel) &&
                !resolver.IsVersionArchivePath(rel) &&
                !VaultPathResolver.IsLocalTrashPath(rel) &&
                !rel.Split('/').Any(s => s.StartsWith(".", StringComparison.Ordinal));

            void AddFolderChain(string relFolder)
            {
                var parts = VaultPathResolver.Normalize(relFolder).Split(new[] { '/' }, StringSplitOptions.RemoveEmptyEntries);
                for (int i = 1; i <= parts.Length; i++)
                {
                    var f = string.Join("/", parts.Take(i));
                    if (Usable(f))
                        folders.Add(f);
                }
            }

            foreach (var f in resolver.BuildPlannedFolderStructure(includeDefaultSubfolders: true))
                AddFolderChain(f);

            foreach (var vf in _db.GetAllFiles())
            {
                if (!Usable(vf.RelativePath))
                    continue;
                files.Add(VaultPathResolver.Normalize(vf.RelativePath));
                AddFolderChain(Path.GetDirectoryName(vf.RelativePath.Replace('/', Path.DirectorySeparatorChar)) ?? string.Empty);
            }

            try
            {
                if (!string.IsNullOrWhiteSpace(root) && Directory.Exists(root))
                {
                    var rootFull = Path.GetFullPath(root).TrimEnd('\\') + "\\";
                    foreach (var dir in Directory.EnumerateDirectories(root, "*", SearchOption.AllDirectories))
                    {
                        var rel = VaultPathResolver.Normalize(dir.Substring(rootFull.Length));
                        if (Usable(rel))
                            folders.Add(rel);
                    }
                    foreach (var ext in new[] { "*.sldprt", "*.sldasm", "*.slddrw" })
                    {
                        foreach (var file in Directory.EnumerateFiles(root, ext, SearchOption.AllDirectories))
                        {
                            var rel = VaultPathResolver.Normalize(file.Substring(rootFull.Length));
                            if (Usable(rel) && !resolver.IsIgnored(rel))
                                files.Add(rel);
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                PdmLog.Warn("Kasa klasörleri taranamadı (Kasaya Al).", ex);
            }

            resp.VaultFolders = folders.OrderBy(f => f, StringComparer.OrdinalIgnoreCase).ToList();
            resp.VaultFiles = files.OrderBy(f => f, StringComparer.OrdinalIgnoreCase).ToList();
        }

        /// <summary>
        /// Check-in'i yapılan teknik resmin PDF'ini (eklenti SOLIDWORKS'te açıkken üretti) hazır PDF önbelleğine koyar.
        /// Anahtar resmin yeni sürümü + gösterdiği modelin kasadaki sürümü; model bu bilgisayarda check-out durumundaysa
        /// (kasadakinden farklı olabilir) saklanmaz. Hata check-in'i bozmaz. Geçici PDF her durumda silinir.
        /// </summary>
        private async Task StoreCheckInPdfAsync(string drawingRel, string pdfPath, CancellationToken ct)
        {
            try
            {
                if (_remote == null || !File.Exists(pdfPath))
                    return;
                var drawing = _db.GetByRelativePath(drawingRel);
                var manifest = drawing == null ? null : _referenceIndex?.GetManifest(drawing.FileId);
                if (drawing == null || manifest == null || _referenceIndex == null)
                    return;
                var modelRef = DrawingCatalog.DirectModels(manifest, id => _referenceIndex.GetChildren(id)).FirstOrDefault();
                var model = modelRef == null ? null : _db.GetByFileId(modelRef.FileId);
                if (model == null || model.Status == LocalSyncStatus.CheckedOutByMe || model.Status == LocalSyncStatus.Conflict)
                {
                    PdmLog.Info($"Check-in PDF'i saklanmadı ({drawingRel}): modeli bulunamadı ya da check-out durumunda.");
                    return;
                }
                await DrawingPdfCache.SaveAsync(_remote, _vaultConfig, UI.ProductionPackage.LocalPdfCacheDir,
                    drawing.FileId, drawing.Version, model.Version, File.ReadAllBytes(pdfPath), ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (!(ex is OperationCanceledException))
            {
                PdmLog.Warn($"Check-in PDF'i saklanamadı: {drawingRel}", ex);
            }
            finally
            {
                try { if (File.Exists(pdfPath)) File.Delete(pdfPath); } catch (IOException) { }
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
                SyncStatus = vf.Status,
                Description = vf.Description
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
