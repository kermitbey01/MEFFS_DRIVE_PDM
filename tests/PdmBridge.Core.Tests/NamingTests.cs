using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using PdmBridge.Core.Models;
using PdmBridge.Core.Naming;
using PdmBridge.Core.Vault;
using Xunit;

namespace PdmBridge.Core.Tests
{
    public class NamingTests
    {
        [Fact]
        public void Name_IsBuiltAndParsed_WithAndWithoutDirection()
        {
            var n = new PartName { Team = "SU", Subsystem = "FC", Type = "P", Number = 12, Direction = "FL", Description = "UprightKnuckle" };
            Assert.Equal("SU-FC-P-012-FL_UprightKnuckle.SLDPRT", n.FileName("sldprt"));
            n.Direction = string.Empty;
            Assert.Equal("SU-FC-P-012_UprightKnuckle", n.BaseName);

            var p = PartName.TryParse("SU-FC-P-012-FL_UprightKnuckle.SLDPRT")!;
            Assert.Equal(("SU", "FC", "P", 12, "FL", "UprightKnuckle"), (p.Team, p.Subsystem, p.Type, p.Number, p.Direction, p.Description));
            Assert.Equal(string.Empty, PartName.TryParse("CH-GN-M-000_ChassisMaster.SLDASM")!.Direction);
            Assert.Null(PartName.TryParse("pim.SLDPRT"));
            Assert.Null(PartName.TryParse("SU-FC-P-12_X.SLDPRT"));
        }

        [Theory]
        [InlineData("ön süspansiyon braketi", "OnSuspansiyonBraketi")]
        [InlineData("upright knuckle", "UprightKnuckle")]
        [InlineData("UprightKnuckle", "UprightKnuckle")]
        [InlineData("M8 cıvata-pul", "M8CivataPul")]
        [InlineData("çok çok çok uzun bir açıklama metni burada", "CokCokCokUzunBirAciklamaMetniB")]
        public void Description_IsCleanedToPascalCaseAscii(string input, string expected) =>
            Assert.Equal(expected, PartName.CleanDescription(input));

        [Fact]
        public void Validate_ChecksSelectionsTypeExtensionAndMaster()
        {
            var c = NamingCatalog.CreateDefault();
            var ok = new PartName { Team = "CH", Subsystem = "FB", Type = "P", Number = 5, Description = "Plate" };
            Assert.Null(PartName.Validate(c, ok, "SLDPRT"));
            Assert.Contains("SLDASM", PartName.Validate(c, ok, "SLDASM"));
            Assert.NotNull(PartName.Validate(c, new PartName { Team = "CH", Subsystem = "FC", Type = "P", Description = "X" }, "SLDPRT")); // FC şasinin değil
            Assert.Contains("boş", PartName.Validate(c, new PartName { Team = "CH", Subsystem = "FB", Type = "P" }, "SLDPRT"));
            Assert.Contains("000", PartName.Validate(c, new PartName { Team = "CH", Subsystem = "GN", Type = "M", Number = 4, Description = "Master" }, "SLDASM"));
            Assert.Equal(new[] { "GN", "FR", "FB" }, c.SubsystemsOf("CH").Take(3).Select(s => s.Code));
            Assert.All(c.TypesFor("SLDASM"), t => Assert.Equal("SLDASM", t.Extension));
        }

