using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using PdmBridge.Core.Models;
using PdmBridge.Core.State;
using PdmBridge.Core.Vault;
using Xunit;

namespace PdmBridge.Core.Tests
{
    public class PartPhysicalPropertiesTests
    {
        [Fact]
        public void FormatsMassAndSize_InTurkish()
        {
            Assert.Equal("1,245 kg", PartPhysicalProperties.FormatMass(1.2449));
            Assert.Equal("245,3 g", PartPhysicalProperties.FormatMass(0.24531));
            var p = new PartPhysicalProperties { SizeXmm = 120.04, SizeYmm = 40, SizeZmm = 9.96 };
            Assert.Equal("120 × 40 × 10 mm", p.SizeText);
            Assert.False(p.HasMaterial);
        }

        [Fact]
        public async Task CheckIn_StoresPhysicalPropertiesInThatVersionsHistory()
        {
            var dir = Path.Combine(Path.GetTempPath(), "PdmBridgePhys_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            var store = new FakeRemoteStore();
            var cfg = VaultConfig.CreateDefault("FS2026");
            var me = new UserIdentity { Email = "d@x.com", DisplayName = "D" };
            using (var db = new LocalStateDb(Path.Combine(dir, "state.db")))
            {
                const string rel = "FS2026/Chassis/Parts/pim.sldprt";
                var full = Path.Combine(dir, rel.Replace('/', Path.DirectorySeparatorChar));
                Directory.CreateDirectory(Path.GetDirectoryName(full)!);
                File.WriteAllText(full, "A");
                var ci = new CheckInService(store, db, new VersionArchive(store, new VaultPathResolver(cfg)), dir, me, cfg);
                var res = await ci.CheckInAsync(rel, "v1", null, CancellationToken.None, null, new CheckInHistoryExtras
                {
                    Physical = new PartPhysicalProperties { Material = "AISI 1020", MassKg = 0.25, SizeXmm = 10, SizeYmm = 20, SizeZmm = 30 }
                });
                Assert.True(res.IsSuccess, res.Message);

                var entry = (await store.GetHistoryAsync(res.UpdatedFile!.FileId, CancellationToken.None)).Single(h => h.EventType == "CheckIn");
                Assert.Equal("AISI 1020", entry.Physical!.Material);
                Assert.Equal(0.25, entry.Physical.MassKg);

                // Değişmeyen check-in: sürüm aynı kalır ama yeni okunan değerler o sürüme işlenir.
                var vf = db.GetByRelativePath(rel)!;
                Assert.True((await new LockService(store, db, dir, me, TimeSpan.Zero).TryAcquireAsync(vf, CancellationToken.None)).IsSuccess);
                var same = await ci.CheckInAsync(rel, "aynı", null, CancellationToken.None, null, new CheckInHistoryExtras
                {
                    Physical = new PartPhysicalProperties { Material = "6061 Alaşımı", MassKg = 0.09 }
                });
                Assert.Equal(CheckInOutcome.NoChanges, same.Outcome);
                var latest = (await store.GetHistoryAsync(vf.FileId, CancellationToken.None))
                    .Where(h => h.Version == 1 && h.Physical != null).OrderBy(h => h.TimestampUtc).Last();
                Assert.Equal("6061 Alaşımı", latest.Physical!.Material);
            }
            try
            {
                foreach (var f in Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories))
                    File.SetAttributes(f, FileAttributes.Normal);
                Directory.Delete(dir, true);
            }
            catch (IOException) { }
        }
    }
}
