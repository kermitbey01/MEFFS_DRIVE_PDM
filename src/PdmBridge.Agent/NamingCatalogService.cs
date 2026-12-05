using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using PdmBridge.Core.Diagnostics;
using PdmBridge.Core.Naming;
using PdmBridge.Core.Remote;
using PdmBridge.Core.Vault;

namespace PdmBridge.Agent
{
    /// <summary>
    /// Parça isimlendirme listeleri. Kaynak: kasanın sistem klasöründeki "PDM_Isimlendirme" Google Sheet'i (ekip tarayıcıda
    /// düzenler). Sheet değiştiyse (Drive'daki değişiklik zamanı) yeniden indirilir; son okunan liste bu bilgisayarda saklanır,
    /// çevrimdışıyken de kullanılır. Hiç okunamadıysa yerleşik liste.
    /// </summary>
    public sealed class NamingCatalogService
    {
        private static readonly TimeSpan MinCheckInterval = TimeSpan.FromSeconds(60);
        private readonly string _cachePath = Path.Combine(ClientSettings.DefaultAppDataFolder, "cache", "isimlendirme.json");
        private readonly SemaphoreSlim _gate = new SemaphoreSlim(1, 1);
        private DateTime _lastCheckUtc = DateTime.MinValue;
        private CacheFile _cache;

        private sealed class CacheFile
        {
            public NamingCatalog Catalog { get; set; } = NamingCatalog.CreateDefault();
            public string SheetFileId { get; set; } = string.Empty;
            public DateTime SheetModifiedUtc { get; set; }
        }

        public NamingCatalogService()
        {
            _cache = Load() ?? new CacheFile();
        }

        public NamingCatalog Current => _cache.Catalog;

        public string? SheetUrl => string.IsNullOrEmpty(_cache.SheetFileId)
            ? null
            : $"https://docs.google.com/spreadsheets/d/{_cache.SheetFileId}/edit";

        /// <summary>Sheet değiştiyse yeniden okur (en çok dakikada bir bakar; force ile hemen).</summary>
        public async Task RefreshAsync(IRemoteStore remote, VaultConfig config, bool force, CancellationToken ct)
        {
            if (!force && DateTime.UtcNow - _lastCheckUtc < MinCheckInterval)
                return;
            await _gate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                if (!force && DateTime.UtcNow - _lastCheckUtc < MinCheckInterval)
                    return;
                _lastCheckUtc = DateTime.UtcNow;
                var path = NamingFolders.SheetPath(config);
                var tree = await remote.GetCachedTreeAsync(ct).ConfigureAwait(false);
                var item = tree.Where(i => !i.IsFolder && !i.IsTrashed &&
                                           string.Equals(VaultPathResolver.Normalize(i.RelativePath), path, StringComparison.OrdinalIgnoreCase))
                    .OrderByDescending(i => i.ModifiedTimeUtc)
                    .FirstOrDefault();
                if (item == null)
                    return;
                if (!force && item.FileId == _cache.SheetFileId && item.ModifiedTimeUtc == _cache.SheetModifiedUtc)
                    return;

                var bytes = await remote.DownloadSpreadsheetAsXlsxAsync(item.FileId, ct).ConfigureAwait(false);
                if (bytes == null)
                    return;
                var catalog = NamingCatalogXlsx.Parse(new MemoryStream(bytes));
                if (!catalog.IsUsable)
                {
                    PdmLog.Warn($"İsimlendirme listesi okunamadı ya da boş (takım/tür yok); önceki liste kullanılıyor ({path}).");
                    return;
                }
                catalog.Source = $"Google Sheet ({item.ModifiedTimeUtc.ToLocalTime():dd.MM.yyyy HH:mm})";
                _cache = new CacheFile { Catalog = catalog, SheetFileId = item.FileId, SheetModifiedUtc = item.ModifiedTimeUtc };
                Save();
                PdmLog.Info($"İsimlendirme listesi güncellendi: {catalog.Teams.Count} takım, {catalog.Subsystems.Count} alt sistem, " +
                            $"{catalog.Types.Count} tür, {catalog.Directions.Count} yön.");
            }
            catch (Exception ex) when (!(ex is OperationCanceledException))
            {
                PdmLog.Warn("İsimlendirme listesi Drive'dan okunamadı; önceki liste kullanılıyor.", ex);
            }
            finally
            {
                _gate.Release();
            }
        }

        /// <summary>Yönetici: xlsx şablonunu kasaya Google Sheet olarak yükler (yoksa Yönler sayfası eklenir) ve hemen okur.</summary>
        public async Task<string> UploadTemplateAsync(IRemoteStore remote, VaultConfig config, byte[] xlsx, CancellationToken ct)
        {
            var prepared = NamingCatalogXlsx.EnsureDirectionsSheet(xlsx);
            var check = NamingCatalogXlsx.Parse(new MemoryStream(prepared));
            if (!check.IsUsable)
                throw new InvalidDataException("Dosyada \"Takımlar\" ve \"Türler\" sayfaları bulunamadı (başlıklar: Kod, Ad (EN), Ad (TR)...).");
            var sys = VaultPathResolver.Normalize(config.SystemFolder);
            var item = await remote.UploadAsGoogleSheetAsync(sys, NamingFolders.SheetName, prepared, ct).ConfigureAwait(false);
            PdmLog.Info($"İsimlendirme şablonu Google Sheet olarak yüklendi: {item.FileId}");
            // Ağaç önbelleği yeni dosyayı değişiklik akışıyla alır; beklemeden doğrudan oku.
            var bytes = await remote.DownloadSpreadsheetAsXlsxAsync(item.FileId, ct).ConfigureAwait(false) ?? prepared;
            var catalog = NamingCatalogXlsx.Parse(new MemoryStream(bytes));
            catalog.Source = "Google Sheet (yeni yüklendi)";
            _cache = new CacheFile { Catalog = catalog, SheetFileId = item.FileId, SheetModifiedUtc = item.ModifiedTimeUtc };
            Save();
            _lastCheckUtc = DateTime.UtcNow;
            return SheetUrl!;
        }

        private CacheFile? Load()
        {
            try
            {
                if (!File.Exists(_cachePath))
                    return null;
                var c = JsonSerializer.Deserialize<CacheFile>(File.ReadAllText(_cachePath, Encoding.UTF8));
                return c != null && c.Catalog != null && c.Catalog.IsUsable ? c : null;
            }
            catch (Exception ex)
            {
                PdmLog.Warn("Kayıtlı isimlendirme listesi okunamadı; yerleşik liste kullanılıyor.", ex);
                return null;
            }
        }

        private void Save()
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(_cachePath)!);
                File.WriteAllText(_cachePath, JsonSerializer.Serialize(_cache), new UTF8Encoding(false));
            }
            catch (Exception ex)
            {
                PdmLog.Warn("İsimlendirme listesi kaydedilemedi.", ex);
            }
        }
    }
}
