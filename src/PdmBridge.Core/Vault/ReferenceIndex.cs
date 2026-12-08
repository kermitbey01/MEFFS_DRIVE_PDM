using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using PdmBridge.Core.Diagnostics;
using PdmBridge.Core.Models;
using PdmBridge.Core.Remote;

namespace PdmBridge.Core.Vault
{
    /// <summary>
    /// "Bu montajda kullanılanlar" ve "Kullanıldığı montajlar" için yerel dizin.
    /// Kaynak: her montaj check-in'inde Drive'a yazılan &lt;sistem&gt;/refs/&lt;fileId&gt;_latest.json listeleri.
    /// Drive ağaç önbelleğindeki MD5 ile karşılaştırılır; yalnızca değişen listeler indirilir. Sonuç diske yazılır,
    /// böylece Agent açılır açılmaz (ve çevrimdışıyken) son bilinen liste gösterilebilir.
    /// Not: Listeler SOLIDWORKS'ün tüm seviyeli bağımlılıklarıdır; alt montajın parçaları üst montajda da görünür.
    /// </summary>
    public sealed class ReferenceIndex
    {
        private const string LatestSuffix = "_latest.json";
        private const int MaxParallelDownloads = 4;

        private readonly IRemoteStore _remote;
        private readonly string? _cachePath;
        private readonly SemaphoreSlim _refreshGate = new SemaphoreSlim(1, 1);
        private readonly object _gate = new object();
        private string _systemFolder;

        // montaj FileId -> önbellek kaydı
        private Dictionary<string, CacheEntry> _byParent = new Dictionary<string, CacheEntry>(StringComparer.Ordinal);
        // alt dosya anahtarı (FileId ya da "path:<göreli yol>") -> onu kullanan montaj FileId'leri
        private Dictionary<string, HashSet<string>> _parentsByChild = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);

        /// <summary>Dizin içeriği değiştiğinde (arka plandan) tetiklenir.</summary>
        public event EventHandler? Changed;

        public ReferenceIndex(IRemoteStore remote, string systemFolder, string? cachePath)
        {
            _remote = remote ?? throw new ArgumentNullException(nameof(remote));
            _systemFolder = VaultPathResolver.Normalize(systemFolder ?? string.Empty);
            _cachePath = cachePath;
            LoadCache();
        }

        public void UpdateSystemFolder(string systemFolder) =>
            _systemFolder = VaultPathResolver.Normalize(systemFolder ?? string.Empty);

        /// <summary>Montajın son check-in'deki referansları (tüm seviyeler). Liste yoksa boş.</summary>
        public IReadOnlyList<FileReferenceRecord> GetChildren(string parentFileId)
        {
            if (string.IsNullOrEmpty(parentFileId))
                return Array.Empty<FileReferenceRecord>();
            lock (_gate)
            {
                return _byParent.TryGetValue(parentFileId, out var e) && !IsCorrupt(e.Manifest)
                    ? e.Manifest.Dependencies.ToList()
                    : (IReadOnlyList<FileReferenceRecord>)Array.Empty<FileReferenceRecord>();
            }
        }

        /// <summary>
        /// Bu dosyayı kullanan montajlar (FileId ve son bilinen yol). Quantity: dosyanın o montajdaki adedi (0: bilinmiyor).
        /// </summary>
        public IReadOnlyList<FileReferenceRecord> GetParents(string? childFileId, string? childRelativePath)
        {
            var ids = new HashSet<string>(StringComparer.Ordinal);
            var keys = new HashSet<string>(ChildKeys(childFileId, childRelativePath), StringComparer.OrdinalIgnoreCase);
            lock (_gate)
            {
                foreach (var key in keys)
                {
                    if (_parentsByChild.TryGetValue(key, out var set))
                        ids.UnionWith(set);
                }

                return ids
                    .Where(id => _byParent.ContainsKey(id))
                    .Select(id => _byParent[id].Manifest)
                    .Select(m => new FileReferenceRecord
                    {
                        FileId = m.ParentFileId,
                        RelativePath = m.ParentRelativePath,
                        Version = m.ParentVersion,
                        Revision = m.ParentRevision,
                        Quantity = m.Dependencies
                            .Where(d => ChildKeys(d.FileId, d.RelativePath).Any(keys.Contains))
                            .Select(d => d.Quantity)
                            .DefaultIfEmpty(0)
                            .Max()
                    })
                    .ToList();
            }
        }

