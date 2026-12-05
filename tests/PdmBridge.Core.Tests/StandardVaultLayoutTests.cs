using System;
using System.Collections.Generic;
using System.Linq;
using PdmBridge.Core.Models;
using PdmBridge.Core.Vault;
using Xunit;

namespace PdmBridge.Core.Tests
{
    public sealed class StandardVaultLayoutTests
    {
        [Fact]
        public void Default_BuildsTheStandardFolderTree()
        {
            var cfg = VaultConfig.CreateDefault("MEF27");
            var planned = new VaultPathResolver(cfg).BuildPlannedFolderStructure()
                .Where(p => !p.Contains("_Versiyonlar") && !p.StartsWith(".pdmbridge"))
                .ToList();

            Assert.Contains("MEF27/00_VH_Vehicle", planned);
            Assert.Contains("MEF27/99_SP_Standard_Parts", planned);
            foreach (var st in new[] { "10_CH_Chassis", "20_SU_Suspension", "30_PT_Powertrain_Drivetrain", "40_EL_Electronics", "50_SW_Software" })
                foreach (var sub in new[] { "00_Master", "01_Parts", "02_Subassemblies", "03_Drawings" })
                    Assert.Contains($"MEF27/{st}/{sub}", planned);

            // Vehicle ve Standard_Parts'ın alt klasörü yok.
            Assert.DoesNotContain(planned, p => p.StartsWith("MEF27/00_VH_Vehicle/") || p.StartsWith("MEF27/99_SP_Standard_Parts/"));
        }

        [Fact]
        public void MissingStandardFolders_EmptyForDefault_ListsAllForOldConfig()
        {
            Assert.Empty(StandardVaultLayout.MissingStandardFolders(VaultConfig.CreateDefault("MEF27")));
            var old = new VaultConfig { SeasonFolder = "MEF27" };
            old.Subteams["Chassis"] = new SubteamConfig { Folders = { "MEF27/Chassis" } };
            Assert.Equal(7, StandardVaultLayout.MissingStandardFolders(old).Count);
        }

        [Fact]
        public void ChangeSeason_KeepsNumberedFolderNames()
        {
            var cfg = VaultConfig.CreateDefault("MEF27");
            cfg.ChangeSeasonFolder("MEF28");
            Assert.Equal("MEF28/10_CH_Chassis", cfg.Subteams["Chassis"].Folders.Single());
            Assert.Equal("MEF28/00_VH_Vehicle", cfg.Subteams["Vehicle"].Folders.Single());
        }

        [Fact]
        public void ApplyTo_OldConfig_CarriesReviewersAndNamingRules_AndKeepsUnknownSubteams()
        {
            var old = new VaultConfig { SeasonFolder = "MEF27" };
            old.Subteams["Chassis"] = new SubteamConfig { Folders = { "MEF27/Chassis" }, Reviewers = { "lead@team.com" }, NamingRegex = "^CH_" };
            old.Subteams["Powertrain&Drivetrain"] = new SubteamConfig { Folders = { "MEF27/Powertrain&Drivetrain" }, Reviewers = { "pt@team.com" } };
            old.Subteams["Vehicle_Assembly"] = new SubteamConfig { Folders = { "MEF27/Vehicle_Assembly" }, Reviewers = { "vh@team.com" } };
            old.Subteams["Aero"] = new SubteamConfig { Folders = { "MEF27/Aero" } };

            StandardVaultLayout.ApplyTo(old);

            Assert.Equal("MEF27/10_CH_Chassis", old.Subteams["Chassis"].Folders.Single());
            Assert.Equal(new[] { "lead@team.com" }, old.Subteams["Chassis"].Reviewers);
            Assert.Equal("^CH_", old.Subteams["Chassis"].NamingRegex);
            Assert.Equal(new[] { "pt@team.com" }, old.Subteams["Powertrain_Drivetrain"].Reviewers);
            Assert.Equal(new[] { "vh@team.com" }, old.Subteams["Vehicle"].Reviewers);
            Assert.False(old.Subteams.ContainsKey("Powertrain&Drivetrain"));
            Assert.False(old.Subteams.ContainsKey("Vehicle_Assembly"));
            Assert.Equal("MEF27/Aero", old.Subteams["Aero"].Folders.Single());
        }

        [Theory]
        [InlineData("MEF27/Chassis/Parts/pim.SLDPRT", "MEF27/10_CH_Chassis/01_Parts")]
        [InlineData("MEF27/Chassis/Drawings/pim.SLDDRW", "MEF27/10_CH_Chassis/03_Drawings")]
        [InlineData("MEF27/Chassis/Bolt.SLDPRT", "MEF27/10_CH_Chassis/01_Parts")]
        [InlineData("MEF27/Suspension/Parts/onlutest.SLDASM", "MEF27/20_SU_Suspension/02_Subassemblies")] // türüne göre
        [InlineData("MEF27/Powertrain&Drivetrain/Parts/asm.SLDASM", "MEF27/30_PT_Powertrain_Drivetrain/02_Subassemblies")]
        [InlineData("MEF27/Vehicle_Assembly/Assem1.SLDASM", "MEF27/00_VH_Vehicle")]
        [InlineData("MEF27/Vehicle_Assembly/MainAssembly/Car.SLDASM", "MEF27/00_VH_Vehicle")]
        [InlineData("MEF27/Electronics/Enclosures/box.SLDPRT", "MEF27/40_EL_Electronics/01_Parts")]
        [InlineData("MEF27/Software/Docs/readme.pdf", "MEF27/50_SW_Software")]
        [InlineData("MEF27/Standard_Parts/Fasteners/M6.SLDPRT", "MEF27/99_SP_Standard_Parts")]
        [InlineData("MEF27/90_SP_Standard_Parts/M8.SLDPRT", "MEF27/99_SP_Standard_Parts")]
        [InlineData("MEF27/Chassis/_Versiyonlar/Parts/pim.SLDPRT/v001_R00/pim.SLDPRT", "MEF27/10_CH_Chassis/_Versiyonlar/Parts/pim.SLDPRT/v001_R00")]
        [InlineData("MEF27/Garip/x.SLDPRT", "MEF27/_Korunan_Eski_Dosyalar")]
        public void RelocationTarget_DependsOnSubteamAndFileKind(string oldPath, string expectedFolder)
        {
            var cfg = VaultConfig.CreateDefault("MEF27");
            Assert.Equal(expectedFolder, VaultSetup.SuggestTargetFolderForRelocatedFile(oldPath, cfg, preserveSubpath: false));
        }

