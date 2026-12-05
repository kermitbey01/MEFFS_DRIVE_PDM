using System.Collections.Generic;
using System.Linq;
using PdmBridge.Core.Models;
using PdmBridge.Core.Vault;
using Xunit;

namespace PdmBridge.Core.Tests
{
    public class DrawingCatalogTests
    {
        private static FileReferenceRecord R(string id, string name, int ver) =>
            new FileReferenceRecord { FileId = id, RelativePath = "FS2026/Chassis/" + name, Version = ver };

        [Fact]
        public void Labels_RestartWhenTheModelVersionChanges()
        {
            var labels = DrawingCatalog.Labels(new[] { (1, 9), (2, 9), (3, 10), (4, 10), (5, 10), (6, 0) });
            Assert.Equal("9.1", labels[1]);
            Assert.Equal("9.2", labels[2]);
            Assert.Equal("10.1", labels[3]);
            Assert.Equal("10.3", labels[5]);
            Assert.Equal("v6", labels[6]); // model sürümü bilinmiyor
        }

        [Fact]
        public void AssemblyDrawing_CountsOnlyTheModelsItShowsDirectly()
        {
            // Montaj resmi listesi tüm seviyeleri içerir: sasi.sldasm + içindeki pim ve plaka.
            var drawing = new AssemblyReferenceManifest
            {
                ParentFileId = "drw",
                ParentRelativePath = "FS2026/Chassis/Drawings/sasi.slddrw",
                Dependencies = { R("sasi", "sasi.sldasm", 3), R("pim", "pim.sldprt", 7), R("plaka", "plaka.sldprt", 2) }
            };
            IReadOnlyList<FileReferenceRecord> children(string id) =>
                id == "sasi" ? new[] { R("pim", "pim.sldprt", 7), R("plaka", "plaka.sldprt", 2) } : new FileReferenceRecord[0];

            var direct = DrawingCatalog.DirectModels(drawing, children);
            Assert.Equal(new[] { "sasi" }, direct.Select(d => d.FileId));
        }

        [Fact]
        public void Import_SuggestsTheSubteamsDrawingsFolderForDrawings()
        {
            var folders = new[] { "FS2026/Chassis/Parts", "FS2026/Chassis/Subassemblies", "FS2026/Chassis/Drawings" };
            Assert.Equal("FS2026/Chassis/Drawings",
                VaultImportPlanner.KindFolder("FS2026/Chassis/Parts", ImportFileKind.Drawing, folders));
            Assert.Equal("FS2026/Chassis/Parts",
                VaultImportPlanner.KindFolder("FS2026/Chassis/Drawings", ImportFileKind.Part, folders));
        }

        [Fact]
        public void DrawingIsOutdated_WhenTheModelMovedOnAfterItsCheckIn()
        {
            var link = new DrawingLink { RecordedModelVersion = 9 };
            Assert.False(link.IsOutdated(9));
            Assert.True(link.IsOutdated(10));
            Assert.False(new DrawingLink { RecordedModelVersion = 0 }.IsOutdated(10)); // bilinmiyor: uyarma
        }
    }
}
