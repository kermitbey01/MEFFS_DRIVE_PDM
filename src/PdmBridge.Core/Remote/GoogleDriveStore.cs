using System;
using System.Collections.Concurrent;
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
using PdmBridge.Core.Diagnostics;
using PdmBridge.Core.Models;
using PdmBridge.Core.Vault;
using DriveFile = Google.Apis.Drive.v3.Data.File;

namespace PdmBridge.Core.Remote
{
    public sealed class GoogleDriveStore : IRemoteStore
    {
        private const string FolderMimeType = "application/vnd.google-apps.folder";
        private const string DefaultFileFields =
            "id,name,parents,mimeType,trashed,md5Checksum,size,modifiedTime,headRevisionId,appProperties,description";
        private const string LockFileFields = "id,name,parents,createdTime,appProperties";
        private const int MaxPageSize = 1000;
        private const int HistoryDownloadParallelism = 6;

        private readonly DriveService _service;
        private readonly string _vaultRootFolderId;
        private string? _sharedDriveId;

        // Ayarlarda Shared Drive ID boşsa, kasa kökünün bağlı olduğu Shared Drive bir kez sorulup bulunur.
        // Bulunmazsa sorgular "drive" kapsamı olmadan tüm kullanıcı Drive'ında çalışır: hem yavaş
        // (kasayla ilgisiz dosyalar sayfalanır) hem de eksik (başkalarının yüklediği dosyalar gelmeyebilir).
        private bool _driveScopeResolved;
        // Kasa köküne erişim yok (404/403) uyarısı her denemede yığın iziyle tekrar yazılmasın.
        private bool _vaultRootAccessWarned;
        private sealed class VaultJsonCache
        {
            public VaultJsonCache(string md5, string json) { Md5 = md5; Json = json; }
            public string Md5 { get; }
            public string Json { get; }
        }

        private volatile VaultJsonCache? _vaultJsonCache;
        private readonly SemaphoreSlim _driveScopeGate = new SemaphoreSlim(1, 1);

        // ---- Sunucu saati ----
        // Bilgisayar saati kayık olabilir (ölçülen örnek: +13 sn). Drive'a yazılan zamanlar sunucu saatiyle alınır:
        //  - kaba örnek: Drive yanıtının HTTP "Date" başlığı (1 sn çözünürlük), açılışta ve tam listelemede;
        //  - hassas örnek: oluşturduğumuz kilit / geçmiş dosyasının sunucu createdTime değeri (ms çözünürlük).
        private long _clockOffsetTicks;          // sunucu - yerel
        private DateTime _lastPreciseSampleUtc = DateTime.MinValue;

        public DateTime ServerUtcNow => DateTime.UtcNow.AddTicks(Interlocked.Read(ref _clockOffsetTicks));

        /// <summary>Sunucu saati ile bu bilgisayarın saati arasındaki fark (pozitif: bilgisayar geride).</summary>
        public TimeSpan ServerClockOffset => TimeSpan.FromTicks(Interlocked.Read(ref _clockOffsetTicks));

        internal void RecordServerTimeSample(DateTime serverUtc, DateTime localSentUtc, DateTime localReceivedUtc, bool precise)
        {
            var roundTrip = localReceivedUtc - localSentUtc;
            if (roundTrip < TimeSpan.Zero || roundTrip > TimeSpan.FromSeconds(10))
                return; // Çok uzun süren istekten gelen örnek güvenilmez

            // Kaba (Date başlığı) örnekler, yakın zamanda hassas örnek alındıysa onu ezmesin.
            if (!precise && DateTime.UtcNow - _lastPreciseSampleUtc < TimeSpan.FromMinutes(30))
                return;

            var localMid = localSentUtc + TimeSpan.FromTicks(roundTrip.Ticks / 2);
            var newOffset = serverUtc - localMid;
            var oldOffset = TimeSpan.FromTicks(Interlocked.Exchange(ref _clockOffsetTicks, newOffset.Ticks));
            if (precise)
                _lastPreciseSampleUtc = DateTime.UtcNow;

            if (Math.Abs((newOffset - oldOffset).TotalSeconds) >= 1)
            {
                PdmLog.Info($"Sunucu saat farkı güncellendi: {newOffset.TotalSeconds:+0.0;-0.0} sn " +
                            $"({(newOffset < TimeSpan.Zero ? "bu bilgisayarın saati ileride" : "bu bilgisayarın saati geride")}; " +
                            $"Drive'a yazılan zamanlar sunucu saatine göre düzeltiliyor).");
            }
        }

        /// <summary>Tek bir hafif istekle (about) sunucu saatini HTTP Date başlığından okur. Hata fırlatmaz.</summary>
        public async Task TryRefreshServerClockAsync(CancellationToken ct)
        {
            try
            {
                var sent = DateTime.UtcNow;
                using var resp = await _service.HttpClient
                    .GetAsync(_service.BaseUri + "about?fields=kind", ct)
                    .ConfigureAwait(false);
                var received = DateTime.UtcNow;

                if (resp.Headers.Date.HasValue)
                {
                    // Date tam saniyeye kesilir; ortalama hatayı azaltmak için yarım saniye eklenir.
                    RecordServerTimeSample(resp.Headers.Date.Value.UtcDateTime.AddMilliseconds(500), sent, received, precise: false);
                }
            }
            catch (Exception ex) when (!(ex is OperationCanceledException))
            {
                PdmLog.Debug($"Sunucu saati okunamadı: {ex.GetType().Name}: {ex.Message}");
            }
        }

        /// <summary>Sorgularda kullanılan Shared Drive ID'si (ayardan ya da otomatik bulunan); My Drive ise null.</summary>
        public string? EffectiveSharedDriveId => _sharedDriveId;

        /// <summary>Teşhis: son tam listelemede Drive'ın döndürdüğü ham dosya sayısı (filtrelemeden önce).</summary>
        public int LastTreeRawFileCount { get; private set; }

        /// <summary>Teşhis: son tam listelemenin kaç sayfa sürdüğü.</summary>
        public int LastTreePageCount { get; private set; }
        private string _systemFolderName;

        // Bellek içi Drive ağacı aynası (id -> DriveFile). null = henüz yüklenmedi.
        // ListTreeAsync ile baştan doldurulur, GetChangesAsync ile artımlı güncellenir.
        private readonly object _treeGate = new object();
        private Dictionary<string, DriveFile>? _treeById;

