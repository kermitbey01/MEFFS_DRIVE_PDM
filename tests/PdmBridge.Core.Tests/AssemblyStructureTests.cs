using System.Collections.Generic;
using System.Linq;
using PdmBridge.Core.Models;
using PdmBridge.Core.Vault;
using Xunit;

namespace PdmBridge.Core.Tests
{
    public class AssemblyStructureTests
    {
        private static FileReferenceRecord Dep(string id, string path, int qty) =>
            new FileReferenceRecord { FileId = id, RelativePath = path, Quantity = qty, Version = 1 };

        private static AssemblyReferenceManifest M(string id, string path, params FileReferenceRecord[] deps) =>
            new AssemblyReferenceManifest { ParentFileId = id, ParentRelativePath = path, Dependencies = deps.ToList() };

        // ARAÇ: 2 x SÜSPANSİYON (her birinde 4 cıvata + 1 kol) + doğrudan 3 cıvata + 1 şasi.
        // ARAÇ listesi tüm seviyeleri tutar: cıvata 2*4+3 = 11, kol 2, şasi 1, süspansiyon 2.
        private static Dictionary<string, AssemblyReferenceManifest> Vehicle() => new Dictionary<string, AssemblyReferenceManifest>
        {
            ["car"] = M("car", "S/car.SLDASM",
                Dep("sus", "S/sus.SLDASM", 2), Dep("bolt", "S/bolt.SLDPRT", 11), Dep("arm", "S/arm.SLDPRT", 2),
                Dep("frame", "S/frame.SLDPRT", 1), Dep("drw", "S/car.SLDDRW", 1)),
            ["sus"] = M("sus", "S/sus.SLDASM", Dep("bolt", "S/bolt.SLDPRT", 4), Dep("arm", "S/arm.SLDPRT", 1)),
        };

        [Fact]
        public void Build_SplitsFlatListIntoLevels_WithDirectQuantities()
        {
            var m = Vehicle();
            var root = AssemblyStructure.Build("car", "S/car.SLDASM", id => m.TryGetValue(id, out var x) ? x : null);

            // Önce alt montaj, sonra parçalar; teknik resim yok.
            Assert.Equal(new[] { "sus.SLDASM", "bolt.SLDPRT", "frame.SLDPRT" },
                root.Children.Select(c => System.IO.Path.GetFileName(c.RelativePath)));
            var sus = root.Children[0];
            Assert.Equal(2, sus.QuantityInParent);
            Assert.Equal(3, root.Children[1].QuantityInParent);   // doğrudan cıvata
            Assert.Equal(11, root.Children[1].TotalInRoot);       // toplam cıvata
            Assert.Equal(new[] { 1, 4 }, sus.Children.Select(c => c.QuantityInParent)); // arm, bolt
            Assert.Equal(new[] { 2, 11 }, sus.Children.Select(c => c.TotalInRoot));
        }

        [Fact]
        public void Build_UnknownQuantities_FallBackToMembership()
        {
            var m = Vehicle();
            foreach (var d in m.Values.SelectMany(x => x.Dependencies))
                d.Quantity = 0;
            var root = AssemblyStructure.Build("car", "S/car.SLDASM", id => m.TryGetValue(id, out var x) ? x : null);

            // Cıvata süspansiyonun içinde göründüğü için doğrudan sayılmaz (adet bilinmeden ayırt edilemez).
            Assert.Equal(new[] { "sus.SLDASM", "frame.SLDPRT" }, root.Children.Select(c => System.IO.Path.GetFileName(c.RelativePath)));
            Assert.All(root.Children, c => Assert.Equal(0, c.QuantityInParent));
        }

        [Fact]
        public void Build_NestedSubassembly_IsNotListedTwice()
        {
            var m = new Dictionary<string, AssemblyReferenceManifest>
            {
                ["top"] = M("top", "top.SLDASM", Dep("mid", "mid.SLDASM", 1), Dep("low", "low.SLDASM", 2), Dep("p", "p.SLDPRT", 6)),
                ["mid"] = M("mid", "mid.SLDASM", Dep("low", "low.SLDASM", 2), Dep("p", "p.SLDPRT", 6)),
                ["low"] = M("low", "low.SLDASM", Dep("p", "p.SLDPRT", 3)),
            };
            var root = AssemblyStructure.Build("top", "top.SLDASM", id => m.TryGetValue(id, out var x) ? x : null);

            Assert.Single(root.Children);
            var mid = root.Children[0];
            Assert.Single(mid.Children);
            Assert.Equal(2, mid.Children[0].QuantityInParent);
            Assert.Equal(3, mid.Children[0].Children[0].QuantityInParent);
            Assert.Equal(6, mid.Children[0].Children[0].TotalInRoot);
        }

        [Fact]
        public void Build_SubassemblyWithoutList_IsMarked()
        {
            var m = new Dictionary<string, AssemblyReferenceManifest>
            {
                ["top"] = M("top", "top.SLDASM", Dep("sub", "sub.SLDASM", 1), Dep("p", "p.SLDPRT", 2)),
            };
            var root = AssemblyStructure.Build("top", "top.SLDASM", id => m.TryGetValue(id, out var x) ? x : null);
            Assert.True(root.Children.Single(c => c.IsAssembly).MissingList);
            Assert.True(AssemblyStructure.Build("x", "x.SLDASM", _ => null).MissingList);
        }
    }
}
