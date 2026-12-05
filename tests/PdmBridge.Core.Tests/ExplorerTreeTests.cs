using System.Linq;
using PdmBridge.Core.Vault;
using Xunit;

namespace PdmBridge.Core.Tests
{
    public class ExplorerTreeTests
    {
        private static readonly string[] Files =
        {
            "MEF27/00_VH_Vehicle/Assem1.SLDASM",
            "MEF27/10_CH_Chassis/01_Parts/pim.SLDPRT",
            "MEF27/10_CH_Chassis/01_Parts/Bracketler/kulak.SLDPRT",
            "MEF27/10_CH_Chassis/03_Drawings/pim.SLDDRW",
            "MEF27/10_CH_Chassis/_Versiyonlar/01_Parts/pim.SLDPRT/v001_RA/pim.SLDPRT",
            "MEF27/20_SU_Suspension/02_Subassemblies/onlutest.SLDASM",
            "MEF27/_Korunan_Eski_Dosyalar/eski.SLDPRT",
        };

        private static VaultConfig Config() => VaultConfig.CreateDefault("MEF27");

        [Fact]
        public void Build_AllNodeFirst_WithPartsAndAssemblies_ThenSubteamsInFolderOrder()
        {
            var nodes = ExplorerTree.Build(Config(), Files);

            Assert.Equal(ExplorerTree.AllText, nodes[0].Text);
            Assert.Equal(new[] { "Parçalar", "Montajlar" }, nodes[0].Children.Select(c => c.Text));
            Assert.Equal(
                new[] { "00_VH_Vehicle", "10_CH_Chassis", "20_SU_Suspension", "30_PT_Powertrain_Drivetrain",
                        "40_EL_Electronics", "50_SW_Software", "99_SP_Standard_Parts" },
                nodes.Skip(1).Select(n => n.Text));
        }

        [Fact]
        public void Build_SubteamShowsStandardSubfolders_PlusFolderWithFiles_ButNotVersionArchive()
        {
            var chassis = ExplorerTree.Build(Config(), Files).Single(n => n.Text == "10_CH_Chassis");

            Assert.Equal(new[] { "00_Master", "01_Parts", "02_Subassemblies", "03_Drawings" }, chassis.Children.Select(c => c.Text));
            var parts = chassis.Children.Single(c => c.Text == "01_Parts");
            Assert.Equal(new[] { "Bracketler" }, parts.Children.Select(c => c.Text));
            Assert.Empty(ExplorerTree.Build(Config(), Files).Single(n => n.Text == "00_VH_Vehicle").Children);
        }

        [Fact]
        public void Filters_SubteamShowsEverythingInside_SubfolderOnlyItsOwn()
        {
            var nodes = ExplorerTree.Build(Config(), Files);
            var visible = Files.Where(f => !f.Contains("_Versiyonlar")).ToList();
            string[] Shown(ExplorerTreeNode n) => visible.Where(n.Matches).ToArray();

            var chassis = nodes.Single(n => n.Text == "10_CH_Chassis");
            Assert.Equal(3, Shown(chassis).Length);
            Assert.Equal(2, Shown(chassis.Children.Single(c => c.Text == "01_Parts")).Length);
            Assert.Single(Shown(chassis.Children.Single(c => c.Text == "03_Drawings")));
            Assert.Empty(Shown(chassis.Children.Single(c => c.Text == "00_Master")));

            Assert.Equal(visible.Count, Shown(nodes[0]).Length);
            Assert.Equal(3, Shown(nodes[0].Children[0]).Length); // parçalar (eski dosya dahil)
            Assert.Equal(2, Shown(nodes[0].Children[1]).Length); // montajlar
        }

        [Fact]
        public void Build_KeysAreUnique()
        {
            var keys = ExplorerTree.Build(Config(), Files).SelectMany(n => n.SelfAndDescendants()).Select(n => n.Key).ToList();
            Assert.Equal(keys.Count, keys.Distinct(System.StringComparer.OrdinalIgnoreCase).Count());
        }
    }
}