        // Sistem klasörleri (locks/history/users) hiç silinmediği için ID'leri güvenle önbelleklenir.
        private readonly ConcurrentDictionary<string, string> _systemFolderIds =
            new ConcurrentDictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        // EnsureFolderByPathAsync'in bulduğu/oluşturduğu klasörler (yol → ID). Klasör yapısı kurulurken aynı ata klasörler
        // (MEF27, MEF27/10_CH_Chassis...) her alt klasör için tekrar sorgulanmasın diye. Klasör silinince temizlenir.
        private readonly ConcurrentDictionary<string, string> _ensuredFolderIds =
            new ConcurrentDictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        private readonly SemaphoreSlim _folderCreateGate = new SemaphoreSlim(1, 1);

        // Olay dosyaları değişmez (immutable); bir kez indirilen geçmiş kaydı tekrar indirilmez.
        private readonly ConcurrentDictionary<string, HistoryEntry> _historyEventCache =
            new ConcurrentDictionary<string, HistoryEntry>(StringComparer.Ordinal);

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

            // İçerik değişmediyse (aynı md5) tekrar indirme: her tam senkronda ~1 sn kazandırır.
            // Her seferinde yeniden çözümlenir, böylece çağıranlar kendi kopyalarını değiştirebilir.
            string json;
            var cache = _vaultJsonCache;
            if (cache != null &&
                !string.IsNullOrEmpty(cfgItem.Md5Checksum) &&
                string.Equals(cache.Md5, cfgItem.Md5Checksum, StringComparison.OrdinalIgnoreCase))
            {
                json = cache.Json;
            }
            else
            {
                using var ms = new MemoryStream();
                await DownloadAsync(cfgItem.FileId, ms, ct).ConfigureAwait(false);
                json = Encoding.UTF8.GetString(ms.ToArray());
                if (!string.IsNullOrEmpty(cfgItem.Md5Checksum))
                    _vaultJsonCache = new VaultJsonCache(cfgItem.Md5Checksum, json);
            }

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
            var currentPath = string.Empty;

            foreach (var seg in segments)
            {
                currentPath = currentPath.Length == 0 ? seg : currentPath + "/" + seg;
                if (_ensuredFolderIds.TryGetValue(currentPath, out var knownId))
                {
                    currentParentId = knownId;
                    continue;
                }

                var existing = await FindChildAsync(currentParentId, seg, onlyFolder: true, ct).ConfigureAwait(false);
                if (existing != null)
                {
                    currentParentId = existing.Id;
                }
                else
                {
                    // Oluşturma tek kapıdan: aynı anda iki işlem (paralel check-in / taşıma) aynı yeni klasörü bulamayıp ikisi
                    // de oluşturursa Drive'da aynı adlı iki klasör doğar ve dosyalar ikisine dağılırdı. Kapı içinde yeniden bakılır.
                    await _folderCreateGate.WaitAsync(ct).ConfigureAwait(false);
                    try
                    {
                        if (_ensuredFolderIds.TryGetValue(currentPath, out var raced))
                        {
                            currentParentId = raced;
                            continue;
                        }
                        var again = await FindChildAsync(currentParentId, seg, onlyFolder: true, ct).ConfigureAwait(false);
                        if (again != null)
                        {
                            currentParentId = again.Id;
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
                        _ensuredFolderIds[currentPath] = currentParentId;
                    }
                    finally
                    {
                        _folderCreateGate.Release();
                    }
                    continue;
                }
                _ensuredFolderIds[currentPath] = currentParentId;
            }

            return currentParentId;
        }

        /// <summary>
        /// Shared Drive ID ayarlanmamışsa kasa kök klasörünün driveId'sini bir kez sorar.
        /// Hata olursa kapsam belirlenmemiş kalır ve bir sonraki çağrıda tekrar denenir.
        /// </summary>
        public async Task EnsureDriveScopeAsync(CancellationToken ct)
        {
            if (_driveScopeResolved)
                return;

            await _driveScopeGate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                if (_driveScopeResolved)
                    return;

                if (_sharedDriveId == null)
                {
                    var req = _service.Files.Get(_vaultRootFolderId);
                    req.SupportsAllDrives = true;
                    req.Fields = "id,driveId";
                    var root = await ExecuteWithRetryAsync(() => req.ExecuteAsync(ct), ct).ConfigureAwait(false);

                    if (!string.IsNullOrEmpty(root?.DriveId))
                    {
                        _sharedDriveId = root!.DriveId;
                        PdmLog.Info($"Kasa kökü bir Shared Drive'da; sorgular bu Drive ile sınırlandı (driveId={_sharedDriveId}).");
                    }
                    else
                    {
                        PdmLog.Info("Kasa kökü My Drive'da (Shared Drive değil); sorgular kullanıcı Drive'ında çalışacak.");
                    }
                }

                _driveScopeResolved = true;
                if (_vaultRootAccessWarned)
                {
                    _vaultRootAccessWarned = false;
                    PdmLog.Info("Kasa kök klasörüne erişim sağlandı.");
                }

                // İlk bağlantıda sunucu saatini de öğren (ilk geçmiş/kilit kaydı yazılmadan önce).
                await TryRefreshServerClockAsync(ct).ConfigureAwait(false);
            }
            catch (GoogleApiException ex) when (ex.HttpStatusCode == HttpStatusCode.NotFound ||
                                                ex.HttpStatusCode == HttpStatusCode.Forbidden)
            {
                // Drive, erişim izni olmayan klasör için de 404 döner: bu hesap kasa klasörünü (ya da Shared Drive'ı) göremiyor.
                if (!_vaultRootAccessWarned)
                {
                    _vaultRootAccessWarned = true;
                    PdmLog.Warn($"Kasa kök klasörüne erişilemiyor (Drive {(int)ex.HttpStatusCode}, klasör {_vaultRootFolderId}). " +
                                "Oturum açan Google hesabı kasanın Shared Drive'ına üye değil ya da klasör silinmiş/taşınmış. " +
                                "Yöneticiden hesabı Shared Drive'a (en az 'İçerik yöneticisi') eklemesini isteyin; erişim verilince kendiliğinden düzelir.", ex);
                }
            }
            catch (Exception ex) when (!(ex is OperationCanceledException))
            {
                PdmLog.Warn("Kasa kökünün Shared Drive bilgisi alınamadı; bu çağrı kapsam sınırlaması olmadan devam ediyor.", ex);
            }
            finally
            {
                _driveScopeGate.Release();
            }
        }

        public async Task<string> GetStartPageTokenAsync(CancellationToken ct)
        {
            await EnsureDriveScopeAsync(ct).ConfigureAwait(false);
            var req = _service.Changes.GetStartPageToken();
            req.SupportsAllDrives = true;
            if (!string.IsNullOrEmpty(_sharedDriveId))
                req.DriveId = _sharedDriveId;

            var res = await ExecuteWithRetryAsync(() => req.ExecuteAsync(ct), ct).ConfigureAwait(false);
            return res.StartPageTokenValue;
        }