        /// <summary>Geçerli tüm listeler (kendini içeren bozuk listeler hariç).</summary>
        public IReadOnlyList<AssemblyReferenceManifest> GetAllManifests()
        {
            lock (_gate)
                return _byParent.Values.Select(e => e.Manifest).Where(m => !IsCorrupt(m)).ToList();
        }

        /// <summary>Montajın son listesi (yoksa ya da bozuksa null).</summary>
        public AssemblyReferenceManifest? GetManifest(string parentFileId)
        {
            if (string.IsNullOrEmpty(parentFileId))
                return null;
            lock (_gate)
                return _byParent.TryGetValue(parentFileId, out var e) && !IsCorrupt(e.Manifest) ? e.Manifest : null;
        }

        /// <summary>
        /// Güncellenmesi gereken montaj/resimler: listesindeki bir alt dosyanın bugünkü sürümü, montajın son check-in'inde
        /// kaydedilen sürümden yeniyse. Listeler tüm seviyeleri içerdiğinden bir parça değişince hem alt montaj hem ana
        /// montaj işaretlenir. currentVersionOf: FileId → bugünkü sürüm (bilinmiyorsa null).
        /// Dönen: montaj FileId → değişen alt dosyalar (kayıtlı sürüm ve bugünkü sürümle).
        /// </summary>
        public Dictionary<string, List<OutdatedReference>> FindOutdated(Func<string, int?> currentVersionOf)
        {
            var result = new Dictionary<string, List<OutdatedReference>>(StringComparer.Ordinal);
            foreach (var m in GetAllManifests())
            {
                foreach (var dep in m.Dependencies)
                {
                    if (string.IsNullOrEmpty(dep.FileId) || dep.Version <= 0)
                        continue;
                    var current = currentVersionOf(dep.FileId);
                    if (current == null || current.Value <= dep.Version)
                        continue;
                    if (!result.TryGetValue(m.ParentFileId, out var list))
                        result[m.ParentFileId] = list = new List<OutdatedReference>();
                    list.Add(new OutdatedReference
                    {
                        FileId = dep.FileId,
                        RelativePath = dep.RelativePath,
                        RecordedVersion = dep.Version,
                        CurrentVersion = current.Value
                    });
                }
            }
            return result;
        }

        /// <summary>Check-in'den hemen sonra: Drive ağacının güncellenmesini beklemeden dizine ekler.</summary>
        public void Upsert(AssemblyReferenceManifest manifest)
        {
            if (manifest == null || string.IsNullOrEmpty(manifest.ParentFileId))
                return;
            lock (_gate)
            {
                // MD5 bilinmiyor: bir sonraki yenilemede Drive'daki kopya bir kez indirilip doğrulanır.
                _byParent[manifest.ParentFileId] = new CacheEntry { Md5 = string.Empty, Manifest = manifest };
                RebuildReverse();
            }
            SaveCache();
            Changed?.Invoke(this, EventArgs.Empty);
        }