        [Fact]
        public void Xlsx_IsParsedByHeaderNames_AndDirectionsSheetIsAdded()
        {
            var xlsx = MiniWorkbook(
                ("Takımlar", new[] { new[] { "Kod", "Ad (EN)", "Ad (TR)", "Klasör adı" }, new[] { "SU", "Suspension", "Süspansiyon", "20_SU_Suspension" } }),
                ("Alt Sistemler", new[] { new[] { "Takım", "Kod", "Ad (EN)", "Ad (TR)" }, new[] { "SU", "FC", "FrontCorner", "Ön Köşe" },
                                          new[] { "SU", "", "boş satır", "" } }),
                ("Türler", new[] { new[] { "Kod", "Ad (TR)", "Ad (EN)", "SolidWorks uzantısı", "Klasör (takım klasörü içinde)" },
                                   new[] { "P", "Parça", "Part", "SLDPRT", "01_Parts" },
                                   new[] { "Not: çizim aynı adı taşır", "", "", "", "" } }));

            var c = NamingCatalogXlsx.Parse(new MemoryStream(xlsx));
            Assert.Equal("Suspension – Süspansiyon", c.Teams.Single().Description);
            Assert.Equal("20_SU_Suspension", c.Teams.Single().Folder);
            Assert.Equal("FrontCorner – Ön Köşe", c.Subsystem("SU", "FC")!.Description);
            Assert.Single(c.Subsystems);
            Assert.Equal(("SLDPRT", "01_Parts"), (c.Types.Single().Extension, c.Types.Single().Folder));
            Assert.Contains(c.Directions, d => d.Code == "FL"); // sayfa yok: varsayılanlar

            var withDirections = NamingCatalogXlsx.EnsureDirectionsSheet(xlsx);
            var c2 = NamingCatalogXlsx.Parse(new MemoryStream(withDirections));
            Assert.Equal(NamingCatalog.DefaultDirections().Select(d => d.Code), c2.Directions.Select(d => d.Code));
            Assert.Same(withDirections, NamingCatalogXlsx.EnsureDirectionsSheet(withDirections)); // ikinci kez eklenmez
        }

        [Fact]
        public async Task Numbers_ArePerTeam_SkipTaken_AndIgnoreMaster()
        {
            var cfg = VaultConfig.CreateDefault("MEF27");
            var remote = new FakeRemoteStore();
            var local = new[]
            {
                "MEF27/20_SU_Suspension/01_Parts/SU-FC-P-012_Upright.SLDPRT",
                "MEF27/20_SU_Suspension/00_Master/SU-GN-M-000_SuspensionMaster.SLDASM",
                "MEF27/10_CH_Chassis/01_Parts/CH-FB-P-040_Plate.SLDPRT"
            };
            Assert.Equal(13, PartNumbers.NextFree("SU", local, new string[0], cfg));
            Assert.Equal(1, PartNumbers.NextFree("PT", local, new string[0], cfg));

            Assert.Equal(13, await PartNumbers.ReserveAsync(remote, cfg, "SU", local, "a@x", CancellationToken.None));
            Assert.Equal(14, await PartNumbers.ReserveAsync(remote, cfg, "SU", local, "b@x", CancellationToken.None));
            Assert.Equal(41, await PartNumbers.ReserveAsync(remote, cfg, "CH", local, "a@x", CancellationToken.None));
            // Başka bilgisayar 15'i aldı ama bu bilgisayarın listesinde henüz yok: çakışma algılanır, sonraki verilir.
            Assert.True(await remote.TryReserveAsync(PartNumbers.ReservationFolder(cfg, "SU") + "/015", "c@x", CancellationToken.None));
            Assert.False(await remote.TryReserveAsync(PartNumbers.ReservationFolder(cfg, "SU") + "/015", "d@x", CancellationToken.None));
        }