        public async Task<IReadOnlyList<RemoteItem>> ListTreeAsync(CancellationToken ct)
        {
            // Tam listeleme (açılış + 30 dk'da bir) sırasında saat farkı da tazelenir; paralel, ek bekleme yok.
            var clockTask = TryRefreshServerClockAsync(ct);
            var (allFiles, pages) = await ListFilesWithPagesAsync("trashed = false", DefaultFileFields, ct).ConfigureAwait(false);
            await clockTask.ConfigureAwait(false);
            // Yol → klasör ID önbelleği en fazla bir tam listeleme aralığı (30 dk) yaşasın: başka bir bilgisayarın yaptığı
            // klasör taşıma/yeniden adlandırma bu sürede yakalanır.
            _ensuredFolderIds.Clear();
            LastTreeRawFileCount = allFiles.Count;
            LastTreePageCount = pages;
            return ReplaceTree(allFiles);
        }

        /// <summary>Ağaç önbelleğini verilen tam listeyle değiştirir (ağ çağrısı yok; testlerde de kullanılır).</summary>
        internal IReadOnlyList<RemoteItem> ReplaceTree(IEnumerable<DriveFile> allFiles)
        {
            // ToDictionary yerine indexer: sayfalama sırasında değişen dosya iki sayfada görünebilir.
            var byId = new Dictionary<string, DriveFile>(StringComparer.Ordinal);
            foreach (var f in allFiles)
            {
                if (f?.Id != null && f.Trashed != true)
                    byId[f.Id] = f;
            }

            lock (_treeGate)
            {
                _treeById = byId;
                return BuildTreeItems(byId);
            }
        }

        /// <summary>Test/teşhis: sistem klasör ID'sini önbelleğe elle koyar.</summary>
        internal void SetSystemFolderIdForTest(string subFolder, string folderId) =>
            _systemFolderIds[SystemFolderKey(subFolder)] = folderId;

        public async Task<IReadOnlyList<RemoteItem>> GetCachedTreeAsync(CancellationToken ct)
        {
            lock (_treeGate)
            {
                if (_treeById != null)
                    return BuildTreeItems(_treeById);
            }

            return await ListTreeAsync(ct).ConfigureAwait(false);
        }

