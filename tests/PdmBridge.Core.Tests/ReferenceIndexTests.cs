using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using PdmBridge.Core.Models;
using PdmBridge.Core.Vault;
using Xunit;

namespace PdmBridge.Core.Tests
{
    public class ReferenceIndexTests : IDisposable
    {
        private readonly string _tempDir = Path.Combine(Path.GetTempPath(), "pdm-refidx-" + Guid.NewGuid().ToString("N"));
        private string CachePath => Path.Combine(_tempDir, "refs-cache.json");

        public void Dispose()
        {
            try { Directory.Delete(_tempDir, true); } catch { }
        }

        private static AssemblyReferenceManifest Manifest(string parentId, string parentPath, params (string id, string path)[] deps) =>
            new AssemblyReferenceManifest
            {
                ParentFileId = parentId,
                ParentRelativePath = parentPath,
                ParentVersion = 1,
                Dependencies = deps.Select(d => new FileReferenceRecord { FileId = d.id, RelativePath = d.path }).ToList()
            };

        private static Task PutAsync(FakeRemoteStore remote, AssemblyReferenceManifest m)
        {
            var bytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(m));
            return remote.CreateOrUpdateFileByPathAsync(
                $".pdmbridge/refs/{m.ParentFileId}_latest.json", new MemoryStream(bytes),
                WorkflowState.Calismada, "00", m.ParentVersion, "system", CancellationToken.None);
        }

        [Fact]
        public async Task Refresh_BuildsChildrenAndWhereUsed()
        {
            var remote = new FakeRemoteStore();
            await PutAsync(remote, Manifest("A1", "S/Top.SLDASM", ("P1", "P/Plaka.SLDPRT"), ("A2", "S/Alt.SLDASM"), ("P2", "P/Pim.SLDPRT")));
            await PutAsync(remote, Manifest("A2", "S/Alt.SLDASM", ("P2", "P/Pim.SLDPRT")));
            // Sürümlü kopyalar (_v001) ve başka sistem dosyaları dizine girmemeli.
            await remote.CreateOrUpdateFileByPathAsync(".pdmbridge/refs/A1_v001.json", new MemoryStream(new byte[] { 1 }),
                WorkflowState.Calismada, "00", 1, "system", CancellationToken.None);

            var index = new ReferenceIndex(remote, ".pdmbridge", CachePath);
            await index.RefreshAsync(CancellationToken.None);

            Assert.Equal(new[] { "P1", "A2", "P2" }, index.GetChildren("A1").Select(c => c.FileId));
            Assert.Equal(new[] { "A1", "A2" }, index.GetParents("P2", "P/Pim.SLDPRT").Select(p => p.FileId).OrderBy(x => x));
            Assert.Equal(new[] { "A1" }, index.GetParents("A2", null).Select(p => p.FileId));
            Assert.Empty(index.GetParents("A1", "S/Top.SLDASM"));
        }

        [Fact]
        public async Task Refresh_DownloadsOnlyChangedLists_AndDropsDeletedOnes()
        {
            var remote = new FakeRemoteStore();
            await PutAsync(remote, Manifest("A1", "S/Top.SLDASM", ("P1", "P/Plaka.SLDPRT")));
            await PutAsync(remote, Manifest("A2", "S/Alt.SLDASM", ("P2", "P/Pim.SLDPRT")));
            var index = new ReferenceIndex(remote, ".pdmbridge", CachePath);
            await index.RefreshAsync(CancellationToken.None);

            int changed = 0;
            index.Changed += (_, __) => changed++;
            await index.RefreshAsync(CancellationToken.None);
            Assert.Equal(0, changed); // değişiklik yok → olay yok

            // A1'den Plaka çıkarıldı, Pim eklendi; A2'nin listesi silindi.
            await PutAsync(remote, Manifest("A1", "S/Top.SLDASM", ("P2", "P/Pim.SLDPRT")));
            var a2 = (await remote.GetCachedTreeAsync(CancellationToken.None))
                .Single(i => i.RelativePath.EndsWith("A2_latest.json", StringComparison.Ordinal));
            remote.RemoveItem(a2.FileId);
            await index.RefreshAsync(CancellationToken.None);

            Assert.Equal(1, changed);
            Assert.Empty(index.GetParents("P1", "P/Plaka.SLDPRT"));
            Assert.Equal(new[] { "A1" }, index.GetParents("P2", null).Select(p => p.FileId));
            Assert.Empty(index.GetChildren("A2"));
        }

