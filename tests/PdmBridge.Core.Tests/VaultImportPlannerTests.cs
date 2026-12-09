using System;
using System.Collections.Generic;
using System.Linq;
using PdmBridge.Core.Vault;
using Xunit;

namespace PdmBridge.Core.Tests
{
    public sealed class VaultImportPlannerTests
    {
        private const string Root = @"C:\Vault";

        private static readonly string[] Folders =
        {
            "MEF27",
            "MEF27/Vehicle_Assembly",
            "MEF27/Suspension",
            "MEF27/Chassis"
        };

        private static VaultImportContext Ctx(
            IEnumerable<string>? existing = null,
            Dictionary<string, string>? hashes = null,
            HashSet<string>? existingOnDisk = null)
        {
            return new VaultImportContext
            {
                LocalVaultRoot = Root,
                FolderOptions = Folders,
                ExistingFiles = (existing ?? Array.Empty<string>()).ToList(),
                ComputeHash = p => hashes != null && hashes.TryGetValue(p, out var h) ? h : "hash:" + p,
                FileExists = p => existingOnDisk != null && existingOnDisk.Contains(p)
            };
        }

        private static ImportSourceFile Src(string path, params string[] parents) =>
            new ImportSourceFile { SourcePath = path, ParentPaths = parents.ToList() };

        [Fact]
        public void Drawing_whose_part_is_already_in_vault_goes_to_the_subteams_Drawings_folder()
        {
            const string top = @"D:\Masaustu\pim.SLDDRW";
            const string part = @"C:\Vault\MEF27\Chassis\Parts\pim.SLDPRT";
            var ctx = new VaultImportContext
            {
                LocalVaultRoot = Root,
                FolderOptions = new[] { "MEF27", "MEF27/Chassis", "MEF27/Chassis/Parts", "MEF27/Chassis/Drawings" },
                ExistingFiles = new List<string> { "MEF27/Chassis/Parts/pim.SLDPRT" },
                ComputeHash = p => "hash:" + p,
                FileExists = p => false
            };

            var plan = VaultImportPlanner.BuildPlan(top, new[] { Src(part, top) }, ctx);

            var drawing = plan.Find(top)!;
            Assert.Equal(ImportFileKind.Drawing, drawing.Kind);
            Assert.Equal(ImportAction.CopyToVault, drawing.Action);
            Assert.True(drawing.TargetFolder == "MEF27/Chassis/Drawings",
                $"klasör='{drawing.TargetFolder}' neden='{drawing.SuggestionReason}' parça={plan.Find(part)!.Action}/{plan.Find(part)!.FinalRelativePath} çocuklar={plan.ChildrenOf(drawing).Count()}");
            Assert.Equal(ImportAction.KeepInPlace, plan.Find(part)!.Action);
            Assert.Equal(new[] { top }, plan.CheckInOrder().Select(i => i.SourcePath)); // yalnızca resim yüklenir
        }

        [Fact]
        public void Parts_follow_assembly_folder_and_folder_name_match_wins()
        {
            const string top = @"D:\Random\Car.SLDASM";
            var sources = new[]
            {
                Src(@"D:\Random\Wheel.SLDPRT", top),
                Src(@"E:\Downloads\Suspension\Arm.SLDPRT", top)
            };

            var plan = VaultImportPlanner.BuildPlan(top, sources, Ctx());
            var asm = plan.Find(top)!;
            var wheel = plan.Find(@"D:\Random\Wheel.SLDPRT")!;
            var arm = plan.Find(@"E:\Downloads\Suspension\Arm.SLDPRT")!;

            // Üst montajın öneri kaynağı yok: kullanıcı seçmeli.
            Assert.Equal(string.Empty, asm.TargetFolder);
            Assert.True(asm.HasErrors);

            // Kaynak klasör adı "Suspension" kasadaki klasörle eşleşir.
            Assert.Equal("MEF27/Suspension", arm.TargetFolder);
            Assert.False(arm.FolderFollowsParent);

            // Montaja klasör seçilince, ona bağlı parça da onu izler; eşleşen parça izlemez.
            asm.TargetFolder = "MEF27/Chassis";
            asm.FolderSetByUser = true;
            VaultImportPlanner.PropagateFolder(plan, asm);
            VaultImportPlanner.Validate(plan, Ctx());

            Assert.Equal("MEF27/Chassis", wheel.TargetFolder);
            Assert.Equal("MEF27/Suspension", arm.TargetFolder);
            Assert.False(plan.HasErrors);
        }