        /// <summary>
        /// Drive ağaç önbelleğindeki refs/*_latest.json listesine göre dizini günceller. Değişen yoksa ağ çağrısı yapmaz.
        /// Aynı anda yalnızca bir yenileme çalışır; ikinci çağrı ilkini bekler ve sonra hızlıca biter.
        /// </summary>
        public async Task RefreshAsync(CancellationToken ct)
        {
            await _refreshGate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                var prefix = string.IsNullOrEmpty(_systemFolder) ? "refs/" : _systemFolder + "/refs/";
                var tree = await _remote.GetCachedTreeAsync(ct).ConfigureAwait(false);
                var remoteRefs = new Dictionary<string, RemoteItem>(StringComparer.Ordinal);
                foreach (var item in tree)
                {
                    if (item.IsFolder || item.IsTrashed)
                        continue;
                    var rel = VaultPathResolver.Normalize(item.RelativePath);
                    if (!rel.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) ||
                        !rel.EndsWith(LatestSuffix, StringComparison.OrdinalIgnoreCase))
                        continue;
                    var name = rel.Substring(prefix.Length);
                    if (name.Contains("/"))
                        continue;
                    var parentId = name.Substring(0, name.Length - LatestSuffix.Length);
                    if (parentId.Length > 0)
                        remoteRefs[parentId] = item;
                }

                List<KeyValuePair<string, RemoteItem>> toDownload;
                bool removedAny;
                lock (_gate)
                {
                    toDownload = remoteRefs
                        .Where(kv => !_byParent.TryGetValue(kv.Key, out var e) ||
                                     string.IsNullOrEmpty(e.Md5) ||
                                     !string.Equals(e.Md5, kv.Value.Md5Checksum, StringComparison.OrdinalIgnoreCase))
                        .ToList();

                    // Check-in'den hemen sonra eklenen (MD5'i henüz bilinmeyen) liste Drive ağaç önbelleğine bir senkron
                    // gecikmeyle düşer; o arada "Drive'da yok" sayılıp silinmesin.
                    var stale = _byParent
                        .Where(kv => !remoteRefs.ContainsKey(kv.Key) && !string.IsNullOrEmpty(kv.Value.Md5))
                        .Select(kv => kv.Key)
                        .ToList();
                    foreach (var k in stale)
                        _byParent.Remove(k);
                    removedAny = stale.Count > 0;
                }

                var downloaded = new List<CacheEntry>();
                using (var throttle = new SemaphoreSlim(MaxParallelDownloads))
                {
                    var tasks = toDownload.Select(async kv =>
                    {
                        await throttle.WaitAsync(ct).ConfigureAwait(false);
                        try
                        {
                            using var ms = new MemoryStream();
                            await _remote.DownloadAsync(kv.Value.FileId, ms, ct).ConfigureAwait(false);
                            var manifest = JsonSerializer.Deserialize<AssemblyReferenceManifest>(Encoding.UTF8.GetString(ms.ToArray()));
                            if (manifest == null)
                                return;
                            if (string.IsNullOrEmpty(manifest.ParentFileId))
                                manifest.ParentFileId = kv.Key;
                            lock (downloaded)
                                downloaded.Add(new CacheEntry { Md5 = kv.Value.Md5Checksum ?? string.Empty, Manifest = manifest });
                        }
                        catch (Exception ex) when (!(ex is OperationCanceledException))
                        {
                            PdmLog.Warn($"Referans listesi okunamadı: {kv.Value.RelativePath}", ex);
                        }
                        finally
                        {
                            throttle.Release();
                        }
                    }).ToList();
                    await Task.WhenAll(tasks).ConfigureAwait(false);
                }

                if (downloaded.Count == 0 && !removedAny)
                    return;