        public async Task<ChangeBatch> GetChangesAsync(string pageToken, CancellationToken ct)
        {
            await EnsureDriveScopeAsync(ct).ConfigureAwait(false);
            var batch = new ChangeBatch { NextPageToken = pageToken };
            var changedById = new Dictionary<string, DriveFile>(StringComparer.Ordinal);
            var removedIds = new List<string>();

            string? currentToken = pageToken;
            while (!string.IsNullOrEmpty(currentToken))
            {
                var req = _service.Changes.List(currentToken);
                req.SupportsAllDrives = true;
                req.IncludeItemsFromAllDrives = true;
                if (!string.IsNullOrEmpty(_sharedDriveId))
                    req.DriveId = _sharedDriveId;
                req.Fields = $"nextPageToken, newStartPageToken, changes(fileId, removed, file({DefaultFileFields}))";
                req.PageSize = MaxPageSize;

                var res = await ExecuteWithRetryAsync(() => req.ExecuteAsync(ct), ct).ConfigureAwait(false);
                if (res.Changes != null)
                {
                    foreach (var ch in res.Changes)
                    {
                        if (string.IsNullOrEmpty(ch.FileId))
                            continue; // Shared drive'ın kendisiyle ilgili değişiklik (changeType=drive)

                        if (ch.Removed == true || ch.File == null || ch.File.Trashed == true)
                        {
                            changedById.Remove(ch.FileId);
                            removedIds.Add(ch.FileId);
                        }
                        else
                        {
                            changedById[ch.FileId] = ch.File;
                            removedIds.Remove(ch.FileId);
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

            ApplyChangeSet(batch, changedById, removedIds);
            return batch;
        }

        /// <summary>
        /// Changes feed'den okunan değişiklikleri ağaç önbelleğine uygular ve partiyi doldurur
        /// (ağ çağrısı yok; testlerde de kullanılır).
        /// </summary>
        internal void ApplyChangeSet(ChangeBatch batch, Dictionary<string, DriveFile> changedById, IReadOnlyList<string> removedIds)
        {
            _systemFolderIds.TryGetValue(SystemFolderKey("locks"), out var locksFolderId);

            lock (_treeGate)
            {
                var tree = _treeById;
                bool locksChanged = false;

                foreach (var id in removedIds)
                {
                    if (tree == null)
                    {
                        locksChanged = true; // Önbellek yok: silinen dosyanın kilit olup olmadığını bilemeyiz.
                        continue;
                    }

                    if (tree.TryGetValue(id, out var old))
                    {
                        locksChanged |= locksFolderId == null || IsChildOf(old, locksFolderId);
                        tree.Remove(id);
                        batch.RemovedFileIds.Add(id);
                    }
                }

                foreach (var f in changedById.Values)
                    locksChanged |= locksFolderId == null || IsChildOf(f, locksFolderId);

                if (tree != null)
                {
                    ApplyChangedFilesToTree(tree, changedById);

                    var memo = new Dictionary<string, string?>(StringComparer.Ordinal);
                    foreach (var f in changedById.Values)
                    {
                        if (f.Id != _vaultRootFolderId && TryResolvePath(f, tree, memo, out var relPath))
                            batch.ChangedItems.Add(MapToRemoteItem(f, relPath));
                    }
                }
                else
                {
                    foreach (var f in changedById.Values)
                        batch.ChangedItems.Add(MapToRemoteItem(f, string.Empty));
                }

                batch.LocksChanged = locksChanged;
            }
        }

        /// <summary>
        /// Değişen dosyaları ağaca uygular. Sadece zaten ağaçta olan veya ebeveyni ağaçta/kökte olan
        /// dosyalar eklenir (My Drive modunda kasayla ilgisiz dosyalar önbelleği şişirmesin diye).
        /// Aynı partide hem klasör hem içeriği gelebileceği için ilerleme durana kadar tekrarlanır.
        /// </summary>
        private void ApplyChangedFilesToTree(Dictionary<string, DriveFile> tree, Dictionary<string, DriveFile> changedById)
        {
            var pending = changedById.Values.ToList();
            bool progress = true;
            while (pending.Count > 0 && progress)
            {
                progress = false;
                for (int i = pending.Count - 1; i >= 0; i--)
                {
                    var f = pending[i];
                    var parentId = f.Parents?.FirstOrDefault();
                    bool belongs = tree.ContainsKey(f.Id) ||
                                   f.Id == _vaultRootFolderId ||
                                   (parentId != null && (parentId == _vaultRootFolderId || tree.ContainsKey(parentId)));
                    if (!belongs)
                        continue;

                    tree[f.Id] = f;
                    pending.RemoveAt(i);
                    progress = true;
                }
            }
        }

        private List<RemoteItem> BuildTreeItems(Dictionary<string, DriveFile> byId)
        {
            var memo = new Dictionary<string, string?>(StringComparer.Ordinal);
            var results = new List<RemoteItem>(byId.Count);

            foreach (var f in byId.Values)
            {
                if (f.Id == _vaultRootFolderId)
                    continue;

                if (!TryResolvePath(f, byId, memo, out var relPath))
                    continue;

                results.Add(MapToRemoteItem(f, relPath));
            }

            return results;
        }

        private static bool IsChildOf(DriveFile f, string folderId) =>
            f.Parents != null && f.Parents.Contains(folderId);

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

            // Hızlı yol: yol her klasör için ayrı bir Drive sorgusuyla yürünüyordu (arşiv yolu 7 ardışık istek = ~2 sn).
            // Bilinen en derin ata klasörden başlanır; bulunamazsa önbellek bayat olabilir, baştan doğrulanarak tekrar yürünür.
            int startIndex = 0;
            var startParentId = _vaultRootFolderId;
            var prefix = string.Empty;
            for (int i = segments.Length - 2; i >= 0; i--)
            {
                var ancestor = string.Join("/", segments, 0, i + 1);
                if (_ensuredFolderIds.TryGetValue(ancestor, out var cachedId))
                {
                    startIndex = i + 1;
                    startParentId = cachedId;
                    prefix = ancestor;
                    break;
                }
            }

            var result = await WalkPathAsync(segments, startIndex, startParentId, prefix, norm, ct).ConfigureAwait(false);
            if (result == null && startIndex > 0)
                result = await WalkPathAsync(segments, 0, _vaultRootFolderId, string.Empty, norm, ct).ConfigureAwait(false);
            return result;
        }

        private async Task<RemoteItem?> WalkPathAsync(string[] segments, int startIndex, string startParentId, string prefix,
            string norm, CancellationToken ct)
        {
            var currentParentId = startParentId;
            var currentPath = prefix;
            for (int i = startIndex; i < segments.Length; i++)
            {
                bool isLast = i == segments.Length - 1;
                var found = await FindChildAsync(currentParentId, segments[i], onlyFolder: !isLast, ct).ConfigureAwait(false);
                if (found == null)
                    return null;
                if (isLast)
                    return MapToRemoteItem(found, norm);
                currentParentId = found.Id;
                currentPath = currentPath.Length == 0 ? segments[i] : currentPath + "/" + segments[i];
                _ensuredFolderIds[currentPath] = currentParentId;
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
            // Drive revizyonu sabitlenmez: her sürümün kalıcı kopyası _Versiyonlar arşivinde. Sabitlemek depoyu iki katına çıkarır ve
            // Drive dosya başına en fazla 200 sabit revizyona izin verdiği için 200. check-in'den sonra yükleme hata verirdi.
            updateReq.KeepRevisionForever = false;
            updateReq.Fields = DefaultFileFields;

            var uploadProgress = await updateReq.UploadAsync(ct).ConfigureAwait(false);
            if (uploadProgress.Status == UploadStatus.Failed)
                throw uploadProgress.Exception ?? new IOException("Drive dosya güncellemesi başarısız oldu.");

            return MapToRemoteItem(updateReq.ResponseBody, updateReq.ResponseBody.Name);
        }

        public async Task<RemoteItem?> CopyFileToPathAsync(
            string sourceFileId,
            string targetRelativePath,
            WorkflowState state,
            string revision,
            int version,
            string checkInByEmail,
            CancellationToken ct)
        {
            var norm = VaultPathResolver.Normalize(targetRelativePath);
            if (await GetFileByRelativePathAsync(norm, ct).ConfigureAwait(false) != null)
                return null;

            var folderPath = VaultPathResolver.Normalize(Path.GetDirectoryName(norm) ?? string.Empty);
            var parentId = await EnsureFolderByPathAsync(folderPath, ct).ConfigureAwait(false);
            var meta = new DriveFile
            {
                Name = Path.GetFileName(norm),
                Parents = new List<string> { parentId },
                AppProperties = BuildAppProperties(state, revision, version, checkInByEmail, null, null)
            };

            // Tekrar deneme yok: yanıt kaybolursa ikinci bir kopya doğardı; hata olursa çağıran yüklemeye geçer.
            var req = _service.Files.Copy(meta, sourceFileId);
            req.SupportsAllDrives = true;
            req.Fields = DefaultFileFields;
            var created = await req.ExecuteAsync(ct).ConfigureAwait(false)
                          ?? throw new IOException($"Drive kopyası oluşturulamadı: {norm}");
            return MapToRemoteItem(created, norm);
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
            createReq.KeepRevisionForever = false;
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
            CancellationToken ct,
            string? rejectedFor = null)
        {
            var props = BuildAppProperties(state, revision, version, checkInByEmail, approvedByEmail, approvedAtUtc);
            // Red işareti: null = değiştirme, "" = temizle (boş değer "reddedilmemiş" sayılır).
            if (rejectedFor != null)
                props["pdmRejectedFor"] = rejectedFor;
            var meta = new DriveFile
            {
                AppProperties = props
            };

            var req = _service.Files.Update(meta, fileId);
            req.SupportsAllDrives = true;
            req.Fields = DefaultFileFields;

            var updated = await ExecuteWithRetryAsync(() => req.ExecuteAsync(ct), ct).ConfigureAwait(false);
            return MapToRemoteItem(updated, updated.Name);
        }

        public async Task<RemoteItem> UpdateDescriptionAsync(string fileId, string description, CancellationToken ct)
        {
            var req = _service.Files.Update(new DriveFile { Description = description ?? string.Empty }, fileId);
            req.SupportsAllDrives = true;
            req.Fields = DefaultFileFields;
            var updated = await ExecuteWithRetryAsync(() => req.ExecuteAsync(ct), ct).ConfigureAwait(false);
            return MapToRemoteItem(updated, updated.Name);
        }

        // Contributor rolü dosya silemediği için bırakılan kilitler pdmLockActive=false olarak kalır.
        // Bu yüzden filtre sunucu tarafında yapılır ve tüm sayfalar okunur; aksi halde locks/ klasörü
        // büyüdükçe aktif kilit ilk sayfanın dışına düşer ve iki kişi aynı dosyayı check-out edebilir.
        private const string ActiveLockClause =
            "not appProperties has { key='pdmLockActive' and value='false' }";

        public async Task<IReadOnlyList<LockRecord>> ListLocksAsync(string fileId, CancellationToken ct)
        {
            var locksFolderId = await GetSystemFolderIdAsync("locks", ct).ConfigureAwait(false);
            var q = $"'{EscapeQueryValue(locksFolderId)}' in parents and trashed = false and {ActiveLockClause} " +
                    $"and appProperties has {{ key='pdmLockTarget' and value='{EscapeQueryValue(fileId)}' }}";

            var files = await ListFilesAsync(q, LockFileFields, ct).ConfigureAwait(false);
            return ToOrderedLockRecords(files);
        }

        public async Task<IReadOnlyList<LockRecord>> ListAllLocksAsync(CancellationToken ct)
        {
            var locksFolderId = await GetSystemFolderIdAsync("locks", ct).ConfigureAwait(false);
            var q = $"'{EscapeQueryValue(locksFolderId)}' in parents and trashed = false and {ActiveLockClause}";

            var files = await ListFilesAsync(q, LockFileFields, ct).ConfigureAwait(false);
            return ToOrderedLockRecords(files);
        }

        private List<LockRecord> ToOrderedLockRecords(IEnumerable<DriveFile> files) =>
            files
                .Where(IsLockFileActive) // Sunucu filtresine ek savunma katmanı
                .Where(f => !_releasedLockIds.ContainsKey(f.Id))
                .Select(MapToLockRecord)
                .OrderBy(l => l.CreatedTimeUtc)
                .ThenBy(l => l.LockId, StringComparer.Ordinal)
                .ToList();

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
            var locksFolderId = await GetSystemFolderIdAsync("locks", ct).ConfigureAwait(false);
            var nowUtc = ServerUtcNow;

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

            // Kilit bilgisinin tamamı appProperties'te; içerik yüklemeye gerek yok. Medya yüklemesi
            // (resumable: 2 HTTP isteği) yerine tek istekli, sadece meta veri içeren dosya oluşturulur.
            // Tekrar deneme yapılmaz: sunucu dosyayı oluşturup yanıt kaybolursa ikinci kilit doğardı.
            var req = _service.Files.Create(meta);
            req.SupportsAllDrives = true;
            req.Fields = LockFileFields;

            var sentUtc = DateTime.UtcNow;
            var created = await req.ExecuteAsync(ct).ConfigureAwait(false)
                          ?? throw new IOException("Kilit dosyası oluşturulamadı.");
            if (created.CreatedTimeDateTimeOffset.HasValue)
                RecordServerTimeSample(created.CreatedTimeDateTimeOffset.Value.UtcDateTime, sentUtc, DateTime.UtcNow, precise: true);

            var record = MapToLockRecord(created);
            PdmLog.Info($"Kilit oluşturuldu: {record.LockId} hedef={fileId} sahibi={who.Email} sunucuZamanı={record.CreatedTimeUtc:O}");
            return record;
        }

        public async Task DeleteLockAsync(string lockId, CancellationToken ct)
        {
            try
            {
                var req = _service.Files.Delete(lockId);
                req.SupportsAllDrives = true;
                await ExecuteWithRetryAsync(() => req.ExecuteAsync(ct), ct).ConfigureAwait(false);
            }
            catch (GoogleApiException ex) when (ex.HttpStatusCode == HttpStatusCode.NotFound ||
                                                ex.HttpStatusCode == HttpStatusCode.Forbidden)
            {
                // Shared Drive'da silme yetkisi olmayan rol (ör. "Katkıda bulunan") yalnızca 403 değil 404 "File not found"
                // da alabiliyor. 404'ü "zaten silinmiş" sayıp yutmak kilidi Drive'da aktif bırakıyordu: check-in başarılı
                // görünüp dosya tekrar check-out görünüyordu. Kilit appProperties ile pasif işaretlenir; güncelleme de 404
                // verirse dosya gerçekten yok demektir.
                var deactivateMeta = new DriveFile
                {
                    AppProperties = new Dictionary<string, string>
                    {
                        ["pdmLockActive"] = "false"
                    }
                };
                var updateReq = _service.Files.Update(deactivateMeta, lockId);
                updateReq.SupportsAllDrives = true;
                updateReq.Fields = "id";
                try
                {
                    await ExecuteWithRetryAsync(() => updateReq.ExecuteAsync(ct), ct).ConfigureAwait(false);
                    PdmLog.Info($"Kilit silinemedi ({(int)ex.HttpStatusCode} {FirstReason(ex)}, Shared Drive rolü silmeye izin vermiyor olabilir); " +
                                $"pasif işaretlendi: {lockId}");
                }
                catch (GoogleApiException updateEx) when (updateEx.HttpStatusCode == HttpStatusCode.NotFound &&
                                                          ex.HttpStatusCode == HttpStatusCode.NotFound)
                {
                    // Kilit zaten silinmiş.
                }
            }
            _releasedLockIds[lockId] = DateTime.UtcNow;
            PruneReleasedLockIds();
        }

        // Bu istemcinin bıraktığı kilitler. Drive'ın arama dizini (files.list q=...) silinen / pasifleşen dosyayı bir süre
        // daha döndürebiliyor; bırakılan kilit hemen ardından gelen listede "hâlâ sende" görünüp kaydı ve dosyanın
        // salt-okunurluğunu geri çeviriyordu. Kilit kimlikleri tekrar kullanılmaz: listeden düşmek güvenli.
        private readonly ConcurrentDictionary<string, DateTime> _releasedLockIds =
            new ConcurrentDictionary<string, DateTime>(StringComparer.Ordinal);

        private static readonly TimeSpan ReleasedLockMemory = TimeSpan.FromMinutes(15);

        private void PruneReleasedLockIds()
        {
            var cutoff = DateTime.UtcNow - ReleasedLockMemory;
            foreach (var kv in _releasedLockIds)
            {
                if (kv.Value < cutoff)
                    _releasedLockIds.TryRemove(kv.Key, out _);
            }
        }

        // Geçmiş: her olay history/ altında ayrı, değişmez küçük bir dosyadır
        // (appProperties.pdmHistTarget = hedef dosya ID'si). Eski read-modify-write .jsonl yaklaşımında
        // iki kişi aynı anda yazınca bir kayıt kayboluyordu; artık yazma sadece "create" olduğu için yarış yok.
        // Eski {fileId}.jsonl dosyaları okunmaya devam eder (geriye dönük uyumluluk), ama artık yazılmaz.
        public async Task<IReadOnlyList<HistoryEntry>> GetHistoryAsync(string fileId, CancellationToken ct)
        {
            var historyFolderId = await GetSystemFolderIdAsync("history", ct).ConfigureAwait(false);
            var entries = new List<HistoryEntry>();

            var q = $"'{EscapeQueryValue(historyFolderId)}' in parents and trashed = false " +
                    $"and appProperties has {{ key='pdmHistTarget' and value='{EscapeQueryValue(fileId)}' }}";
            var eventFiles = await ListFilesAsync(q, "id,name,createdTime", ct).ConfigureAwait(false);

            using (var throttle = new SemaphoreSlim(HistoryDownloadParallelism, HistoryDownloadParallelism))
            {
                var tasks = eventFiles.Select(async f =>
                {
                    if (_historyEventCache.TryGetValue(f.Id, out var cached))
                        return cached;

                    await throttle.WaitAsync(ct).ConfigureAwait(false);
                    try
                    {
                        using var ms = new MemoryStream();
                        await DownloadAsync(f.Id, ms, ct).ConfigureAwait(false);
                        var e = JsonSerializer.Deserialize<HistoryEntry>(Encoding.UTF8.GetString(ms.ToArray()));
                        if (e != null)
                        {
                            // Olay zamanı = Drive'ın bu olay dosyasını oluşturduğu sunucu zamanı. Yazan bilgisayarın
                            // saati kayık olsa bile (ör. +13 sn) geçmiş doğru zamanla ve doğru sırayla görünür.
                            if (f.CreatedTimeDateTimeOffset.HasValue)
                                e.TimestampUtc = f.CreatedTimeDateTimeOffset.Value.UtcDateTime;
                            _historyEventCache[f.Id] = e;
                        }
                        return e;
                    }
                    catch (Exception ex) when (!(ex is OperationCanceledException))
                    {
                        PdmLog.Warn($"Geçmiş olay dosyası okunamadı: {f.Name} ({f.Id})", ex);
                        return null;
                    }
                    finally
                    {
                        throttle.Release();
                    }
                }).ToList();

                foreach (var e in await Task.WhenAll(tasks).ConfigureAwait(false))
                {
                    if (e != null)
                        entries.Add(e);
                }
            }

            entries.AddRange(await ReadLegacyHistoryAsync(historyFolderId, fileId, ct).ConfigureAwait(false));
            return entries.OrderByDescending(e => e.TimestampUtc).ToList();
        }

        public async Task AppendHistoryAsync(string fileId, HistoryEntry entry, CancellationToken ct)
        {
            var historyFolderId = await GetSystemFolderIdAsync("history", ct).ConfigureAwait(false);
            var stamp = entry.TimestampUtc.ToUniversalTime().ToString("yyyyMMdd'T'HHmmssfff'Z'", CultureInfo.InvariantCulture);
            var eventType = entry.EventType ?? string.Empty;
            if (eventType.Length > 60)
                eventType = eventType.Substring(0, 60);

            var meta = new DriveFile
            {
                Name = $"{fileId}_{stamp}_{Guid.NewGuid():N}.json",
                Parents = new List<string> { historyFolderId },
                AppProperties = new Dictionary<string, string>
                {
                    ["pdmHistTarget"] = fileId,
                    ["pdmHistType"] = eventType
                }
            };

            using var content = new MemoryStream(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(entry)));
            var req = _service.Files.Create(meta, content, "application/json");
            req.SupportsAllDrives = true;
            req.Fields = "id,createdTime";

            var sentUtc = DateTime.UtcNow;
            var progress = await req.UploadAsync(ct).ConfigureAwait(false);
            if (progress.Status == UploadStatus.Failed)
                throw progress.Exception ?? new IOException($"Geçmiş kaydı yazılamadı: {fileId}");

            var body = req.ResponseBody;
            if (body?.CreatedTimeDateTimeOffset != null)
            {
                RecordServerTimeSample(body.CreatedTimeDateTimeOffset.Value.UtcDateTime, sentUtc, DateTime.UtcNow, precise: true);
                entry.TimestampUtc = body.CreatedTimeDateTimeOffset.Value.UtcDateTime;
            }

            if (!string.IsNullOrEmpty(body?.Id))
                _historyEventCache[body!.Id] = entry;
        }

        private async Task<IReadOnlyList<HistoryEntry>> ReadLegacyHistoryAsync(string historyFolderId, string fileId, CancellationToken ct)
        {
            var legacy = await FindChildAsync(historyFolderId, $"{fileId}.jsonl", onlyFolder: false, ct).ConfigureAwait(false);
            if (legacy == null)
                return Array.Empty<HistoryEntry>();

            using var ms = new MemoryStream();
            await DownloadAsync(legacy.Id, ms, ct).ConfigureAwait(false);
            var entries = new List<HistoryEntry>();

            using var reader = new StringReader(Encoding.UTF8.GetString(ms.ToArray()));
            string? line;
            int lineNo = 0;
            while ((line = reader.ReadLine()) != null)
            {
                lineNo++;
                if (string.IsNullOrWhiteSpace(line))
                    continue;
                try
                {
                    var entry = JsonSerializer.Deserialize<HistoryEntry>(line);
                    if (entry != null)
                        entries.Add(entry);
                }
                catch (JsonException ex)
                {
                    PdmLog.Warn($"Eski geçmiş dosyasında bozuk satır atlandı: {fileId}.jsonl satır {lineNo}", ex);
                }
            }

            return entries;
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

            // Sürüme özel ve "latest" kopyaları birbirinden bağımsız: paralel yazılır (refs klasörü önce bir kez sağlanır ki
            // iki yükleme aynı klasörü aynı anda oluşturmaya çalışmasın).
            await EnsureFolderByPathAsync($"{_systemFolderName}/refs", ct).ConfigureAwait(false);
            using var ms1 = new MemoryStream(jsonBytes);
            using var ms2 = new MemoryStream(jsonBytes);
            await Task.WhenAll(
                CreateOrUpdateFileByPathAsync(
                    $"{_systemFolderName}/refs/{manifest.ParentFileId}_v{manifest.ParentVersion:D3}.json",
                    ms1,
                    WorkflowState.Calismada,
                    manifest.ParentRevision,
                    manifest.ParentVersion,
                    "system",
                    ct),
                CreateOrUpdateFileByPathAsync(
                    $"{_systemFolderName}/refs/{manifest.ParentFileId}_latest.json",
                    ms2,
                    WorkflowState.Calismada,
                    manifest.ParentRevision,
                    manifest.ParentVersion,
                    "system",
                    ct)).ConfigureAwait(false);
        }

        public async Task RegisterUserAsync(UserIdentity user, CancellationToken ct)
        {
            if (user == null || string.IsNullOrWhiteSpace(user.Email) ||
                string.Equals(user.Email, "yerel@kullanici", StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            var usersFolderId = await GetSystemFolderIdAsync("users", ct).ConfigureAwait(false);
            var safeFileName = new string(user.Email.Trim().ToLowerInvariant()
                .Select(c => char.IsLetterOrDigit(c) || c == '@' || c == '.' || c == '-' || c == '_' ? c : '_')
                .ToArray()) + ".user";

            var nowUtc = ServerUtcNow;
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
            var usersFolderId = await GetSystemFolderIdAsync("users", ct).ConfigureAwait(false);
            var files = await ListFilesAsync(
                $"'{EscapeQueryValue(usersFolderId)}' in parents and trashed = false",
                "id,name,modifiedTime,appProperties",
                ct).ConfigureAwait(false);
            var list = new List<RegisteredUserRecord>();

            foreach (var f in files)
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
                _ensuredFolderIds.Clear();
                return true;
            }
            catch (GoogleApiException ex) when (ex.HttpStatusCode == HttpStatusCode.NotFound)
            {
                return true;
            }
        }

        private const string SpreadsheetMimeType = "application/vnd.google-apps.spreadsheet";
        private const string XlsxMimeType = "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet";

        public async Task<bool> TryReserveAsync(string relativePath, string owner, CancellationToken ct)
        {
            var norm = VaultPathResolver.Normalize(relativePath);
            var folderPath = VaultPathResolver.Normalize(Path.GetDirectoryName(norm) ?? string.Empty);
            var name = Path.GetFileName(norm);
            var parentId = await EnsureFolderByPathAsync(folderPath, ct).ConfigureAwait(false);

            async Task<IList<DriveFile>> ListSameNameAsync()
            {
                var req = _service.Files.List();
                req.SupportsAllDrives = true;
                req.IncludeItemsFromAllDrives = true;
                req.Q = $"'{parentId}' in parents and name = '{EscapeQueryValue(name)}' and trashed = false";
                req.Fields = "files(id,createdTime)";
                req.PageSize = 20;
                var res = await ExecuteWithRetryAsync(() => req.ExecuteAsync(ct), ct).ConfigureAwait(false);
                return res.Files ?? new List<DriveFile>();
            }

            if ((await ListSameNameAsync().ConfigureAwait(false)).Count > 0)
                return false;

            var meta = new DriveFile
            {
                Name = name,
                Parents = new List<string> { parentId },
                AppProperties = new Dictionary<string, string> { ["pdmReservedBy"] = owner ?? string.Empty }
            };
            var create = _service.Files.Create(meta);
            create.SupportsAllDrives = true;
            create.Fields = "id,createdTime";
            var mine = await ExecuteWithRetryAsync(() => create.ExecuteAsync(ct), ct).ConfigureAwait(false);

            // Aynı anda başka biri de oluşturduysa ilk oluşturan kazanır (kilitlerdeki kural).
            var all = await ListSameNameAsync().ConfigureAwait(false);
            var winner = all.OrderBy(f => f.CreatedTimeDateTimeOffset ?? DateTimeOffset.MaxValue).ThenBy(f => f.Id, StringComparer.Ordinal).FirstOrDefault();
            if (winner == null || winner.Id == mine.Id)
                return true;
            try
            {
                var del = _service.Files.Update(new DriveFile { Trashed = true }, mine.Id);
                del.SupportsAllDrives = true;
                await ExecuteWithRetryAsync(() => del.ExecuteAsync(ct), ct).ConfigureAwait(false);
            }
            catch (GoogleApiException ex)
            {
                PdmLog.Debug($"Kaybedilen rezervasyon silinemedi ({norm}): {ex.Message}");
            }
            return false;
        }

        public async Task RenameItemAsync(string fileId, string newName, CancellationToken ct)
        {
            var req = _service.Files.Update(new DriveFile { Name = newName }, fileId);
            req.SupportsAllDrives = true;
            req.Fields = "id,name,mimeType";
            var renamed = await ExecuteWithRetryAsync(() => req.ExecuteAsync(ct), ct).ConfigureAwait(false);
            if (string.Equals(renamed?.MimeType, FolderMimeType, StringComparison.Ordinal))
                _ensuredFolderIds.Clear(); // yeniden adlandırılan klasör: yol → ID önbelleği bayatlar
        }

        public async Task<RemoteItem> UploadAsGoogleSheetAsync(string folderPath, string name, byte[] xlsx, CancellationToken ct)
        {
            var parentId = await EnsureFolderByPathAsync(folderPath, ct).ConfigureAwait(false);
            var meta = new DriveFile { Name = name, MimeType = SpreadsheetMimeType, Parents = new List<string> { parentId } };
            using var ms = new MemoryStream(xlsx);
            var create = _service.Files.Create(meta, ms, XlsxMimeType);
            create.SupportsAllDrives = true;
            create.Fields = DefaultFileFields + ",webViewLink";
            var progress = await create.UploadAsync(ct).ConfigureAwait(false);
            if (progress.Status == UploadStatus.Failed)
                throw progress.Exception ?? new IOException("Google Sheet yüklenemedi.");
            var item = MapToRemoteItem(create.ResponseBody, VaultPathResolver.Normalize(folderPath) + "/" + name);
            return item;
        }

        public async Task<byte[]?> DownloadSpreadsheetAsXlsxAsync(string fileId, CancellationToken ct)
        {
            var get = _service.Files.Get(fileId);
            get.SupportsAllDrives = true;
            get.Fields = "id,mimeType";
            var f = await ExecuteWithRetryAsync(() => get.ExecuteAsync(ct), ct).ConfigureAwait(false);
            using var ms = new MemoryStream();
            if (string.Equals(f.MimeType, SpreadsheetMimeType, StringComparison.OrdinalIgnoreCase))
            {
                var export = _service.Files.Export(fileId, XlsxMimeType);
                var p = await export.DownloadAsync(ms, ct).ConfigureAwait(false);
                if (p.Exception != null)
                    throw p.Exception;
            }
            else if (string.Equals(f.MimeType, XlsxMimeType, StringComparison.OrdinalIgnoreCase))
            {
                await DownloadAsync(fileId, ms, ct).ConfigureAwait(false);
            }
            else
            {
                return null;
            }
            return ms.ToArray();
        }

        public async Task MoveItemToFolderAsync(string fileId, string newParentFolderPath, CancellationToken ct)
        {
            var getReq = _service.Files.Get(fileId);
            getReq.SupportsAllDrives = true;
            getReq.Fields = "id,parents,mimeType";
            var current = await ExecuteWithRetryAsync(() => getReq.ExecuteAsync(ct), ct).ConfigureAwait(false);
            if (current == null)
                return;

            var targetFolderId = await EnsureFolderByPathAsync(newParentFolderPath, ct).ConfigureAwait(false);

            // Zaten hedefte (ör. yarıda kalan bir taşıma tekrar çalıştırıldı): "ekle X, çıkar X" Shared Drive'da
            // "exactly one parent" hatası verir, hiçbir şey yapma.
            if (current.Parents != null && current.Parents.Contains(targetFolderId))
                return;

            var prevParents = current.Parents != null ? string.Join(",", current.Parents) : string.Empty;

            var updateReq = _service.Files.Update(new DriveFile(), fileId);
            updateReq.SupportsAllDrives = true;
            updateReq.AddParents = targetFolderId;
            if (!string.IsNullOrEmpty(prevParents))
                updateReq.RemoveParents = prevParents;
            updateReq.Fields = "id,parents";

            await ExecuteWithRetryAsync(() => updateReq.ExecuteAsync(ct), ct).ConfigureAwait(false);
            // Taşınan bir klasörse yol → ID önbelleği bayatlar. Dosya taşımalarında temizlenmez: paralel klasör geçişinde
            // önbellek boşalırsa aynı hedef klasör iki kez oluşturulabilirdi.
            if (string.Equals(current.MimeType, FolderMimeType, StringComparison.Ordinal))
                _ensuredFolderIds.Clear();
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

        /// <summary>
        /// Dosyanın kasa köküne göre yolunu ebeveyn zincirinden çözer. <paramref name="memo"/> aynı
        /// çağrı içinde klasör yollarını yeniden hesaplamamak için kullanılır (null = çözülemez).
        /// </summary>
        private bool TryResolvePath(
            DriveFile file,
            IReadOnlyDictionary<string, DriveFile> byId,
            Dictionary<string, string?> memo,
            out string relativePath)
        {
            var chain = new List<DriveFile>();
            var current = file;
            string? prefix;

            while (true)
            {
                if (memo.TryGetValue(current.Id, out var known))
                {
                    prefix = known;
                    break;
                }

                chain.Add(current);
                if (chain.Count > 64)
                {
                    prefix = null; // Döngü veya aşırı derin ağaç
                    break;
                }

                var parentId = current.Parents?.FirstOrDefault();
                if (string.IsNullOrEmpty(parentId))
                {
                    prefix = null;
                    break;
                }

                if (parentId == _vaultRootFolderId)
                {
                    prefix = string.Empty;
                    break;
                }

                if (!byId.TryGetValue(parentId!, out var parent))
                {
                    prefix = null;
                    break;
                }

                current = parent;
            }

            for (int i = chain.Count - 1; i >= 0; i--)
            {
                prefix = prefix == null
                    ? null
                    : (prefix.Length == 0 ? chain[i].Name : prefix + "/" + chain[i].Name);
                memo[chain[i].Id] = prefix;
            }

            var resolved = memo[file.Id];
            relativePath = resolved ?? string.Empty;
            return resolved != null;
        }

        private async Task<List<DriveFile>> ListFilesAsync(string query, string fileFields, CancellationToken ct)
        {
            var (files, _) = await ListFilesWithPagesAsync(query, fileFields, ct).ConfigureAwait(false);
            return files;
        }

        private async Task<(List<DriveFile> Files, int Pages)> ListFilesWithPagesAsync(string query, string fileFields, CancellationToken ct)
        {
            await EnsureDriveScopeAsync(ct).ConfigureAwait(false);

            var all = new List<DriveFile>();
            string? pageToken = null;
            int pages = 0;

            do
            {
                pages++;
                var req = _service.Files.List();
                req.SupportsAllDrives = true;
                req.IncludeItemsFromAllDrives = true;
                if (!string.IsNullOrEmpty(_sharedDriveId))
                {
                    req.Corpora = "drive";
                    req.DriveId = _sharedDriveId;
                }
                req.Q = query;
                req.Fields = $"nextPageToken, files({fileFields})";
                req.PageSize = MaxPageSize;
                req.PageToken = pageToken;

                var res = await ExecuteWithRetryAsync(() => req.ExecuteAsync(ct), ct).ConfigureAwait(false);
                if (res.Files != null)
                    all.AddRange(res.Files);
                pageToken = res.NextPageToken;
            } while (!string.IsNullOrEmpty(pageToken));

            return (all, pages);
        }

        private string SystemFolderKey(string subFolder) => $"{_systemFolderName}/{subFolder}";

        private async Task<string> GetSystemFolderIdAsync(string subFolder, CancellationToken ct)
        {
            var key = SystemFolderKey(subFolder);
            if (_systemFolderIds.TryGetValue(key, out var cached))
                return cached;

            var id = await EnsureFolderByPathAsync(key, ct).ConfigureAwait(false);
            _systemFolderIds[key] = id;
            return id;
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
            var rejectedFor = props != null && props.TryGetValue("pdmRejectedFor", out var rf) ? rf ?? string.Empty : string.Empty;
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
                ApprovedAtUtc = approvedAt,
                RejectedFor = rejectedFor,
                Description = f.Description ?? string.Empty
            };
        }

        internal static LockRecord MapToLockRecord(DriveFile f)
        {
            var p = f.AppProperties;

            // Sıralama Drive sunucusunun createdTime değerine göre yapılır. pdmLockUtc istemci saatidir;
            // saati kayık bir bilgisayar yarışı kazanmasın diye sadece createdTime yoksa yedek olarak kullanılır.
            DateTime created;
            if (f.CreatedTimeDateTimeOffset.HasValue)
            {
                created = f.CreatedTimeDateTimeOffset.Value.UtcDateTime;
            }
            else if (p != null && p.TryGetValue("pdmLockUtc", out var utcStr) &&
                     DateTime.TryParse(utcStr, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var parsedUtc))
            {
                created = parsedUtc;
            }
            else
            {
                created = DateTime.MaxValue; // Zamanı bilinmeyen kilit hiçbir yarışı kazanamaz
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
                catch (GoogleApiException ex) when (attempt < 4 && IsRetryable(ex))
                {
                    attempt++;
                    int wait;
                    lock (RetryJitter)
                        wait = delayMs + RetryJitter.Next(0, 250);
                    PdmLog.Warn($"Drive API geçici hata ({(int)ex.HttpStatusCode} {FirstReason(ex)}); {wait} ms sonra tekrar deneniyor ({attempt}/4).");
                    await Task.Delay(wait, ct).ConfigureAwait(false);
                    delayMs *= 2;
                }
            }
        }

        private static readonly Random RetryJitter = new Random();

        private static bool IsRetryable(GoogleApiException ex)
        {
            var code = (int)ex.HttpStatusCode;
            if (code == 429 || code >= 500)
                return true;

            // Drive kota aşımını 403 + rateLimitExceeded/userRateLimitExceeded olarak da döndürür.
            var reason = FirstReason(ex);
            return code == 403 &&
                   (string.Equals(reason, "rateLimitExceeded", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(reason, "userRateLimitExceeded", StringComparison.OrdinalIgnoreCase));
        }

        private static string FirstReason(GoogleApiException ex) =>
            ex.Error?.Errors?.FirstOrDefault()?.Reason ?? string.Empty;
    }
}
