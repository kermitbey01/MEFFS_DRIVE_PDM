using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using PdmBridge.Core.Diagnostics;
using PdmBridge.Core.Models;
using PdmBridge.Core.Remote;

namespace PdmBridge.Core.Vault
{
    /// <summary>
    /// Teknik resimlerin hazır PDF'leri (SOLIDWORKS vektör çıktısı). Üretim paketi / brief her seferinde SOLIDWORKS'ü
    /// açmasın diye saklanır: Drive'da &lt;sistem&gt;/pdf/ (herkes kullanır) ve bu bilgisayarda yerel önbellekte.
    /// Anahtar: resmin FileId'si + resmin sürümü + gösterdiği modelin sürümü. Model ya da resim yeni sürüm alınca anahtar
    /// değişir, eski PDF kullanılmaz.
    /// </summary>
    public static class DrawingPdfCache
    {
        public const string SubFolder = "pdf";

        public static string FileName(string drawingFileId, int drawingVersion, int modelVersion) =>
            $"{drawingFileId}_v{drawingVersion:D3}_m{modelVersion:D3}.pdf";

        public static string RemotePath(VaultConfig config, string drawingFileId, int drawingVersion, int modelVersion)
        {
            var sys = VaultPathResolver.Normalize(config.SystemFolder);
            var name = FileName(drawingFileId, drawingVersion, modelVersion);
            return string.IsNullOrEmpty(sys) ? $"{SubFolder}/{name}" : $"{sys}/{SubFolder}/{name}";
        }

        /// <summary>Önce yerel önbellek, sonra Drive (ağaç önbelleğinden; ağ araması yapmaz). Yoksa null.</summary>
        public static async Task<byte[]?> TryGetAsync(IRemoteStore remote, VaultConfig config, string? localCacheDir,
            string drawingFileId, int drawingVersion, int modelVersion, CancellationToken ct)
        {
            if (string.IsNullOrEmpty(drawingFileId) || drawingVersion <= 0 || modelVersion <= 0)
                return null;
            var name = FileName(drawingFileId, drawingVersion, modelVersion);
            var local = string.IsNullOrEmpty(localCacheDir) ? null : Path.Combine(localCacheDir, name);
            try
            {
                if (local != null && File.Exists(local))
                    return File.ReadAllBytes(local);
            }
            catch (IOException ex)
            {
                PdmLog.Debug($"Yerel PDF önbelleği okunamadı ({local}): {ex.Message}");
            }

            var path = RemotePath(config, drawingFileId, drawingVersion, modelVersion);
            var tree = await remote.GetCachedTreeAsync(ct).ConfigureAwait(false);
            var item = tree.FirstOrDefault(i => !i.IsFolder && !i.IsTrashed &&
                                                string.Equals(VaultPathResolver.Normalize(i.RelativePath), path, StringComparison.OrdinalIgnoreCase));
            if (item == null)
                return null;

            using var ms = new MemoryStream();
            await remote.DownloadAsync(item.FileId, ms, ct).ConfigureAwait(false);
            var bytes = ms.ToArray();
            if (bytes.Length == 0)
                return null;
            WriteLocal(local, bytes);
            return bytes;
        }

        /// <summary>PDF'i Drive'a ve yerel önbelleğe yazar. Hata olursa yalnızca log'a yazılır (paket/check-in bozulmasın).</summary>
        public static async Task SaveAsync(IRemoteStore remote, VaultConfig config, string? localCacheDir,
            string drawingFileId, int drawingVersion, int modelVersion, byte[] pdf, CancellationToken ct)
        {
            if (string.IsNullOrEmpty(drawingFileId) || drawingVersion <= 0 || modelVersion <= 0 || pdf.Length == 0)
                return;
            var name = FileName(drawingFileId, drawingVersion, modelVersion);
            WriteLocal(string.IsNullOrEmpty(localCacheDir) ? null : Path.Combine(localCacheDir, name), pdf);
            try
            {
                using var ms = new MemoryStream(pdf);
                await remote.CreateOrUpdateFileByPathAsync(RemotePath(config, drawingFileId, drawingVersion, modelVersion), ms,
                    WorkflowState.Calismada, "00", drawingVersion, "system", ct).ConfigureAwait(false);
                PdmLog.Info($"Teknik resim PDF'i paylaşılan önbelleğe yazıldı: {name} ({pdf.Length / 1024} KB).");
            }
            catch (Exception ex) when (!(ex is OperationCanceledException))
            {
                PdmLog.Warn($"Teknik resim PDF'i Drive'a yazılamadı: {name}", ex);
            }
        }

        private static void WriteLocal(string? path, byte[] bytes)
        {
            if (path == null)
                return;
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                File.WriteAllBytes(path, bytes);
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
            {
                PdmLog.Debug($"Yerel PDF önbelleğine yazılamadı ({path}): {ex.Message}");
            }
        }
    }
}