        [Fact]
        public void RelocationTarget_OldMainAssemblyGoesToMaster_WhenSubteamHasOne()
        {
            var cfg = VaultConfig.CreateDefault("MEF27");
            Assert.Equal("MEF27/20_SU_Suspension/00_Master",
                VaultSetup.SuggestTargetFolderForRelocatedFile("MEF27/Suspension/MainAssembly/SU.SLDASM", cfg, preserveSubpath: false));
        }

        private static RemoteItem Dir(string path) => new RemoteItem { FileId = "d:" + path, RelativePath = path, IsFolder = true };
        private static RemoteItem File(string id, string path) => new RemoteItem { FileId = id, RelativePath = path };

        private static FolderMigrationPlan Plan(IEnumerable<RemoteItem> tree, params LockRecord[] locks)
        {
            var cfg = VaultConfig.CreateDefault("MEF27");
            var planned = new VaultPathResolver(cfg).BuildPlannedFolderStructure();
            return VaultSetup.BuildMigrationPlan(cfg, planned, tree.ToList(), locks);
        }

        [Fact]
        public void MigrationPlan_MovesOldFiles_LeavesNewStructureAlone_AndSkipsLockedAndCollidingFiles()
        {
            var plan = Plan(new[]
            {
                Dir("MEF27"),
                Dir("MEF27/Chassis"), Dir("MEF27/Chassis/Parts"), Dir("MEF27/Chassis/Subassemblies"),
                File("pim", "MEF27/Chassis/Parts/pim.SLDPRT"),
                File("locked", "MEF27/Chassis/Parts/locked.SLDPRT"),
                Dir("MEF27/Chassis/_Versiyonlar"),
                File("pim-v1", "MEF27/Chassis/_Versiyonlar/Parts/pim.SLDPRT/v001_R00/pim.SLDPRT"),
                Dir("MEF27/Standard_Parts/Fasteners"), Dir("MEF27/Standard_Parts/Bearings"),
                File("b1", "MEF27/Standard_Parts/Fasteners/same.SLDPRT"),
                File("b2", "MEF27/Standard_Parts/Bearings/same.SLDPRT"),
                // Yeni yapıda, kullanıcının açtığı alt klasör: dokunulmaz.
                Dir("MEF27/10_CH_Chassis"), Dir("MEF27/10_CH_Chassis/01_Parts/Kaynak"),
                File("new", "MEF27/10_CH_Chassis/01_Parts/Kaynak/k.SLDPRT"),
            }, new LockRecord { FileId = "locked", OwnerDisplayName = "Ali" });

            var byId = plan.FilesToRelocateFromOldFolders.ToDictionary(m => m.FileId);

            Assert.Equal("MEF27/10_CH_Chassis/01_Parts", byId["pim"].TargetFolderRelativePath);
            Assert.True(byId["pim"].WillMove);

            Assert.True(byId["pim-v1"].IsVersionArchive);
            Assert.Equal("MEF27/10_CH_Chassis/_Versiyonlar/Parts/pim.SLDPRT/v001_R00", byId["pim-v1"].TargetFolderRelativePath);

            Assert.False(byId["locked"].WillMove);
            Assert.Contains("Ali", byId["locked"].SkipReason);

            // Aynı isimli iki dosya aynı klasöre düşmez: ikincisi eski alt klasör adını korur.
            var b1 = byId["b1"].TargetFolderRelativePath;
            var b2 = byId["b2"].TargetFolderRelativePath;
            Assert.NotEqual(b1, b2);
            Assert.True(byId["b1"].WillMove && byId["b2"].WillMove);

            Assert.False(byId.ContainsKey("new"));
            Assert.DoesNotContain(plan.EmptyOldFoldersToDelete, f => f.RelativePath.StartsWith("MEF27/10_CH_Chassis"));
            Assert.Contains(plan.EmptyOldFoldersToDelete, f => f.RelativePath == "MEF27/Chassis/Subassemblies");
        }

        [Fact]
        public void MigrationPlan_DoesNotOverwriteAFileAlreadyInTheNewFolder()
        {
            var plan = Plan(new[]
            {
                Dir("MEF27/Chassis"), Dir("MEF27/Chassis/Parts"),
                File("old", "MEF27/Chassis/Parts/pim.SLDPRT"),
                File("existing", "MEF27/10_CH_Chassis/01_Parts/pim.SLDPRT"),
            });

            var m = plan.FilesToRelocateFromOldFolders.Single(x => x.FileId == "old");
            Assert.NotEqual("MEF27/10_CH_Chassis/01_Parts", m.TargetFolderRelativePath);
        }
    }
}