                lock (_gate)
                {
                    foreach (var e in downloaded)
                        _byParent[e.Manifest.ParentFileId] = e;
                    RebuildReverse();
                }
                SaveCache();
                PdmLog.Info($"Referans dizini güncellendi: {downloaded.Count} liste indirildi, toplam {_byParent.Count} montaj.");
                Changed?.Invoke(this, EventArgs.Empty);
            }
            finally
            {
                _refreshGate.Release();
            }
        }

        /// <summary>
        /// Kendisini de referans olarak listeleyen bir liste geçersizdir: eski sürümlerde görev panelinden çoklu check-in,
        /// montajın listesini seçili her parçaya yazıyordu. SOLIDWORKS bir dosyayı kendi bağımlılığı olarak vermez.
        /// </summary>
        internal static bool IsCorrupt(AssemblyReferenceManifest m) =>
            m.Dependencies.Any(d =>
                (!string.IsNullOrEmpty(d.FileId) && string.Equals(d.FileId, m.ParentFileId, StringComparison.Ordinal)) ||
                string.Equals(VaultPathResolver.Normalize(d.RelativePath ?? string.Empty),
                              VaultPathResolver.Normalize(m.ParentRelativePath ?? string.Empty),
                              StringComparison.OrdinalIgnoreCase));

        private void RebuildReverse()
        {
            var reverse = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
            foreach (var kv in _byParent)
            {
                if (IsCorrupt(kv.Value.Manifest))
                    continue;
                foreach (var dep in kv.Value.Manifest.Dependencies)
                {
                    foreach (var key in ChildKeys(dep.FileId, dep.RelativePath))
                    {
                        if (!reverse.TryGetValue(key, out var set))
                            reverse[key] = set = new HashSet<string>(StringComparer.Ordinal);
                        set.Add(kv.Key);
                    }
                }
            }
            _parentsByChild = reverse;
        }

        private static IEnumerable<string> ChildKeys(string? fileId, string? relativePath)
        {
            if (!string.IsNullOrEmpty(fileId))
                yield return "id:" + fileId;
            var norm = VaultPathResolver.Normalize(relativePath ?? string.Empty);
            if (!string.IsNullOrEmpty(norm))
                yield return "path:" + norm;
        }

        private void LoadCache()
        {
            if (string.IsNullOrEmpty(_cachePath) || !File.Exists(_cachePath))
                return;
            try
            {
                var entries = JsonSerializer.Deserialize<List<CacheEntry>>(File.ReadAllText(_cachePath, Encoding.UTF8));
                if (entries == null)
                    return;
                lock (_gate)
                {
                    _byParent = entries
                        .Where(e => e?.Manifest != null && !string.IsNullOrEmpty(e.Manifest.ParentFileId))
                        .GroupBy(e => e.Manifest.ParentFileId, StringComparer.Ordinal)
                        .ToDictionary(g => g.Key, g => g.Last(), StringComparer.Ordinal);
                    RebuildReverse();
                }
            }
            catch (Exception ex)
            {
                // Bozuk önbellek sorun değil: bir sonraki yenilemede Drive'dan baştan kurulur.
                PdmLog.Warn($"Referans önbelleği okunamadı, yeniden oluşturulacak: {_cachePath}", ex);
            }
        }

        private void SaveCache()
        {
            if (string.IsNullOrEmpty(_cachePath))
                return;
            try
            {
                List<CacheEntry> snapshot;
                lock (_gate)
                    snapshot = _byParent.Values.ToList();
                var dir = Path.GetDirectoryName(_cachePath);
                if (!string.IsNullOrEmpty(dir))
                    Directory.CreateDirectory(dir);
                var tmp = _cachePath + ".tmp";
                File.WriteAllText(tmp, JsonSerializer.Serialize(snapshot), new UTF8Encoding(false));
                if (File.Exists(_cachePath))
                    File.Replace(tmp, _cachePath, null);
                else
                    File.Move(tmp, _cachePath);
            }
            catch (Exception ex)
            {
                PdmLog.Warn($"Referans önbelleği yazılamadı: {_cachePath}", ex);
            }
        }

        public sealed class OutdatedReference
        {
            public string FileId { get; set; } = string.Empty;
            /// <summary>Montajın listesindeki yol (dosya sonradan taşınmış olabilir).</summary>
            public string RelativePath { get; set; } = string.Empty;
            public int RecordedVersion { get; set; }
            public int CurrentVersion { get; set; }
        }

        public sealed class CacheEntry
        {
            public string Md5 { get; set; } = string.Empty;
            public AssemblyReferenceManifest Manifest { get; set; } = new AssemblyReferenceManifest();
        }
    }
}
