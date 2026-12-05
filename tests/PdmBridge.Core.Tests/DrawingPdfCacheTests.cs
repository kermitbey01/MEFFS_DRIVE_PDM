using System.IO;
using System.Threading;
using System.Threading.Tasks;
using PdmBridge.Core.Vault;
using Xunit;

namespace PdmBridge.Core.Tests
{
    public class DrawingPdfCacheTests
    {
        [Fact]
        public async Task SavedPdf_IsFoundByAnotherComputer_OnlyForSameDrawingAndModelVersions()
        {
            var remote = new FakeRemoteStore();
            var cfg = VaultConfig.CreateDefault("MEF27");
            var pdf = new byte[] { 1, 2, 3 };
            var dir1 = Path.Combine(Path.GetTempPath(), "pdfcache-" + System.Guid.NewGuid().ToString("N"));
            var dir2 = Path.Combine(Path.GetTempPath(), "pdfcache-" + System.Guid.NewGuid().ToString("N"));

            await DrawingPdfCache.SaveAsync(remote, cfg, dir1, "drw1", 3, 7, pdf, CancellationToken.None);

            // Başka bilgisayar (boş yerel önbellek): Drive'dan bulur ve kendi önbelleğine yazar.
            Assert.Equal(pdf, await DrawingPdfCache.TryGetAsync(remote, cfg, dir2, "drw1", 3, 7, CancellationToken.None));
            Assert.True(File.Exists(Path.Combine(dir2, DrawingPdfCache.FileName("drw1", 3, 7))));
            Assert.Equal(".pdmbridge/pdf/drw1_v003_m007.pdf", DrawingPdfCache.RemotePath(cfg, "drw1", 3, 7));

            // Model ya da resim yeni sürüm aldıysa eski PDF kullanılmaz.
            Assert.Null(await DrawingPdfCache.TryGetAsync(remote, cfg, dir2, "drw1", 3, 8, CancellationToken.None));
            Assert.Null(await DrawingPdfCache.TryGetAsync(remote, cfg, dir2, "drw1", 4, 7, CancellationToken.None));
            Assert.Null(await DrawingPdfCache.TryGetAsync(remote, cfg, dir2, "drw1", 0, 7, CancellationToken.None));
        }
    }
}