        [Fact]
        public async Task Quantities_AreReportedPerParent()
        {
            var remote = new FakeRemoteStore();
            var top = Manifest("A1", "S/Top.SLDASM", ("A2", "S/Alt.SLDASM"), ("P2", "P/Pim.SLDPRT"));
            top.Dependencies[0].Quantity = 3;   // alt montaj 3 kez
            top.Dependencies[1].Quantity = 6;   // her alt montajda 2 pim
            var sub = Manifest("A2", "S/Alt.SLDASM", ("P2", "P/Pim.SLDPRT"));
            sub.Dependencies[0].Quantity = 2;
            await PutAsync(remote, top);
            await PutAsync(remote, sub);

            var index = new ReferenceIndex(remote, ".pdmbridge", CachePath);
            await index.RefreshAsync(CancellationToken.None);

            Assert.Equal(6, index.GetChildren("A1").Single(c => c.FileId == "P2").Quantity);
            var parents = index.GetParents("P2", "P/Pim.SLDPRT").ToDictionary(p => p.FileId, p => p.Quantity);
            Assert.Equal(6, parents["A1"]);
            Assert.Equal(2, parents["A2"]);
        }

        [Fact]
        public async Task FindOutdated_FlagsSubAndTopAssembly_WhenPartGetsNewVersion()
        {
            var remote = new FakeRemoteStore();
            var top = Manifest("A1", "S/Top.SLDASM", ("A2", "S/Alt.SLDASM"), ("P2", "P/Pim.SLDPRT"), ("P1", "P/Plaka.SLDPRT"));
            top.Dependencies.ForEach(d => d.Version = 3);
            var sub = Manifest("A2", "S/Alt.SLDASM", ("P2", "P/Pim.SLDPRT"));
            sub.Dependencies[0].Version = 3;
            await PutAsync(remote, top);
            await PutAsync(remote, sub);
            var index = new ReferenceIndex(remote, ".pdmbridge", CachePath);
            await index.RefreshAsync(CancellationToken.None);

            // Hiçbir şey değişmedi → işaret yok.
            var current = new Dictionary<string, int> { ["A2"] = 3, ["P2"] = 3, ["P1"] = 3 };
            Assert.Empty(index.FindOutdated(id => current.TryGetValue(id, out var v) ? v : (int?)null));

            // Pim v4 oldu → hem alt montaj hem ana montaj güncellenmeli; plaka listede değişmedi olarak kalır.
            current["P2"] = 4;
            var outdated = index.FindOutdated(id => current.TryGetValue(id, out var v) ? v : (int?)null);
            Assert.Equal(new[] { "A1", "A2" }, outdated.Keys.OrderBy(k => k));
            var pim = Assert.Single(outdated["A1"]);
            Assert.Equal(("P2", 3, 4), (pim.FileId, pim.RecordedVersion, pim.CurrentVersion));
        }

        [Fact]
        public async Task ListThatContainsItself_IsIgnored()
        {
            // Eski çoklu check-in hatası: montajın listesi parçaya da yazılmış (plaka → [plaka, pim]).
            var remote = new FakeRemoteStore();
            await PutAsync(remote, Manifest("A1", "S/Top.SLDASM", ("P1", "P/Plaka.SLDPRT"), ("P2", "P/Pim.SLDPRT")));
            await PutAsync(remote, Manifest("P1", "P/Plaka.SLDPRT", ("P1", "P/Plaka.SLDPRT"), ("P2", "P/Pim.SLDPRT")));
            var index = new ReferenceIndex(remote, ".pdmbridge", CachePath);
            await index.RefreshAsync(CancellationToken.None);

            Assert.Empty(index.GetChildren("P1"));
            Assert.Equal(new[] { "A1" }, index.GetParents("P2", null).Select(p => p.FileId));
        }

        [Fact]
        public async Task Cache_SurvivesRestart_AndUpsertIsImmediate()
        {
            var remote = new FakeRemoteStore();
            await PutAsync(remote, Manifest("A1", "S/Top.SLDASM", ("P1", "P/Plaka.SLDPRT")));
            var first = new ReferenceIndex(remote, ".pdmbridge", CachePath);
            await first.RefreshAsync(CancellationToken.None);

            // Yeni örnek (Agent yeniden açıldı), henüz Drive'a bakmadan önbellekten okur.
            var second = new ReferenceIndex(remote, ".pdmbridge", CachePath);
            Assert.Single(second.GetChildren("A1"));

            // Check-in sonrası Upsert: kimliği olmayan (yola göre) alt dosya da bulunur.
            second.Upsert(Manifest("A3", "S/Yeni.SLDASM", ("", "P/Yeni.SLDPRT")));
            Assert.Equal(new[] { "A3" }, second.GetParents(null, "p/yeni.sldprt").Select(p => p.FileId));
        }
    }
}
