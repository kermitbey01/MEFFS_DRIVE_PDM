using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using PdmBridge.Core.Models;
using PdmBridge.Core.State;
using PdmBridge.Core.Vault;
using Xunit;

namespace PdmBridge.Core.Tests
{
    public class ConflictServiceTests : IDisposable
    {
        private readonly string _dir = Path.Combine(Path.GetTempPath(), "PdmBridgeConflict_" + Guid.NewGuid().ToString("N"));
        private readonly FakeRemoteStore _store = new FakeRemoteStore();
        private readonly LocalStateDb _db;
        private readonly VaultConfig _cfg = VaultConfig.CreateDefault("FS2026");
        private readonly UserIdentity _me = new UserIdentity { Email = "me@team.com", DisplayName = "Ben" };
        private readonly LockService _locks;
        private readonly ConflictService _conflicts;
        private const string Rel = "FS2026/Chassis/Parts/pim.sldprt";

        public ConflictServiceTests()
        {
            Directory.CreateDirectory(_dir);
            _db = new LocalStateDb(Path.Combine(_dir, "state.db"));
            var archive = new VersionArchive(_store, new VaultPathResolver(_cfg));
            _locks = new LockService(_store, _db, _dir, _me, TimeSpan.Zero);
            var checkIn = new CheckInService(_store, _db, archive, _dir, _me, _cfg);
            _conflicts = new ConflictService(_store, _db, checkIn, _locks, _dir, () => _me);

            Directory.CreateDirectory(Path.GetDirectoryName(Full)!);
            File.WriteAllText(Full, "A");
            Assert.True(checkIn.CheckInAsync(Rel, "v1", null, CancellationToken.None).GetAwaiter().GetResult().IsSuccess);
        }

        private string Full => Path.Combine(_dir, Rel.Replace('/', Path.DirectorySeparatorChar));
        private string FileId => _db.GetByRelativePath(Rel)!.FileId;

        public void Dispose()
        {
            _db.Dispose();
            try
            {
                foreach (var f in Directory.EnumerateFiles(_dir, "*", SearchOption.AllDirectories))
                    File.SetAttributes(f, FileAttributes.Normal);
                Directory.Delete(_dir, true);
            }
            catch (IOException) { }
        }

        /// <summary>Başkası Drive'a v2 ("B") yükledi; bizim bilgisayarda ise kesinti sırasında "C" yapılmış.</summary>
        private async Task MakeConflictAsync()
        {
            using (var ms = new MemoryStream(Encoding.UTF8.GetBytes("B")))
                await _store.UploadNewRevisionAsync(FileId, ms, WorkflowState.Calismada, "00", 2, "ali@team.com", CancellationToken.None);
            File.SetAttributes(Full, FileAttributes.Normal);
            File.WriteAllText(Full, "C");
            Assert.True(_conflicts.Register(Rel, "test"));
        }

        [Fact]
        public async Task UseLocal_UploadsTheComputersVersionOnTopOfTheVault_AndKeepsTheVaultVersionInHistory()
        {
            await MakeConflictAsync();
            var info = await _conflicts.DescribeAsync(Rel, CancellationToken.None);
            Assert.True(info.CanUseLocal, info.UseLocalBlockedReason);
            Assert.Equal(2, info.RemoteVersion);

            var res = await _conflicts.UseLocalAsync(Rel, CancellationToken.None);

            Assert.True(res.Success, res.Message);
            Assert.False(_conflicts.IsPending(Rel));
            var item = (await _store.GetFileItemAsync(FileId, CancellationToken.None))!;
            Assert.Equal(3, item.Version);
            using var ms = new MemoryStream();
            await _store.DownloadAsync(FileId, ms, CancellationToken.None);
            Assert.Equal("C", Encoding.UTF8.GetString(ms.ToArray()));
            Assert.Empty(await _store.ListLocksAsync(FileId, CancellationToken.None)); // check-in kilidi bıraktı
        }

        [Fact]
        public async Task KeepRemote_DownloadsTheVaultVersion_AndSavesTheComputersVersionAsAConflictCopy()
        {
            await MakeConflictAsync();

            var res = await _conflicts.KeepRemoteAsync(Rel, CancellationToken.None);

            Assert.True(res.Success, res.Message);
            Assert.Equal("B", File.ReadAllText(Full));
            var backup = Assert.Single(Directory.GetFiles(Path.GetDirectoryName(Full)!, "pim.conflict-*"));
            Assert.Equal("C", File.ReadAllText(backup));
            Assert.Equal(2, _db.GetByRelativePath(Rel)!.Version);
            Assert.False(_conflicts.IsPending(Rel));
        }

        [Fact]
        public async Task UseLocal_IsBlocked_WhenSomeoneElseHasTheFileCheckedOut()
        {
            await MakeConflictAsync();
            await _store.CreateLockAsync(FileId, Rel, new UserIdentity { Email = "ali@team.com", DisplayName = "Ali" }, CancellationToken.None);

            var info = await _conflicts.DescribeAsync(Rel, CancellationToken.None);
            Assert.False(info.CanUseLocal);
            Assert.Contains("Ali", info.UseLocalBlockedReason);
            Assert.False((await _conflicts.UseLocalAsync(Rel, CancellationToken.None)).Success);
            Assert.True(_conflicts.IsPending(Rel));
            Assert.Equal("C", File.ReadAllText(Full)); // hiçbir şey ezilmedi
        }
    }
}