        [Fact]
        public void User_chosen_folder_is_not_overwritten_by_parent_change()
        {
            const string top = @"D:\Random\Car.SLDASM";
            var plan = VaultImportPlanner.BuildPlan(top, new[] { Src(@"D:\Random\Wheel.SLDPRT", top) }, Ctx());
            var asm = plan.Find(top)!;
            var wheel = plan.Find(@"D:\Random\Wheel.SLDPRT")!;

            wheel.TargetFolder = "MEF27/Suspension";
            wheel.FolderSetByUser = true;
            wheel.FolderFollowsParent = false;

            asm.TargetFolder = "MEF27/Chassis";
            VaultImportPlanner.PropagateFolder(plan, asm);

            Assert.Equal("MEF27/Suspension", wheel.TargetFolder);
        }

        [Fact]
        public void Files_already_in_vault_stay_and_top_level_suggests_their_folder()
        {
            const string top = @"D:\Random\Car.SLDASM";
            var inVault = Root + @"\MEF27\Vehicle_Assembly\Frame.SLDPRT";
            var plan = VaultImportPlanner.BuildPlan(top, new[] { Src(inVault, top) },
                Ctx(existing: new[] { "MEF27/Vehicle_Assembly/Frame.SLDPRT" }));

            var frame = plan.Find(inVault)!;
            Assert.Equal(ImportAction.KeepInPlace, frame.Action);
            Assert.Equal("MEF27/Vehicle_Assembly/Frame.SLDPRT", frame.FinalRelativePath);
            Assert.Equal(new[] { ImportAction.KeepInPlace }, frame.AllowedActions.ToArray());

            var asm = plan.Find(top)!;
            Assert.Equal("MEF27/Vehicle_Assembly", asm.TargetFolder);
            Assert.False(plan.HasErrors);
        }

        [Fact]
        public void Identical_same_name_file_in_vault_is_reused()
        {
            const string top = @"D:\Random\Car.SLDASM";
            var outside = @"D:\Random\Bolt.SLDPRT";
            var vaultCopy = Root + @"\MEF27\Chassis\Bolt.SLDPRT";
            var hashes = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                [outside] = "same",
                [vaultCopy] = "same"
            };

            var plan = VaultImportPlanner.BuildPlan(top, new[] { Src(outside, top) },
                Ctx(existing: new[] { "MEF27/Chassis/Bolt.SLDPRT" }, hashes: hashes));

            var bolt = plan.Find(outside)!;
            Assert.Equal(ImportAction.UseExisting, bolt.Action);
            Assert.Equal("MEF27/Chassis/Bolt.SLDPRT", bolt.FinalRelativePath);
            Assert.False(bolt.HasErrors);
        }

        [Fact]
        public void Different_file_with_same_name_in_vault_blocks_copy_until_renamed()
        {
            const string top = @"D:\Random\Car.SLDASM";
            var outside = @"D:\Random\Bolt.SLDPRT";
            var plan = VaultImportPlanner.BuildPlan(top, new[] { Src(outside, top) },
                Ctx(existing: new[] { "MEF27/Chassis/Bolt.SLDPRT" }));

            var bolt = plan.Find(outside)!;
            var asm = plan.Find(top)!;
            asm.TargetFolder = "MEF27/Suspension";
            VaultImportPlanner.PropagateFolder(plan, asm);
            var ctx = Ctx(existing: new[] { "MEF27/Chassis/Bolt.SLDPRT" });
            VaultImportPlanner.Validate(plan, ctx);

            Assert.Equal(ImportAction.CopyToVault, bolt.Action);
            Assert.Contains(ImportAction.UseExisting, bolt.AllowedActions);
            Assert.True(bolt.HasErrors); // SOLIDWORKS aynı isimli iki dosyayı aynı anda açamaz

            bolt.TargetFileName = "Bolt_M8.SLDPRT";
            VaultImportPlanner.Validate(plan, ctx);
            Assert.False(bolt.HasErrors);

            // Uzantı değiştirilemez.
            bolt.TargetFileName = "Bolt_M8.SLDASM";
            VaultImportPlanner.Validate(plan, ctx);
            Assert.True(bolt.HasErrors);
        }

