using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using PdmBridge.Core.Diagnostics;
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

        // Poll maliyeti: ağaç GoogleDriveStore içinde önbellekte tutulur ve changes feed ile güncellenir.
        // Tam listeleme sadece başlangıçta ve emniyet için belirli aralıklarla yapılır.
        // Kilit listesi de sadece locks/ klasöründe değişiklik olduğunda (veya emniyet aralığında) yenilenir.
        public static readonly TimeSpan FullResyncInterval = TimeSpan.FromMinutes(30);
        public static readonly TimeSpan LockRefreshInterval = TimeSpan.FromSeconds(60);

        private IReadOnlyList<LockRecord>? _cachedLocks;
        private DateTime _lastFullSyncUtc = DateTime.MinValue;
        private DateTime _lastLockRefreshUtc = DateTime.MinValue;
        private volatile bool _locksDirty = true;

        public event EventHandler<SyncSummary>? SyncCompleted;
        public event EventHandler<string>? NotificationRaised;

        /// <summary>
        /// Çakışmada çağrılır (göreli yol, neden). true dönerse dosyaya dokunulmaz, kullanıcı karar verene kadar bekler
        /// (bkz. ConflictService). Atanmamışsa eski davranış: yerel hal .conflict kopyasına alınıp Drive'daki indirilir.
        /// </summary>
        public Func<string, string, bool>? ConflictHandler { get; set; }

        /// <summary>Karar bekleyen çakışma: senkron bu dosya için hiçbir eylem uygulamaz (üzerine yazmaz).</summary>
        public Func<string, bool>? IsConflictPending { get; set; }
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

        /// <summary>
        /// Bu istemci kilit aldı/bıraktıysa çağrılır; bir sonraki poll'da kilit listesi
        /// changes feed'i beklemeden yeniden okunur.
        /// </summary>
        public void MarkLocksDirty() => _locksDirty = true;

        // Olay aboneleri (arayüz) hata verirse senkronun kendisi "başarısız" sayılmamalı: kapanmakta olan bir pencerenin
        // BeginInvoke hatası RunFullSync'in catch bloğuna düşüp uygulamayı çevrimdışı gösteriyordu. Her abone ayrı korunur.
        private void RaiseSyncCompleted(SyncSummary summary) =>
            RaiseSafely(SyncCompleted, h => ((EventHandler<SyncSummary>)h)(this, summary), "SyncCompleted");

        private void RaiseNotification(string message) =>
            RaiseSafely(NotificationRaised, h => ((EventHandler<string>)h)(this, message), "NotificationRaised");

        private void RaiseConnectivity(bool online) =>
            RaiseSafely(ConnectivityChanged, h => ((EventHandler<bool>)h)(this, online), "ConnectivityChanged");

        private static void RaiseSafely(Delegate? handlers, Action<Delegate> call, string name)
        {
            if (handlers == null)
                return;
            foreach (var h in handlers.GetInvocationList())
            {
                try
                {
                    call(h);
                }
                catch (Exception ex)
                {
                    PdmLog.Warn($"{name} olay işleyicisi hata verdi (senkron etkilenmedi).", ex);
                }
            }
        }

        public async Task<SyncSummary> RunFullSyncAsync(CancellationToken ct)
        {
            var sw = System.Diagnostics.Stopwatch.StartNew();
            await _syncMutex.WaitAsync(ct).ConfigureAwait(false);
            var waitedForMutexMs = sw.ElapsedMilliseconds;
            // Drive ve yerel kayıt okunmadan ÖNCE: bu andan sonra check-in / check-out görmüş dosyaların planı eskidir.
            var operationStamp = _db.Operations.Stamp;
            try
            {
                // Bağımsız iki istek paralel: vault.json ve değişiklik token'ı.
                // Token listelemeden ÖNCE alınmalı: listeleme sırasında olan değişiklikler bir sonraki
                // poll'da tekrar uygulanır (uygulama idempotent).
                var remoteCfgTask = _remote.TryLoadVaultConfigAsync(ct);
                var startTokenTask = _remote.GetStartPageTokenAsync(ct);
                await Task.WhenAll(remoteCfgTask, startTokenTask).ConfigureAwait(false);
                var remoteCfg = remoteCfgTask.Result;
                var startToken = startTokenTask.Result;
                var configAndTokenMs = sw.ElapsedMilliseconds;

                if (remoteCfg != null)
                {
                    bool requireSignature = !string.IsNullOrWhiteSpace(_trustedAdminPublicKeyXml) ||
                                            !string.IsNullOrWhiteSpace(remoteCfg.AdminSignature);

                    if (requireSignature && !VaultSecurity.VerifyVaultConfigSignature(remoteCfg, _trustedAdminPublicKeyXml))
                    {
                        var msg = VaultSecurity.IsLegacySignature(remoteCfg)
                            ? "⚠️ Drive'daki vault.json eski imza biçiminde (tüm ayarları kapsamıyor) ve reddedildi. Yöneticinin ayarları bir kez yeniden kaydetmesi gerekiyor."
                            : "🚨 GÜVENLİK UYARISI: Drive'daki vault.json (rol ve klasör ayarları) Yönetici imzası olmadan değiştirilmiş! Yetkisiz değişiklik reddedildi.";
                        PdmLog.Warn($"vault.json imza doğrulaması başarısız (imza sürümü {remoteCfg.SignatureVersion}).");
                        RaiseNotification(msg);
                    }
                    else
                    {
                        _config = remoteCfg;
                        _pathResolver = new VaultPathResolver(_config);
                        if (string.IsNullOrWhiteSpace(_trustedAdminPublicKeyXml) && !string.IsNullOrWhiteSpace(remoteCfg.AdminPublicKeyXml))
                            _trustedAdminPublicKeyXml = remoteCfg.AdminPublicKeyXml;
                    }
                }

                // Ağaç ve kilit listesi de birbirinden bağımsız: paralel.
                var remoteTreeTask = _remote.ListTreeAsync(ct);
                var activeLocksTask = RefreshLocksAsync(ct);
                await Task.WhenAll(remoteTreeTask, activeLocksTask).ConfigureAwait(false);
                var remoteTree = remoteTreeTask.Result;
                var activeLocks = activeLocksTask.Result;
                var treeAndLocksMs = sw.ElapsedMilliseconds;

                var dbFiles = _db.GetAllFiles();
                var localFiles = ScanLocalFiles(dbFiles);

                var actions = SyncPlanner.Plan(
                    remoteTree,
                    activeLocks,
                    localFiles,
                    dbFiles,
                    _currentUser,
                    _pathResolver);

                var summary = await ApplyActionsAsync(actions, operationStamp, ct).ConfigureAwait(false);
                _db.SetMeta("changesPageToken", startToken);
                _db.SetMeta("lastSyncUtc", DateTime.UtcNow.ToString("O"));
                _lastFullSyncUtc = DateTime.UtcNow;

                PdmLog.Info($"Tam senkron: {remoteTree.Count} uzak öğe, {activeLocks.Count} aktif kilit, " +
                            $"{summary.DownloadedCount} indirildi, {summary.ConflictCount} çakışma, {summary.DeletedCount} .pdmtrash. " +
                            $"Süre {sw.ElapsedMilliseconds} ms (sıra bekleme {waitedForMutexMs}, vault.json+token {configAndTokenMs - waitedForMutexMs}, " +
                            $"ağaç+kilitler {treeAndLocksMs - configAndTokenMs}, yerel+uygulama {sw.ElapsedMilliseconds - treeAndLocksMs}).");

                SetOfflineState(false);
                RaiseSyncCompleted(summary);
                return summary;
            }
            catch (Exception ex) when (!IsRequestedCancellation(ex, ct))
            {
                PdmLog.Error("Tam senkron başarısız.", ex);
                SetOfflineState(true);
                var errSummary = new SyncSummary
                {
                    IsOffline = true,
                    ErrorMessage = ex.Message
                };
                RaiseSyncCompleted(errSummary);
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
            bool fullResyncDue = DateTime.UtcNow - _lastFullSyncUtc >= FullResyncInterval;
            if (string.IsNullOrEmpty(token) || fullResyncDue || _cachedLocks == null)
                return await RunFullSyncAsync(ct).ConfigureAwait(false);

            await _syncMutex.WaitAsync(ct).ConfigureAwait(false);
            var operationStamp = _db.Operations.Stamp;
            try
            {
                // 1 API çağrısı (değişiklik yoksa): changes feed. Ağaç önbellekten gelir.
                var batch = await _remote.GetChangesAsync(token!, ct).ConfigureAwait(false);
                var remoteTree = await _remote.GetCachedTreeAsync(ct).ConfigureAwait(false);

                bool lockRefreshDue = _locksDirty ||
                                      batch.LocksChanged ||
                                      DateTime.UtcNow - _lastLockRefreshUtc >= LockRefreshInterval;
                var activeLocks = lockRefreshDue
                    ? await RefreshLocksAsync(ct).ConfigureAwait(false)
                    : _cachedLocks!;

                if (batch.HasChanges)
                    PdmLog.Debug($"Poll: {batch.ChangedItems.Count} değişen, {batch.RemovedFileIds.Count} silinen, kilitDeğişti={batch.LocksChanged}.");

                var dbFiles = _db.GetAllFiles();
                var localFiles = ScanLocalFiles(dbFiles);

                var actions = SyncPlanner.Plan(
                    remoteTree,
                    activeLocks,
                    localFiles,
                    dbFiles,
                    _currentUser,
                    _pathResolver);

                var summary = await ApplyActionsAsync(actions, operationStamp, ct).ConfigureAwait(false);
                if (!string.IsNullOrEmpty(batch.NextPageToken))
                    _db.SetMeta("changesPageToken", batch.NextPageToken);
                _db.SetMeta("lastSyncUtc", DateTime.UtcNow.ToString("O"));

                SetOfflineState(false);
                RaiseSyncCompleted(summary);
                return summary;
            }
            catch (Exception ex) when (!IsRequestedCancellation(ex, ct))
            {
                PdmLog.Error("Değişiklik sorgusu (poll) başarısız.", ex);
                SetOfflineState(true);
                var errSummary = new SyncSummary
                {
                    IsOffline = true,
                    ErrorMessage = ex.Message
                };
                RaiseSyncCompleted(errSummary);
                return errSummary;
            }
            finally
            {
                _syncMutex.Release();
            }
        }

        /// <summary>
        /// Yalnızca bizim istediğimiz iptal "iptal"dir. HTTP zaman aşımı da TaskCanceledException (OperationCanceledException)
        /// fırlatır; onu iptal sanıp yukarı kaçırmak arka plan senkron döngüsünü kalıcı olarak durduruyordu.
        /// </summary>
        private static bool IsRequestedCancellation(Exception ex, CancellationToken ct) =>
            ex is OperationCanceledException && ct.IsCancellationRequested;

        /// <summary>Dosya başka bir programda açık / erişilemiyor: tek dosyanın sorunu, senkronun tamamını düşürmemeli.</summary>
        private static bool IsLocalFileAccessError(Exception ex) =>
            ex is IOException || ex is UnauthorizedAccessException;

        // Aynı dosya her poll'da tekrar tekrar bildirilmesin (SOLIDWORKS'te açık kaldığı sürece).
        private readonly HashSet<string> _busyFilesNotified = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        private void ReportBusyFile(string relativePath, string what, Exception ex)
        {
            bool first;
            lock (_busyFilesNotified)
                first = _busyFilesNotified.Add(relativePath);
            if (!first)
            {
                PdmLog.Debug($"{what} yine yapılamadı (dosya meşgul): {relativePath}: {ex.Message}");
                return;
            }
            PdmLog.Warn($"{what} yapılamadı, bir sonraki senkronda tekrar denenecek: {relativePath}", ex);
            RaiseNotification(
                $"⚠️ {Path.GetFileName(relativePath)} güncellenemedi: dosya başka bir programda (ör. SOLIDWORKS) açık. " +
                "Kapattığınızda otomatik güncellenecek.");
        }

        private void ClearBusyFile(string relativePath)
        {
            lock (_busyFilesNotified)
                _busyFilesNotified.Remove(relativePath);
        }

        private async Task<IReadOnlyList<LockRecord>> RefreshLocksAsync(CancellationToken ct)
        {
            _locksDirty = false; // Okumadan önce temizle: okuma sırasında gelen MarkLocksDirty kaybolmasın
            try
            {
                var locks = await _remote.ListAllLocksAsync(ct).ConfigureAwait(false);
                _cachedLocks = locks;
                _lastLockRefreshUtc = DateTime.UtcNow;
                return locks;
            }
            catch
            {
                _locksDirty = true;
                throw;
            }
        }

        public async Task GetLatestForFileAsync(string relativePath, CancellationToken ct)
        {
            var norm = VaultPathResolver.Normalize(relativePath);
            using var operation = _db.Operations.Begin(norm);
            var item = await _remote.GetFileByRelativePathAsync(norm, ct).ConfigureAwait(false)
                       ?? throw new FileNotFoundException($"Dosya Drive'da bulunamadı: {norm}");

            var locks = await _remote.ListLocksAsync(item.FileId, ct).ConfigureAwait(false);
            var activeLock = locks.OrderBy(l => l.CreatedTimeUtc).FirstOrDefault();
            bool lockedByMe = activeLock != null &&
                              string.Equals(activeLock.OwnerEmail, _currentUser.Email, StringComparison.OrdinalIgnoreCase);

            var fullLocalPath = GetFullLocalPath(norm);

            // Yazılabilir yerel dosya (check-out edilip düzenlenmiş olabilir) Drive'dakinden farklıysa ezmeden önce yedekle:
            // "Son sürümü al" kaydedilmemiş tasarım işini sessizce silmemeli.
            string? backupPath = null;
            if (File.Exists(fullLocalPath) && !new FileInfo(fullLocalPath).IsReadOnly)
            {
                var localMd5 = ComputeFileMd5(fullLocalPath);
                if (string.IsNullOrEmpty(item.Md5Checksum) ||
                    !string.Equals(localMd5, item.Md5Checksum, StringComparison.OrdinalIgnoreCase))
                {
                    backupPath = BuildConflictFilePath(fullLocalPath, _currentUser.EffectiveName);
                    File.Copy(fullLocalPath, backupPath, overwrite: false);
                    SetFileReadOnly(backupPath, false);
                    PdmLog.Info($"Son sürümü al öncesi yerel dosya yedeklendi: {norm} -> {backupPath}");
                }
            }

            await DownloadFileToDiskAsync(item.FileId, fullLocalPath, editable: lockedByMe && item.State == WorkflowState.Calismada, ct)
                .ConfigureAwait(false);
            ClearBusyFile(norm);
            if (backupPath != null)
                RaiseNotification(
                    $"{Path.GetFileName(norm)}: yerel değişiklikleriniz yedeklendi → {Path.GetFileName(backupPath)}");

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
                RejectedFor = item.RejectedFor,
                Description = item.Description,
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
                bool first = true;
                while (!ct.IsCancellationRequested)
                {
                    try
                    {
                        if (first)
                        {
                            first = false;
                            await RunFullSyncAsync(ct).ConfigureAwait(false);
                        }
                        var delaySec = Math.Max(5, _config.PollSeconds);
                        await Task.Delay(TimeSpan.FromSeconds(delaySec), ct).ConfigureAwait(false);
                        await PollChangesAsync(ct).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested)
                    {
                        // Normal kapanış
                        return;
                    }
                    catch (ObjectDisposedException) when (ct.IsCancellationRequested)
                    {
                        return;
                    }
                    catch (Exception ex)
                    {
                        // Tek bir turun hatası döngüyü durdurmasın: bir sonraki turda yeniden denenir.
                        PdmLog.Error("Arka plan senkron turu beklenmedik şekilde başarısız oldu; döngü devam ediyor.", ex);
                        try
                        {
                            await Task.Delay(TimeSpan.FromSeconds(Math.Max(5, _config.PollSeconds)), ct).ConfigureAwait(false);
                        }
                        catch (OperationCanceledException)
                        {
                            return;
                        }
                    }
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
            catch (Exception ex)
            {
                PdmLog.Warn("Arka plan döngüsü durdurulurken hata.", ex);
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

        private async Task<SyncSummary> ApplyActionsAsync(IReadOnlyList<SyncAction> actions, long operationStamp, CancellationToken ct)
        {
            // Kullanıcı kararı bekleyen çakışmalara dokunulmaz (indirme dosyanın üzerine yazardı).
            if (IsConflictPending != null)
                actions = actions.Where(a => !IsConflictPending(a.RelativePath)).ToList();

            // Tur sürerken check-in / check-out / undo gören dosya: plan eski bilgiye dayanıyor. Check-in'in yüklediği sürüm
            // "Drive'da başka değişiklik" sanılıp çakışma açılıyor, işlemden önce okunan kilit kayda geri yazılıp check-in
            // edilen dosya tekrar check-out görünüyordu. Bu turda atlanır, sonraki tur güncel bilgiyle planlar.
            var touched = actions.Where(a => _db.Operations.TouchedSince(a.RelativePath, operationStamp)).ToList();
            if (touched.Count > 0)
            {
                PdmLog.Debug($"Senkron: işlemi süren/yeni biten {touched.Count} eylem bu turda atlandı " +
                             $"({string.Join(", ", touched.Select(a => a.RelativePath).Distinct(StringComparer.OrdinalIgnoreCase))}).");
                MarkLocksDirty();
                actions = actions.Except(touched).ToList();
            }

            var summary = new SyncSummary();
            var maxParallel = Math.Max(1, _config.MaxParallelDownloads);
            using var downloadLimiter = new SemaphoreSlim(maxParallel, maxParallel);

            var downloadActions = actions.Where(a => a.Type == SyncActionType.Download).ToList();

            // Drive'da taşınan / yeniden adlandırılan dosya: aynı FileId yeni yolda "indir", eski yolda "kaldır" olarak gelir.
            // Eski yerel kopya değişmemişse (DeleteLocal yalnızca bu durumda üretilir) ve içeriği Drive'dakiyle aynıysa yeniden
            // indirmek yerine yerelde taşınır (büyük montajlarda saniyeler/dakikalar kazandırır).
            var moveSources = actions
                .Where(a => a.Type == SyncActionType.DeleteLocal && !string.IsNullOrEmpty(a.UpdatedVaultFile.FileId))
                .GroupBy(a => a.UpdatedVaultFile.FileId, StringComparer.Ordinal)
                .ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);

            int downloaded = 0;
            var downloadTasks = downloadActions.Select(async action =>
            {
                await downloadLimiter.WaitAsync(ct).ConfigureAwait(false);
                try
                {
                    var fullPath = GetFullLocalPath(action.RelativePath);
                    bool editable = action.UpdatedVaultFile.Status == LocalSyncStatus.CheckedOutByMe &&
                                    action.UpdatedVaultFile.State == WorkflowState.Calismada;

                    if (!(moveSources.TryGetValue(action.UpdatedVaultFile.FileId, out var source) &&
                          TryMoveLocalInsteadOfDownload(source, action, fullPath, editable)))
                    {
                        await DownloadFileToDiskAsync(action.UpdatedVaultFile.FileId, fullPath, editable, ct).ConfigureAwait(false);
                    }

                    var fi = new FileInfo(fullPath);
                    action.UpdatedVaultFile.Md5 = ComputeFileMd5(fullPath);
                    action.UpdatedVaultFile.LocalMtimeTicks = fi.LastWriteTimeUtc.Ticks;
                    action.UpdatedVaultFile.Size = fi.Length;
                    _db.UpsertFile(action.UpdatedVaultFile);
                    ClearBusyFile(action.RelativePath);
                    Interlocked.Increment(ref downloaded);

                    RaiseNotification(
                        $"Güncellendi: {action.RelativePath} ({action.UpdatedVaultFile.FormattedRevVer})");
                }
                catch (Exception ex) when (IsLocalFileAccessError(ex))
                {
                    // Dosya SOLIDWORKS'te açık vb.: bir sonraki senkronda yeniden indirilir. Kayda yalnızca "Drive'da daha yeni
                    // sürüm var" bilgisi yazılır (taban ve MD5 eski kalır): eklenti "Son sürümü al?" diye sorabilsin.
                    ReportBusyFile(action.RelativePath, "İndirme", ex);
                    var existing = _db.GetByRelativePath(action.RelativePath);
                    if (existing != null && !string.IsNullOrEmpty(existing.FileId) &&
                        !string.Equals(existing.RemoteRevisionId, action.UpdatedVaultFile.RemoteRevisionId, StringComparison.Ordinal))
                    {
                        existing.RemoteRevisionId = action.UpdatedVaultFile.RemoteRevisionId;
                        _db.UpsertFile(existing);
                    }
                }
                finally
                {
                    downloadLimiter.Release();
                }
            });

            await Task.WhenAll(downloadTasks).ConfigureAwait(false);
            summary.DownloadedCount = downloaded;

            string? trashBatchFolder = null;
            foreach (var action in actions.Where(a => a.Type != SyncActionType.Download))
            {
                try
                {
                    trashBatchFolder = await ApplyNonDownloadActionAsync(action, summary, trashBatchFolder, ct).ConfigureAwait(false);
                }
                catch (Exception ex) when (IsLocalFileAccessError(ex))
                {
                    ReportBusyFile(action.RelativePath, action.Type.ToString(), ex);
                }
            }

            return summary;
        }

        private bool TryMoveLocalInsteadOfDownload(SyncAction source, SyncAction download, string targetFullPath, bool editable)
        {
            var remoteMd5 = download.Remote?.Md5Checksum;
            if (string.IsNullOrEmpty(remoteMd5) ||
                !string.Equals(source.UpdatedVaultFile.Md5, remoteMd5, StringComparison.OrdinalIgnoreCase))
                return false;

            var sourceFullPath = GetFullLocalPath(source.RelativePath);
            if (!File.Exists(sourceFullPath) || File.Exists(targetFullPath))
                return false;

            try
            {
                // Kayıttaki MD5 eski olabilir: taşımadan önce diskteki içerik doğrulanır.
                if (!string.Equals(ComputeFileMd5(sourceFullPath), remoteMd5, StringComparison.OrdinalIgnoreCase))
                    return false;
                var dir = Path.GetDirectoryName(targetFullPath);
                if (!string.IsNullOrEmpty(dir))
                    Directory.CreateDirectory(dir);
                SetFileReadOnly(sourceFullPath, false);
                File.Move(sourceFullPath, targetFullPath);
                SetFileReadOnly(targetFullPath, !editable);
                PdmLog.Info($"Drive'da taşınan dosya yerelde taşındı (yeniden indirilmedi): {source.RelativePath} -> {download.RelativePath}");
                return true;
            }
            catch (Exception ex) when (IsLocalFileAccessError(ex))
            {
                PdmLog.Debug($"Yerel taşıma yapılamadı, indirilecek: {source.RelativePath} -> {download.RelativePath}: {ex.Message}");
                return false;
            }
        }

        private async Task<string?> ApplyNonDownloadActionAsync(SyncAction action, SyncSummary summary, string? trashBatchFolder, CancellationToken ct)
        {
            {
                var fullPath = GetFullLocalPath(action.RelativePath);
                switch (action.Type)
                {
                    case SyncActionType.Conflict:
                    {
                        summary.ConflictCount++;
                        if (ConflictHandler != null && File.Exists(fullPath) && ConflictHandler(action.RelativePath, action.Reason ?? string.Empty))
                        {
                            // Kullanıcı karar verecek (bilgisayardaki mi, kasadaki mi): dosyaya ve kayda dokunulmaz.
                            var existing = _db.GetByRelativePath(action.RelativePath);
                            if (existing != null && !string.IsNullOrEmpty(existing.FileId))
                            {
                                existing.Status = LocalSyncStatus.Conflict;
                                _db.UpsertFile(existing);
                            }
                            else
                            {
                                // Yerelde kayıt yok / kasada değil sanılıyordu: çakışma penceresinin iki seçeneği de Drive
                                // kimliğine ihtiyaç duyar. Kayıt kasadaki dosyaya bağlanır; mtime 0: MD5 önbelleği yereldeki
                                // farklı içeriği kasadakiyle aynı sanmasın.
                                var linked = action.UpdatedVaultFile.Clone();
                                linked.Status = LocalSyncStatus.Conflict;
                                linked.LocalMtimeTicks = 0;
                                _db.UpsertFile(linked);
                            }
                            break;
                        }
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
                            RaiseNotification(
                                $"Çakışma korundu: {Path.GetFileName(conflictPath)} oluşturuldu.");
                        }
                        _db.UpsertFile(action.UpdatedVaultFile);
                        break;
                    }

                    case SyncActionType.DeleteLocal:
                    {
                        if (File.Exists(fullPath))
                        {
                            summary.DeletedCount++;
                            trashBatchFolder ??= Path.Combine(
                                _localVaultRoot,
                                VaultPathResolver.LocalTrashFolderName,
                                DateTime.Now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture));

                            var trashedPath = MoveToLocalTrash(fullPath, action.RelativePath, trashBatchFolder);
                            PdmLog.Info($"Drive'da bulunamayan dosya .pdmtrash'e taşındı: {action.RelativePath} -> {trashedPath}");
                            RaiseNotification(
                                $"Drive'dan silinmiş: {Path.GetFileName(action.RelativePath)} → {VaultPathResolver.LocalTrashFolderName} klasörüne taşındı.");
                        }
                        _db.DeleteByRelativePath(action.RelativePath);
                        break;
                    }

                    case SyncActionType.KeepOrphanedLocal:
                    {
                        // Diske dokunma. Sadece ilk tespitte bildir (her poll'da tekrar uyarı vermesin).
                        var previous = _db.GetByRelativePath(action.RelativePath);
                        if (previous == null || previous.Status != LocalSyncStatus.Conflict)
                        {
                            summary.ConflictCount++;
                            PdmLog.Warn($"Drive'da bulunamayan dosya korunuyor: {action.RelativePath} — {action.Reason}");
                            RaiseNotification( $"⚠️ {Path.GetFileName(action.RelativePath)}: {action.Reason}");
                        }
                        _db.UpsertFile(action.UpdatedVaultFile);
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

            return trashBatchFolder;
        }

        /// <summary>
        /// Dosyayı kalıcı silmek yerine &lt;kasa&gt;/.pdmtrash/&lt;zaman&gt;/&lt;göreli yol&gt; altına taşır.
        /// </summary>
        private static string MoveToLocalTrash(string fullPath, string relativePath, string trashBatchFolder)
        {
            var target = Path.Combine(
                trashBatchFolder,
                VaultPathResolver.Normalize(relativePath).Replace('/', Path.DirectorySeparatorChar));

            var targetDir = Path.GetDirectoryName(target);
            if (!string.IsNullOrEmpty(targetDir))
                Directory.CreateDirectory(targetDir);

            var trashRoot = Path.GetDirectoryName(trashBatchFolder);
            if (!string.IsNullOrEmpty(trashRoot))
            {
                try
                {
                    var di = new DirectoryInfo(trashRoot);
                    if ((di.Attributes & FileAttributes.Hidden) == 0)
                        di.Attributes |= FileAttributes.Hidden;
                }
                catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
                {
                    PdmLog.Warn($".pdmtrash gizli yapılamadı: {trashRoot}", ex);
                }
            }

            if (File.Exists(target))
            {
                var dir = Path.GetDirectoryName(target) ?? string.Empty;
                var name = Path.GetFileNameWithoutExtension(target);
                var ext = Path.GetExtension(target);
                target = Path.Combine(dir, $"{name}.{Guid.NewGuid():N}{ext}");
            }

            SetFileReadOnly(fullPath, false);
            File.Move(fullPath, target);
            return target;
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

            try
            {
                using (var fs = new FileStream(tempPath, FileMode.Create, FileAccess.Write, FileShare.None))
                {
                    await _remote.DownloadAsync(fileId, fs, ct).ConfigureAwait(false);
                }
            }
            catch
            {
                TryDeleteTemp(tempPath);
                throw;
            }

            if (File.Exists(fullPath))
            {
                try
                {
                    SetFileReadOnly(fullPath, false);
                    File.Delete(fullPath);
                }
                catch (Exception ex) when (IsLocalFileAccessError(ex))
                {
                    TryDeleteTemp(tempPath);
                    throw new IOException(
                        $"'{Path.GetFileName(fullPath)}' başka bir program (ör. SOLIDWORKS) tarafından açık olduğu için güncellenemedi. " +
                        "Dosyayı kapatıp tekrar deneyin.", ex);
                }
            }

            File.Move(tempPath, fullPath);
            SetFileReadOnly(fullPath, !editable);
        }

        private static void TryDeleteTemp(string tempPath)
        {
            try
            {
                if (File.Exists(tempPath))
                {
                    SetFileReadOnly(tempPath, false);
                    File.Delete(tempPath);
                }
            }
            catch (Exception ex) when (IsLocalFileAccessError(ex))
            {
                PdmLog.Debug($"Geçici dosya silinemedi: {tempPath}: {ex.Message}");
            }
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
                    try
                    {
                        md5 = ComputeFileMd5(filePath);
                    }
                    catch (Exception ex) when (IsLocalFileAccessError(ex))
                    {
                        // Başka bir program dosyayı okumaya bile kapatmış: bu turda son bilinen MD5 ile devam edilir;
                        // hiç bilinmiyorsa dosya bu tur atlanır. Tek dosya yüzünden bütün senkron düşmemeli.
                        PdmLog.Debug($"Yerel dosya okunamadı, bu tur atlanıyor: {rel}: {ex.Message}");
                        if (cached == null || string.IsNullOrEmpty(cached.Md5))
                            continue;
                        md5 = cached.Md5;
                    }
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
            catch (Exception ex)
            {
                // Dosya oluşturulurken kilitli olabilir (SOLIDWORKS hâlâ yazıyor); bir sonraki taramada yakalanır.
                PdmLog.Debug($"Yeni yerel dosya işlenemedi ({fullPath}): {ex.GetType().Name}: {ex.Message}");
            }
        }

        private void SetOfflineState(bool offline)
        {
            if (IsOffline != offline)
            {
                IsOffline = offline;
                RaiseConnectivity(!offline);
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

            var stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture);
            // Aynı saniyede ikinci yedek (ör. işlem tekrar denendi) öncekinin üzerine yazmasın / "zaten var" hatası vermesin.
            var path = Path.Combine(dir, $"{nameNoExt}.conflict-{safeUser}-{stamp}{ext}");
            for (int i = 2; File.Exists(path); i++)
                path = Path.Combine(dir, $"{nameNoExt}.conflict-{safeUser}-{stamp}-{i}{ext}");
            return path;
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
            // _syncMutex bilerek dispose edilmez: yeniden bağlanırken eski motor dispose edildiğinde hâlâ süren bir senkron veya
            // IPC isteği semaforu bırakırken ObjectDisposedException alıyordu. AvailableWaitHandle kullanılmadığından
            // SemaphoreSlim'in yönetilmeyen kaynağı yok.
        }
    }
}
