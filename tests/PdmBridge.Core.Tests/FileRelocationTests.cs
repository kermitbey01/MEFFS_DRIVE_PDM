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
    public class FileRelocationTests
    {
        private static VaultConfig Config() => VaultConfig.CreateDefault("MEF27");

        private static VaultFile File(string path, string lockOwner = "") =>
            new VaultFile { FileId = "f1", RelativePath = path, LockOwnerEmail = lockOwner, LockOwnerDisplayName = lockOwner };

        [Fact]
        public void Check_AllowsMoveToAnotherFolder_AndWarnsWhenSubteamChanges()
        {
            var f = File("MEF27/10_CH_Chassis/02_Subassemblies/pim.SLDPRT");
            var ok = FileRelocation.Check(Config(), f, "MEF27/10_CH_Chassis/01_Parts", new[] { f.RelativePath });
            Assert.True(ok.CanMove);
            Assert.Empty(ok.Warnings);
            Assert.Equal("MEF27/10_CH_Chassis/01_Parts/pim.SLDPRT", FileRelocation.TargetPath(f, "MEF27/10_CH_Chassis/01_Parts"));

            var other = FileRelocation.Check(Config(), f, "MEF27/20_SU_Suspension/01_Parts", new[] { f.RelativePath });
            Assert.True(other.CanMove);
            Assert.Contains(other.Warnings, w => w.Contains("Chassis → Suspension"));
        }

        [Theory]
        [InlineData("MEF27/10_CH_Chassis/02_Subassemblies", "", "zaten bu klasörde")]
        [InlineData("MEF27/10_CH_Chassis/01_Parts", "ali@x", "check-out")]
        [InlineData("MEF27/10_CH_Chassis/03_Drawings", "", "aynı adlı")]
        [InlineData(".pdmbridge/locks", "", "sistem")]
        [InlineData("MEF27/10_CH_Chassis/_Versiyonlar", "", "sistem")]
        [InlineData("", "", "kök")]
        public void Check_RefusesInvalidMoves(string target, string lockOwner, string expected)
        {
            var f = File("MEF27/10_CH_Chassis/02_Subassemblies/pim.SLDPRT", lockOwner);
            var res = FileRelocation.Check(Config(), f, target,
                new[] { f.RelativePath, "MEF27/10_CH_Chassis/03_Drawings/pim.SLDPRT" });
            Assert.False(res.CanMove);
            Assert.Contains(expected, res.Error);
        }

        [Fact]
        public void Drawings_FollowTheModelToAnotherSubteam_MasterDrawingsStayInMaster()
        {
            var cfg = Config();
            Assert.Equal("MEF27/20_SU_Suspension/03_Drawings", FileRelocation.DrawingFolderFor(cfg, "MEF27/20_SU_Suspension/01_Parts"));
            Assert.Equal("MEF27/20_SU_Suspension/00_Master", FileRelocation.DrawingFolderFor(cfg, "MEF27/20_SU_Suspension/00_Master"));
            Assert.Equal("MEF27/00_VH_Vehicle", FileRelocation.DrawingFolderFor(cfg, "MEF27/00_VH_Vehicle")); // alt klasörsüz takım
            Assert.Null(FileRelocation.DrawingFolderFor(cfg, "MEF27/_Korunan_Eski_Dosyalar"));

            var own = new VaultFile { FileId = "d1", RelativePath = "MEF27/10_CH_Chassis/03_Drawings/pim.SLDDRW" };
            var elsewhere = new VaultFile { FileId = "d2", RelativePath = "MEF27/00_VH_Vehicle/genel.SLDDRW" };
            var follow = FileRelocation.DrawingsToFollow(cfg, "MEF27/10_CH_Chassis/01_Parts/pim.SLDPRT",
                "MEF27/20_SU_Suspension/01_Parts", new[] { own, elsewhere });
            Assert.Equal(("d1", "MEF27/20_SU_Suspension/03_Drawings"), (follow.Single().Drawing.FileId, follow.Single().TargetFolder));

            // Aynı alt takım içinde taşıma: resim yerinde kalır.
            Assert.Empty(FileRelocation.DrawingsToFollow(cfg, "MEF27/10_CH_Chassis/02_Subassemblies/pim.SLDPRT",
                "MEF27/10_CH_Chassis/01_Parts", new[] { own }));
        }

        [Fact]
        public void Check_RefusesFileThatWasNeverCheckedIn()
        {
            var f = new VaultFile { RelativePath = "MEF27/10_CH_Chassis/01_Parts/yeni.SLDPRT" };
            Assert.False(FileRelocation.Check(Config(), f, "MEF27/10_CH_Chassis/02_Subassemblies", new string[0]).CanMove);
        }

        [Fact]
        public async Task MoveAsync_MovesOnDrive_AndRecordsHistory()
        {
            var remote = new FakeRemoteStore();
            var item = await remote.CreateOrUpdateFileByPathAsync("MEF27/10_CH_Chassis/02_Subassemblies/pim.SLDPRT",
                new MemoryStream(new byte[] { 1 }), WorkflowState.Calismada, "00", 1, "a@x", CancellationToken.None);
            var f = new VaultFile { FileId = item.FileId, RelativePath = item.RelativePath, Version = 1 };
            var who = new UserIdentity { Email = "a@x", DisplayName = "A" };

            var newPath = await FileRelocation.MoveAsync(remote, Config(), who, f, "MEF27/10_CH_Chassis/01_Parts", CancellationToken.None);

            Assert.Equal("MEF27/10_CH_Chassis/01_Parts/pim.SLDPRT", newPath);
            Assert.Equal(newPath, (await remote.GetFileItemAsync(item.FileId, CancellationToken.None))!.RelativePath);
            var h = (await remote.GetHistoryAsync(item.FileId, CancellationToken.None)).Single(x => x.EventType == FileRelocation.HistoryEvent);
            Assert.Equal("MEF27/10_CH_Chassis/02_Subassemblies/ → MEF27/10_CH_Chassis/01_Parts/", h.Comment);
        }

        [Fact]
        public async Task MoveAsync_RefusesWhenSomeoneCheckedOutMeanwhile()
        {
            var remote = new FakeRemoteStore();
            var item = await remote.CreateOrUpdateFileByPathAsync("MEF27/10_CH_Chassis/01_Parts/pim.SLDPRT",
                new MemoryStream(new byte[] { 1 }), WorkflowState.Calismada, "00", 1, "a@x", CancellationToken.None);
            await remote.CreateLockAsync(item.FileId, item.RelativePath, new UserIdentity { Email = "b@x" }, CancellationToken.None);
            var f = new VaultFile { FileId = item.FileId, RelativePath = item.RelativePath };

            await Assert.ThrowsAsync<System.InvalidOperationException>(() => FileRelocation.MoveAsync(
                remote, Config(), new UserIdentity { Email = "a@x" }, f, "MEF27/10_CH_Chassis/02_Subassemblies", CancellationToken.None));
            Assert.Equal("MEF27/10_CH_Chassis/01_Parts/pim.SLDPRT", (await remote.GetFileItemAsync(item.FileId, CancellationToken.None))!.RelativePath);
        }

        [Fact]
        public async Task Description_IsStoredOnDriveAndLocally_AndCleaned()
        {
            var remote = new FakeRemoteStore();
            var item = await remote.CreateOrUpdateFileByPathAsync("MEF27/10_CH_Chassis/01_Parts/pim.SLDPRT",
                new MemoryStream(new byte[] { 1 }), WorkflowState.Calismada, "00", 1, "a@x", CancellationToken.None);
            var dbPath = Path.Combine(Path.GetTempPath(), "pdm-desc-" + System.Guid.NewGuid().ToString("N") + ".db");
            var db = new LocalStateDb(dbPath);
            db.UpsertFile(new VaultFile { FileId = item.FileId, RelativePath = item.RelativePath, Version = 1 });

            var vf = await FileDescriptions.SetAsync(remote, db, new UserIdentity { Email = "a@x" }, item.RelativePath,
                "  Ön süspansiyon pimi\r\nØ8 h7  ", CancellationToken.None);

            Assert.Equal("Ön süspansiyon pimi\nØ8 h7", vf.Description);
            Assert.Equal(vf.Description, db.GetByRelativePath(item.RelativePath)!.Description);
            Assert.Equal(vf.Description, (await remote.GetFileItemAsync(item.FileId, CancellationToken.None))!.Description);
            Assert.Single(await remote.GetHistoryAsync(item.FileId, CancellationToken.None), h => h.EventType == FileDescriptions.HistoryEvent);

            // Aynı metin: Drive'a tekrar yazılmaz, geçmiş kaydı eklenmez.
            await FileDescriptions.SetAsync(remote, db, new UserIdentity { Email = "a@x" }, item.RelativePath, "Ön süspansiyon pimi\nØ8 h7", CancellationToken.None);
            Assert.Single(await remote.GetHistoryAsync(item.FileId, CancellationToken.None), h => h.EventType == FileDescriptions.HistoryEvent);
        }
    }
}