        [Fact]
        public void Two_items_with_same_target_are_rejected()
        {
            const string top = @"D:\Random\Car.SLDASM";
            var a = @"D:\A\Plate.SLDPRT";
            var b = @"D:\B\Plate.SLDPRT";
            var plan = VaultImportPlanner.BuildPlan(top, new[] { Src(a, top), Src(b, top) }, Ctx());
            var asm = plan.Find(top)!;
            asm.TargetFolder = "MEF27/Chassis";
            VaultImportPlanner.PropagateFolder(plan, asm);
            VaultImportPlanner.Validate(plan, Ctx());

            Assert.True(plan.Find(a)!.HasErrors);
            Assert.True(plan.Find(b)!.HasErrors);

            plan.Find(b)!.TargetFileName = "Plate_2.SLDPRT";
            VaultImportPlanner.Validate(plan, Ctx());
            Assert.False(plan.HasErrors);
        }

        [Fact]
        public void Target_existing_on_disk_is_rejected()
        {
            const string top = @"D:\Random\Car.SLDASM";
            var onDisk = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { Root + @"\MEF27\Chassis\Car.SLDASM" };
            var plan = VaultImportPlanner.BuildPlan(top, Array.Empty<ImportSourceFile>(), Ctx(existingOnDisk: onDisk));
            plan.TopLevel!.TargetFolder = "MEF27/Chassis";
            VaultImportPlanner.Validate(plan, Ctx(existingOnDisk: onDisk));

            Assert.True(plan.TopLevel.HasErrors);
        }

        [Fact]
        public void Toolbox_parts_are_excluded_without_error()
        {
            const string top = @"D:\Random\Car.SLDASM";
            var tb = @"C:\SOLIDWORKS Data\browser\ISO\bolts\Hex Bolt.SLDPRT";
            var plan = VaultImportPlanner.BuildPlan(top, new[] { Src(tb, top) }, Ctx());

            var item = plan.Find(tb)!;
            Assert.True(item.IsToolbox);
            Assert.Equal(ImportAction.Exclude, item.Action);
            Assert.Empty(item.Issues);
            Assert.Null(item.FinalRelativePath);
        }

        [Theory]
        [InlineData(@"C:\Users\x\AppData\Local\Temp\swx9204\VC~~\Front Left WB Tie-Rod etüdü\Şasi part^Front Left WB Tie-Rod etüdü.SLDPRT", true)]
        [InlineData(@"D:\Bir yer\VC~~\Asm\Part1^Asm.SLDPRT", true)]
        [InlineData(@"Part1^Asm.SLDPRT", true)]
        [InlineData(@"D:\Masaustu\Front Left Upright.SLDPRT", false)]
        [InlineData(@"D:\Masaustu\Tuhaf^Ad.SLDPRT", false)] // geçici klasör dışında '^' içeren gerçek dosya
        [InlineData("", false)]
        public void Virtual_components_are_recognized(string path, bool expected)
        {
            Assert.Equal(expected, VaultImportPlanner.IsVirtualComponentPath(path));
        }