        [Fact]
        public async Task Rename_RecordsOldName_AndResolverFindsRenamedFile()
        {
            var cfg = VaultConfig.CreateDefault("MEF27");
            var remote = new FakeRemoteStore();
            var item = await remote.CreateOrUpdateFileByPathAsync("MEF27/20_SU_Suspension/01_Parts/pim.SLDPRT", new MemoryStream(new byte[] { 1 }),
                WorkflowState.Calismada, "00", 1, "a@x", CancellationToken.None);
            var f = new VaultFile { FileId = item.FileId, RelativePath = item.RelativePath };
            const string newName = "SU-HB-P-001_Pin.SLDPRT";

            Assert.Null(FileRename.Check(f, newName, new[] { f.RelativePath }));
            Assert.Contains("zaten var", FileRename.Check(f, newName, new[] { f.RelativePath, "MEF27/10_CH_Chassis/01_Parts/" + newName }));
            Assert.Contains("uzantısı", FileRename.Check(f, "x.SLDASM", new[] { f.RelativePath }));

            var newPath = await FileRename.RenameAsync(remote, cfg, new UserIdentity { Email = "a@x" }, f, newName, CancellationToken.None);
            Assert.Equal("MEF27/20_SU_Suspension/01_Parts/" + newName, newPath);

            var tree = await remote.GetCachedTreeAsync(CancellationToken.None);
            var markers = FileRename.ReadMarkers(cfg, tree).ToList();
            Assert.Equal(("pim.SLDPRT", item.FileId), markers.Single());

            var renamedFile = new VaultFile { FileId = item.FileId, RelativePath = newPath };
            var resolved = MissingReferenceResolver.Resolve(@"C:\V\MEF27\Chassis\Parts\pim.SLDPRT", @"C:\V", cfg,
                new[] { renamedFile }, _ => true, out _, markers);
            Assert.Equal(newPath, resolved);
        }

        /// <summary>Paylaşılan dize tablosu olmadan (inlineStr) en küçük geçerli xlsx.</summary>
        private static byte[] MiniWorkbook(params (string Name, string[][] Rows)[] sheets)
        {
            using var ms = new MemoryStream();
            using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, true))
            {
                void Put(string path, string xml)
                {
                    using var w = new StreamWriter(zip.CreateEntry(path).Open(), new UTF8Encoding(false));
                    w.Write(xml);
                }
                const string ns = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";
                const string rns = "http://schemas.openxmlformats.org/officeDocument/2006/relationships";
                var ct = new StringBuilder("<?xml version=\"1.0\" encoding=\"UTF-8\"?><Types xmlns=\"http://schemas.openxmlformats.org/package/2006/content-types\">" +
                                           "<Default Extension=\"xml\" ContentType=\"application/xml\"/>");
                var wb = new StringBuilder($"<?xml version=\"1.0\" encoding=\"UTF-8\"?><workbook xmlns=\"{ns}\" xmlns:r=\"{rns}\"><sheets>");
                var rels = new StringBuilder("<?xml version=\"1.0\" encoding=\"UTF-8\"?><Relationships xmlns=\"http://schemas.openxmlformats.org/package/2006/relationships\">");
                for (int i = 0; i < sheets.Length; i++)
                {
                    wb.Append($"<sheet name=\"{sheets[i].Name}\" sheetId=\"{i + 1}\" r:id=\"rId{i + 1}\"/>");
                    rels.Append($"<Relationship Id=\"rId{i + 1}\" Type=\"{rns}/worksheet\" Target=\"worksheets/sheet{i + 1}.xml\"/>");
                    ct.Append($"<Override PartName=\"/xl/worksheets/sheet{i + 1}.xml\" ContentType=\"application/vnd.openxmlformats-officedocument.spreadsheetml.worksheet+xml\"/>");
                    var data = new StringBuilder($"<?xml version=\"1.0\" encoding=\"UTF-8\"?><worksheet xmlns=\"{ns}\"><sheetData>");
                    for (int r = 0; r < sheets[i].Rows.Length; r++)
                    {
                        data.Append($"<row r=\"{r + 1}\">");
                        for (int c = 0; c < sheets[i].Rows[r].Length; c++)
                            data.Append($"<c r=\"{(char)('A' + c)}{r + 1}\" t=\"inlineStr\"><is><t>{System.Security.SecurityElement.Escape(sheets[i].Rows[r][c])}</t></is></c>");
                        data.Append("</row>");
                    }
                    Put($"xl/worksheets/sheet{i + 1}.xml", data + "</sheetData></worksheet>");
                }
                Put("[Content_Types].xml", ct + "</Types>");
                Put("xl/workbook.xml", wb + "</sheets></workbook>");
                Put("xl/_rels/workbook.xml.rels", rels + "</Relationships>");
            }
            return ms.ToArray();
        }
    }
}
