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
    public class BranchServiceTests : IDisposable
    {
        private readonly string _dir = Path.Combine(Path.GetTempPath(), "PdmBridgeBranch_" + Guid.NewGuid().ToString("N"));
        private readonly FakeRemoteStore _store = new FakeRemoteStore();
        private readonly LocalStateDb _db;
        private readonly VaultConfig _cfg = VaultConfig.CreateDefault("FS2026");
        private readonly UserIdentity _me = new UserIdentity { Email = "designer@gmail.com", DisplayName = "Tasarımcı" };
        private readonly LockService _locks;
        private readonly CheckInService _checkIn;
        private readonly BranchService _branch;
        private const string Rel = "FS2026/Chassis/Parts/pim.sldprt";

        public BranchServiceTests()
        {
            Directory.CreateDirectory(_dir);
            _db = new LocalStateDb(Path.Combine(_dir, "state.db"));
            var archive = new VersionArchive(_store, new VaultPathResolver(_cfg));
            _locks = new LockService(_store, _db, _dir, _me, TimeSpan.Zero);
            _checkIn = new CheckInService(_store, _db, archive, _dir, _me, _cfg);
            _branch = new BranchService(_store, _db, archive, _checkIn, _locks, _dir, () => _me, () => _cfg);
        }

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

        private string Full(string rel) => Path.Combine(_dir, rel.Replace('/', Path.DirectorySeparatorChar));

        /// <summary>pim: v1 "A", v2 "B", v3 "C".</summary>
        private async Task<string> ThreeVersionsAsync()
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Full(Rel))!);
            File.WriteAllText(Full(Rel), "A");
            Assert.True((await _checkIn.CheckInAsync(Rel, "v1", null, CancellationToken.None)).IsSuccess);
            foreach (var content in new[] { "B", "C" })
            {
                Assert.True((await _locks.TryAcquireAsync(_db.GetByRelativePath(Rel)!, CancellationToken.None)).IsSuccess);
                File.WriteAllText(Full(Rel), content);
                Assert.True((await _checkIn.CheckInAsync(Rel, content, null, CancellationToken.None)).IsSuccess);
            }
            return _db.GetByRelativePath(Rel)!.FileId;
        }

        [Fact]
        public async Task Continue_RestoresOldContentAsNewVersion_RecordsBranch_AndKeepsCheckOut()
        {
            var id = await ThreeVersionsAsync();

            var res = await _branch.ContinueFromVersionAsync(Rel, 1, "geri dönüş", "v1 daha iyiydi", CancellationToken.None);

            Assert.True(res.Success, res.Message);
            Assert.Equal(4, res.File!.Version);
            Assert.Equal("A", File.ReadAllText(Full(Rel)));                 // içerik v1'e döndü
            Assert.Equal(4, (await _store.GetFileItemAsync(id, CancellationToken.None))!.Version);

            var hist = await _store.GetHistoryAsync(id, CancellationToken.None);
            var v4 = hist.Single(h => h.EventType == "CheckIn" && h.Version == 4);
            Assert.Equal(1, v4.BasedOnVersion);
            Assert.Equal("geri dönüş", v4.BranchLabel);
            Assert.Contains("v1'ten devam edildi", v4.Comment);

            var lockOwner = Assert.Single(await _store.ListLocksAsync(id, CancellationToken.None));
            Assert.Equal(_me.Email, lockOwner.OwnerEmail);                 // dosya hâlâ bende check-out
            Assert.False(new FileInfo(Full(Rel)).IsReadOnly);
        }

        [Fact]
        public async Task Continue_IsRejected_ForCurrentVersion_AndWhenSomeoneElseHoldsTheLock()
        {
            var id = await ThreeVersionsAsync();

            Assert.False((await _branch.ContinueFromVersionAsync(Rel, 3, null, null, CancellationToken.None)).Success);

            await _store.CreateLockAsync(id, Rel, new UserIdentity { Email = "other@team.com", DisplayName = "Diğer" }, CancellationToken.None);
            var locked = await _branch.ContinueFromVersionAsync(Rel, 1, null, null, CancellationToken.None);
            Assert.False(locked.Success);
            Assert.Contains("Diğer", locked.Message);
            Assert.Equal("C", File.ReadAllText(Full(Rel)));                 // hiçbir şey değişmedi
        }

        [Fact]
        public async Task Fork_CreatesNewFileFromOldVersion_AndLinksBothHistories()
        {
            var srcId = await ThreeVersionsAsync();
            const string target = "FS2026/Chassis/Parts/pim_B.sldprt";

            var res = await _branch.ForkToNewFileAsync(Rel, 2, target, "paralel deneme", CancellationToken.None);

            Assert.True(res.Success, res.Message);
            Assert.Equal("B", File.ReadAllText(Full(target)));
            Assert.Equal("C", File.ReadAllText(Full(Rel)));                 // kaynak dosyaya dokunulmadı
            var newId = res.File!.FileId;
            Assert.Equal(1, res.File.Version);

            var first = Assert.Single(await _store.GetHistoryAsync(newId, CancellationToken.None), h => h.EventType == "CheckIn");
            Assert.Equal((srcId, Rel, 2), (first.RelatedFileId, first.RelatedPath, first.RelatedVersion));
            var fork = Assert.Single(await _store.GetHistoryAsync(srcId, CancellationToken.None), h => h.EventType == "Fork");
            Assert.Equal((newId, target, 2), (fork.RelatedFileId, fork.RelatedPath, fork.Version));
            Assert.Equal(_me.Email, Assert.Single(await _store.ListLocksAsync(newId, CancellationToken.None)).OwnerEmail);

            // Aynı ad ikinci kez kullanılamaz (SOLIDWORKS aynı adlı dosyaları birlikte açamaz).
            var again = await _branch.ForkToNewFileAsync(Rel, 1, "FS2026/Suspension/Parts/pim_B.sldprt", null, CancellationToken.None);
            Assert.False(again.Success);
        }

        private const string Asm = "FS2026/Chassis/sasi.sldasm";

        private async Task CheckInNewContentAsync(string rel, string content, params string[] refs)
        {
            var existing = _db.GetByRelativePath(rel);
            if (existing != null)
                Assert.True((await _locks.TryAcquireAsync(existing, CancellationToken.None)).IsSuccess);
            Directory.CreateDirectory(Path.GetDirectoryName(Full(rel))!);
            if (File.Exists(Full(rel)))
                File.SetAttributes(Full(rel), FileAttributes.Normal);
            File.WriteAllText(Full(rel), content);
            var res = await _checkIn.CheckInAsync(rel, content, refs.Length > 0 ? refs : null, CancellationToken.None);
            Assert.True(res.IsSuccess, res.Message);
        }

        /// <summary>Montaj v1 (X) pim v1'i (A) kullanıyordu; sonra pim v3'e (C), montaj v2'ye (Y) ilerledi.</summary>
        private async Task<(string AsmId, string PimId)> AssemblyHistoryAsync()
        {
            await CheckInNewContentAsync(Rel, "A");
            await CheckInNewContentAsync(Asm, "X", Rel);
            await CheckInNewContentAsync(Rel, "B");
            await CheckInNewContentAsync(Rel, "C");
            await CheckInNewContentAsync(Asm, "Y", Rel);
            return (_db.GetByRelativePath(Asm)!.FileId, _db.GetByRelativePath(Rel)!.FileId);
        }

        [Fact]
        public async Task ContinueAssembly_WithChildren_RevertsPartsToThatDatesVersions_BeforeTheAssembly()
        {
            var (asmId, pimId) = await AssemblyHistoryAsync();

            var plan = await _branch.PlanChildRevertAsync(Asm, 1, CancellationToken.None);
            var item = Assert.Single(plan);
            Assert.Equal((ChildRevertAction.Revert, 1, 3), (item.Action, item.RecordedVersion, item.CurrentVersion));

            var res = await _branch.ContinueAssemblyWithChildrenAsync(Asm, 1, "eski şasi", null, CancellationToken.None);

            Assert.True(res.Success, res.Message);
            Assert.Equal("X", File.ReadAllText(Full(Asm)));
            Assert.Equal("A", File.ReadAllText(Full(Rel)));
            Assert.Single(res.ChildResults);
            Assert.Equal(4, _db.GetByRelativePath(Rel)!.Version);
            Assert.Equal(3, _db.GetByRelativePath(Asm)!.Version);

            // Montajın yeni listesi parçanın yeni sürümünü gösteriyor: montaj "güncellenmeli" olmaz.
            var latest = await _store.GetReferenceManifestAsync(asmId, null, CancellationToken.None);
            Assert.Equal(4, Assert.Single(latest!.Dependencies).Version);

            var pimV4 = (await _store.GetHistoryAsync(pimId, CancellationToken.None)).Single(h => h.EventType == "CheckIn" && h.Version == 4);
            Assert.Equal(1, pimV4.BasedOnVersion);
            Assert.Contains("sasi.sldasm v1 ile birlikte", pimV4.Comment);
            // Parçanın geçmişi, dalın hangi montaj sürümünden (ve o sürümün tarihinden) geldiğini biliyor.
            Assert.Equal(HistoryEntry.RelatedKindAssemblyBranch, pimV4.RelatedKind);
            Assert.Equal((asmId, Asm, 1), (pimV4.RelatedFileId, pimV4.RelatedPath, pimV4.RelatedVersion));
            var asmV1 = (await _store.GetHistoryAsync(asmId, CancellationToken.None)).Single(h => h.EventType == "CheckIn" && h.Version == 1);
            Assert.Equal(asmV1.TimestampUtc, pimV4.RelatedVersionTimeUtc);
            // Montajın kendi yeni sürümü bu bağlantıyı taşımaz (montaj dosyası türetilmedi).
            var asmV3 = (await _store.GetHistoryAsync(asmId, CancellationToken.None)).Single(h => h.EventType == "CheckIn" && h.Version == 3);
            Assert.Equal(string.Empty, asmV3.RelatedKind);
            Assert.Equal(_me.Email, Assert.Single(await _store.ListLocksAsync(pimId, CancellationToken.None)).OwnerEmail);
            Assert.Equal(_me.Email, Assert.Single(await _store.ListLocksAsync(asmId, CancellationToken.None)).OwnerEmail);
        }

        [Fact]
        public async Task AssemblyVersionWithoutOwnList_UsesPartVersionsFromThatDate_NotTodaysList()
        {
            // Montaj v1 listeyle (pim v1). pim v2. Montaj v2 listesiz (ör. Kasa Gezgini'nden). pim v3, montaj v3 listeyle (pim v3).
            await CheckInNewContentAsync(Rel, "A");
            await Task.Delay(30);
            await CheckInNewContentAsync(Asm, "X", Rel);
            await Task.Delay(30);
            await CheckInNewContentAsync(Rel, "B");
            await Task.Delay(30);
            await CheckInNewContentAsync(Asm, "Y");
            await Task.Delay(30);
            await CheckInNewContentAsync(Rel, "C");
            await Task.Delay(30);
            await CheckInNewContentAsync(Asm, "Z", Rel);
            var asmId = _db.GetByRelativePath(Asm)!.FileId;

            var v1 = await HistoricalReferences.AtVersionAsync(_store, asmId, 1, CancellationToken.None);
            Assert.False(v1!.ByDate);
            Assert.Equal(1, Assert.Single(v1.Manifest.Dependencies).Version);

            // Depo v2 için bugünkü listeyi (pim v3) döndürürdü; doğrusu o tarihteki pim v2.
            var v2 = await HistoricalReferences.AtVersionAsync(_store, asmId, 2, CancellationToken.None);
            Assert.True(v2!.ByDate);
            Assert.Equal(2, v2.Manifest.ParentVersion);
            Assert.Equal(2, Assert.Single(v2.Manifest.Dependencies).Version);

            var item = Assert.Single(await _branch.PlanChildRevertAsync(Asm, 2, CancellationToken.None));
            Assert.Equal((ChildRevertAction.Revert, 2, 3, true), (item.Action, item.RecordedVersion, item.CurrentVersion, item.ByDate));
        }

        [Fact]
        public async Task ContinueAssembly_WithChildren_ChangesNothing_WhenAPartIsCheckedOutBySomeoneElse()
        {
            var (_, pimId) = await AssemblyHistoryAsync();
            await _store.CreateLockAsync(pimId, Rel, new UserIdentity { Email = "other@team.com", DisplayName = "Diğer" }, CancellationToken.None);
            var vf = _db.GetByRelativePath(Rel)!;
            vf.LockOwnerEmail = "other@team.com";
            vf.LockOwnerDisplayName = "Diğer";
            _db.UpsertFile(vf);

            Assert.Equal(ChildRevertAction.Blocked, Assert.Single(await _branch.PlanChildRevertAsync(Asm, 1, CancellationToken.None)).Action);
            var res = await _branch.ContinueAssemblyWithChildrenAsync(Asm, 1, null, null, CancellationToken.None);

            Assert.False(res.Success);
            Assert.Contains("Diğer", res.Message);
            Assert.Equal("Y", File.ReadAllText(Full(Asm)));
            Assert.Equal("C", File.ReadAllText(Full(Rel)));
            Assert.Equal(2, _db.GetByRelativePath(Asm)!.Version);
            Assert.Equal(3, _db.GetByRelativePath(Rel)!.Version);
        }
    }
}