        [Fact]
        public void Virtual_component_in_temp_folder_is_recognized()
        {
            var p = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "swx1", "Part1^Asm.SLDPRT");
            Assert.True(VaultImportPlanner.IsVirtualComponentPath(p));
        }

        [Fact]
        public void Virtual_components_are_not_planned_as_files()
        {
            const string top = @"D:\Masaustu\4 köşe.SLDASM";
            const string sub = @"D:\Masaustu\Front Left WB Tie-Rod etüdü.SLDASM";
            const string virt = @"C:\Users\x\AppData\Local\Temp\swx9204\VC~~\Front Left WB Tie-Rod etüdü\Şasi part^Front Left WB Tie-Rod etüdü.SLDPRT";
            const string part = @"D:\Masaustu\Front Left Upright.SLDPRT";

            var plan = VaultImportPlanner.BuildPlan(top, new[] { Src(sub, top), Src(virt, sub), Src(part, sub, virt) }, Ctx());

            Assert.Null(plan.Find(virt));
            Assert.Equal(3, plan.Items.Count);
            Assert.Equal(new[] { sub }, plan.Find(part)!.ParentPaths);
        }

        [Fact]
        public void In_vault_assembly_referencing_outside_part_is_blocked()
        {
            var vaultAsm = Root + @"\MEF27\Chassis\Sub.SLDASM";
            var outside = @"D:\Random\Wheel.SLDPRT";
            const string top = @"D:\Random\Car.SLDASM";
            var plan = VaultImportPlanner.BuildPlan(top, new[] { Src(vaultAsm, top), Src(outside, vaultAsm) },
                Ctx(existing: new[] { "MEF27/Chassis/Sub.SLDASM" }));

            Assert.True(plan.Find(vaultAsm)!.HasErrors);
        }

        [Fact]
        public void Check_in_order_puts_deepest_files_first_and_top_level_last()
        {
            const string top = @"D:\Random\Car.SLDASM";
            var sub = @"D:\Random\Sub.SLDASM";
            var part = @"D:\Random\Wheel.SLDPRT";
            var plan = VaultImportPlanner.BuildPlan(top, new[] { Src(sub, top), Src(part, sub) }, Ctx());

            var order = plan.CheckInOrder().Select(i => i.SourcePath).ToList();
            Assert.Equal(new[] { part, sub, top }, order);
        }

        private static readonly string[] RealFolders =
        {
            "MEF27",
            "MEF27/Chassis", "MEF27/Chassis/Parts", "MEF27/Chassis/Subassemblies", "MEF27/Chassis/Drawings",
            "MEF27/Suspension", "MEF27/Suspension/Parts", "MEF27/Suspension/Subassemblies", "MEF27/Suspension/Drawings",
            "MEF27/Vehicle_Assembly", "MEF27/Vehicle_Assembly/MainAssembly"
        };

        [Fact]
        public void Children_go_to_parts_and_subassemblies_folders_of_the_chosen_subteam()
        {
            const string top = @"D:\Random\Car.SLDASM";
            var sub = @"D:\Random\Upright.SLDASM";
            var part = @"D:\Random\Hub.SLDPRT";
            var ctx = new VaultImportContext
            {
                LocalVaultRoot = Root,
                FolderOptions = RealFolders,
                ComputeHash = p => p,
                FileExists = _ => false
            };
            var plan = VaultImportPlanner.BuildPlan(top, new[] { Src(sub, top), Src(part, sub) }, ctx);

            var asm = plan.Find(top)!;
            asm.TargetFolder = "MEF27/Suspension/Subassemblies";
            asm.FolderSetByUser = true;
            VaultImportPlanner.PropagateFolder(plan, asm);
            VaultImportPlanner.Validate(plan, ctx);

            Assert.Equal("MEF27/Suspension/Subassemblies", plan.Find(sub)!.TargetFolder);
            Assert.Equal("MEF27/Suspension/Parts", plan.Find(part)!.TargetFolder);
            Assert.False(plan.HasErrors);

            // Alt takımın kendisi seçilirse de tür klasörlerine dağıtılır.
            asm.TargetFolder = "MEF27/Chassis";
            VaultImportPlanner.PropagateFolder(plan, asm);
            Assert.Equal("MEF27/Chassis/Subassemblies", plan.Find(sub)!.TargetFolder);
            Assert.Equal("MEF27/Chassis/Parts", plan.Find(part)!.TargetFolder);
        }

        [Fact]
        public void Generic_source_folder_name_is_ambiguous_and_not_used()
        {
            Assert.Null(VaultImportPlanner.MatchFolderByName(@"D:\Project\Parts\x.SLDPRT", RealFolders));
            Assert.Equal("MEF27/Suspension/Parts",
                VaultImportPlanner.MatchFolderByName(@"D:\Suspension\Parts\x.SLDPRT", new[] { "MEF27/Suspension/Parts" }));
            Assert.Equal("MEF27/Suspension",
                VaultImportPlanner.MatchFolderByName(@"D:\Old\Suspension\Parts\x.SLDPRT", RealFolders));
        }

        [Fact]
        public void Folder_name_match_ignores_drive_letter_and_prefers_deepest_source_folder()
        {
            Assert.Equal("MEF27/Chassis",
                VaultImportPlanner.MatchFolderByName(@"D:\MEF27\Chassis\x.SLDPRT", Folders));
            Assert.Null(VaultImportPlanner.MatchFolderByName(@"D:\Other\x.SLDPRT", Folders));
        }
    }
}
