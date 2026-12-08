using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using PdmBridge.Core.Models;
using PdmBridge.Core.State;
using PdmBridge.Core.Sync;
using PdmBridge.Core.Vault;
using Xunit;

namespace PdmBridge.Core.Tests
{
    /// <summary>Yayın öncesi gözden geçirmede bulunan veri kaybı / güvenilirlik hatalarının regresyon testleri.</summary>
    public sealed class ReliabilityRegressionTests
    {
        private const string Rel = "FS2026/10_CH_Chassis/Parts/pim.sldprt";
        private static readonly UserIdentity Me = new UserIdentity { Email = "me@team.com", DisplayName = "Ben" };

        private static RemoteItem Remote(string md5, string rev = "rev-1") => new RemoteItem
        {
            FileId = "f1",
            Name = "pim.sldprt",
            RelativePath = Rel,
            HeadRevisionId = rev,
            Md5Checksum = md5,
            State = WorkflowState.Calismada,
            Revision = "00",
            Version = 1
        };

        private static IReadOnlyList<SyncAction> Plan(RemoteItem remote, LocalDiskFile local, IReadOnlyList<VaultFile> db,
            IReadOnlyList<LockRecord>? locks = null) =>
            SyncPlanner.Plan(new[] { remote }, locks ?? Array.Empty<LockRecord>(), new[] { local }, db, Me,
                new VaultPathResolver(VaultConfig.CreateDefault("FS2026")));

        [Fact]
        public void Planner_NoLocalRecord_DifferentContent_IsConflict_NotSilentOverwrite()
        {
            // state.db silinmiş / yeniden kurulum: yerelde farklı içerik var. Eskiden Drive'daki sessizce üzerine yazılıyordu.
            var actions = Plan(Remote("md5-remote"), new LocalDiskFile { RelativePath = Rel, Md5 = "md5-local" },
                Array.Empty<VaultFile>());
            Assert.Equal(SyncActionType.Conflict, actions.Single().Type);
        }

        [Fact]
        public void Planner_LocalOnlyRecord_SamePathOnDrive_DifferentContent_IsConflict()
        {
            // Başka biri aynı yola aynı adla dosya eklemiş; benim kaydım hâlâ "yerel" (FileId boş).
            var db = new[] { new VaultFile { FileId = string.Empty, RelativePath = Rel, Md5 = "md5-local", Status = LocalSyncStatus.LocalOnly } };
            var actions = Plan(Remote("md5-remote"), new LocalDiskFile { RelativePath = Rel, Md5 = "md5-local" }, db);
            Assert.Equal(SyncActionType.Conflict, actions.Single().Type);
        }

        [Fact]
        public void Planner_NoLocalRecord_SameContent_IsAdoptedWithoutDownload()
        {
            var actions = Plan(Remote("md5-same"), new LocalDiskFile { RelativePath = Rel, Md5 = "md5-same", IsReadOnly = true },
                Array.Empty<VaultFile>());
            var a = actions.Single();
            Assert.NotEqual(SyncActionType.Download, a.Type);
            Assert.NotEqual(SyncActionType.Conflict, a.Type);
            Assert.Equal("f1", a.UpdatedVaultFile.FileId);
            Assert.Equal("rev-1", a.UpdatedVaultFile.BaseRevisionId);
        }

        [Fact]
        public void Planner_CheckedOutAndEdited_KeepsBaseMd5_SoEditsStayVisible()
        {
            var db = new[]
            {
                new VaultFile
                {
                    FileId = "f1", RelativePath = Rel, BaseRevisionId = "rev-1", Md5 = "md5-base",
                    LocalMtimeTicks = 111, Size = 10, LockId = "L1", LockOwnerEmail = Me.Email, Status = LocalSyncStatus.CheckedOutByMe
                }
            };
            var myLock = new LockRecord { LockId = "L1", FileId = "f1", OwnerEmail = Me.Email, CreatedTimeUtc = DateTime.UtcNow };
            var local = new LocalDiskFile { RelativePath = Rel, Md5 = "md5-edited", LastWriteTicks = 222, Size = 12 };

            var a = Plan(Remote("md5-base"), local, db, new[] { myLock }).Single();
            Assert.Equal(LocalSyncStatus.CheckedOutByMe, a.UpdatedVaultFile.Status);
            Assert.Equal("md5-base", a.UpdatedVaultFile.Md5);
            Assert.Equal(111, a.UpdatedVaultFile.LocalMtimeTicks);

            // Kilit check-in/undo olmadan düşerse (ör. yönetici kaldırdı) değişiklik kaybolmaz: çakışma olarak görünür.
            var after = Plan(Remote("md5-base"), local, new[] { a.UpdatedVaultFile }).Single();
            Assert.Equal(SyncActionType.Conflict, after.Type);
        }

        [Fact]
        public async Task CheckIn_FirstUpload_WhenPathAlreadyInVault_DoesNotOverwriteOthersFile()
        {
            var store = new FakeRemoteStore();
            var cfg = VaultConfig.CreateDefault("FS2026");
            var tempDir = NewTempDir();
            try
            {
                // Başka bir kullanıcı aynı yola dosya eklemiş.
                var theirs = await store.CreateOrUpdateFileByPathAsync(Rel, new MemoryStream(Encoding.UTF8.GetBytes("onlarin")),
                    WorkflowState.Calismada, "00", 1, "other@team.com", CancellationToken.None);

                using var db = new LocalStateDb(Path.Combine(tempDir, "state.db"));
                var checkIn = new CheckInService(store, db, new VersionArchive(store, new VaultPathResolver(cfg)), tempDir, Me, cfg);
                var full = Path.Combine(tempDir, Rel.Replace('/', Path.DirectorySeparatorChar));
                Directory.CreateDirectory(Path.GetDirectoryName(full)!);
                File.WriteAllText(full, "benim");

                var res = await checkIn.CheckInAsync(Rel, "ilk", null, CancellationToken.None);

                Assert.False(res.IsSuccess);
                Assert.Equal(CheckInOutcome.AlreadyExistsInVault, res.Outcome);
                Assert.True(File.Exists(res.ConflictBackupPath));
                var after = await store.GetFileItemAsync(theirs.FileId, CancellationToken.None);
                Assert.Equal(theirs.Md5Checksum, after!.Md5Checksum);
                Assert.Equal(1, after.Version);
                Assert.Equal("other@team.com", after.LastCheckInBy);
            }
            finally
            {
                DeleteTempDir(tempDir);
            }
        }

        [Fact]
        public async Task UndoCheckOut_FileOpenElsewhere_KeepsLock_AndDoesNotPretendSynced()
        {
            var store = new FakeRemoteStore();
            var cfg = VaultConfig.CreateDefault("FS2026");
            var tempDir = NewTempDir();
            try
            {
                using var db = new LocalStateDb(Path.Combine(tempDir, "state.db"));
                var checkIn = new CheckInService(store, db, new VersionArchive(store, new VaultPathResolver(cfg)), tempDir, Me, cfg);
                var lockSvc = new LockService(store, db, tempDir, Me, TimeSpan.Zero);
                var full = Path.Combine(tempDir, Rel.Replace('/', Path.DirectorySeparatorChar));
                Directory.CreateDirectory(Path.GetDirectoryName(full)!);
                File.WriteAllText(full, "v1");
                Assert.True((await checkIn.CheckInAsync(Rel, "v1", null, CancellationToken.None)).IsSuccess);
                Assert.True((await lockSvc.TryAcquireAsync(db.GetByRelativePath(Rel)!, CancellationToken.None)).IsSuccess);
                File.WriteAllText(full, "duzenlendi");
                var fileId = db.GetByRelativePath(Rel)!.FileId;

                // SOLIDWORKS gibi: okumaya izin verir, silmeye vermez.
                using (new FileStream(full, FileMode.Open, FileAccess.Read, FileShare.Read))
                {
                    await Assert.ThrowsAsync<IOException>(() => lockSvc.UndoCheckOutAsync(Rel, CancellationToken.None));
                }

                Assert.Single(await store.ListLocksAsync(fileId, CancellationToken.None));
                Assert.Equal("duzenlendi", File.ReadAllText(full));
                Assert.False(File.Exists(full + ".pdmtemp"));

                // Dosya kapanınca tekrar denenebilir.
                var undo = await lockSvc.UndoCheckOutAsync(Rel, CancellationToken.None);
                Assert.NotNull(undo.ConflictBackupPath);
                Assert.Empty(await store.ListLocksAsync(fileId, CancellationToken.None));
                Assert.Equal("v1", File.ReadAllText(full));
            }
            finally
            {
                DeleteTempDir(tempDir);
            }
        }

        [Fact]
        public async Task FullSync_OneFileOpenElsewhere_DoesNotFailWholeSync()
        {
            var store = new FakeRemoteStore();
            var cfg = VaultConfig.CreateDefault("FS2026");
            const string relA = "FS2026/10_CH_Chassis/Parts/a.sldprt";
            const string relB = "FS2026/10_CH_Chassis/Parts/b.sldprt";
            var a = await store.CreateOrUpdateFileByPathAsync(relA, new MemoryStream(Encoding.UTF8.GetBytes("a1")),
                WorkflowState.Calismada, "00", 1, "other@team.com", CancellationToken.None);
            var b = await store.CreateOrUpdateFileByPathAsync(relB, new MemoryStream(Encoding.UTF8.GetBytes("b1")),
                WorkflowState.Calismada, "00", 1, "other@team.com", CancellationToken.None);

            var tempDir = NewTempDir();
            try
            {
                using var db = new LocalStateDb(Path.Combine(tempDir, "state.db"));
                using var engine = new SyncEngine(store, db, tempDir, Me, cfg);
                var first = await engine.RunFullSyncAsync(CancellationToken.None);
                Assert.False(first.IsOffline);
                Assert.Equal(2, first.DownloadedCount);

                // Drive'da ikisi de güncellendi; A SOLIDWORKS'te açık.
                await store.UploadNewRevisionAsync(a.FileId, new MemoryStream(Encoding.UTF8.GetBytes("a2")), WorkflowState.Calismada, "00", 2, "other@team.com", CancellationToken.None);
                await store.UploadNewRevisionAsync(b.FileId, new MemoryStream(Encoding.UTF8.GetBytes("b2")), WorkflowState.Calismada, "00", 2, "other@team.com", CancellationToken.None);
                var fullA = Path.Combine(tempDir, relA.Replace('/', Path.DirectorySeparatorChar));
                var fullB = Path.Combine(tempDir, relB.Replace('/', Path.DirectorySeparatorChar));

                SyncSummary second;
                using (new FileStream(fullA, FileMode.Open, FileAccess.Read, FileShare.Read))
                {
                    second = await engine.RunFullSyncAsync(CancellationToken.None);
                }

                Assert.False(second.IsOffline);
                Assert.Equal(1, second.DownloadedCount);
                Assert.Equal("b2", File.ReadAllText(fullB));
                Assert.Equal("a1", File.ReadAllText(fullA));
                Assert.False(File.Exists(fullA + ".pdmtemp"));

                // Kapandıktan sonraki senkronda A da güncellenir.
                var third = await engine.RunFullSyncAsync(CancellationToken.None);
                Assert.False(third.IsOffline);
                Assert.Equal("a2", File.ReadAllText(fullA));
            }
            finally
            {
                DeleteTempDir(tempDir);
            }
        }

        [Fact]
        public async Task GetLatest_OnEditedCheckedOutFile_BacksUpLocalEdits()
        {
            var store = new FakeRemoteStore();
            var cfg = VaultConfig.CreateDefault("FS2026");
            var tempDir = NewTempDir();
            try
            {
                using var db = new LocalStateDb(Path.Combine(tempDir, "state.db"));
                var checkIn = new CheckInService(store, db, new VersionArchive(store, new VaultPathResolver(cfg)), tempDir, Me, cfg);
                var lockSvc = new LockService(store, db, tempDir, Me, TimeSpan.Zero);
                using var engine = new SyncEngine(store, db, tempDir, Me, cfg);
                var full = Path.Combine(tempDir, Rel.Replace('/', Path.DirectorySeparatorChar));
                Directory.CreateDirectory(Path.GetDirectoryName(full)!);
                File.WriteAllText(full, "v1");
                Assert.True((await checkIn.CheckInAsync(Rel, "v1", null, CancellationToken.None)).IsSuccess);
                Assert.True((await lockSvc.TryAcquireAsync(db.GetByRelativePath(Rel)!, CancellationToken.None)).IsSuccess);
                File.WriteAllText(full, "kaydedilmemis-is");

                await engine.GetLatestForFileAsync(Rel, CancellationToken.None);

                Assert.Equal("v1", File.ReadAllText(full));
                var backups = Directory.GetFiles(Path.GetDirectoryName(full)!, "pim.conflict-*");
                Assert.Single(backups);
                Assert.Equal("kaydedilmemis-is", File.ReadAllText(backups[0]));
            }
            finally
            {
                DeleteTempDir(tempDir);
            }
        }

        [Fact]
        public async Task FullSync_FileMovedOnDrive_IsMovedLocally_WithoutRedownload()
        {
            var store = new FakeRemoteStore();
            var cfg = VaultConfig.CreateDefault("FS2026");
            var item = await store.CreateOrUpdateFileByPathAsync(Rel, new MemoryStream(Encoding.UTF8.GetBytes("pim")),
                WorkflowState.Calismada, "00", 1, "other@team.com", CancellationToken.None);
            var tempDir = NewTempDir();
            try
            {
                using var db = new LocalStateDb(Path.Combine(tempDir, "state.db"));
                using var engine = new SyncEngine(store, db, tempDir, Me, cfg);
                await engine.RunFullSyncAsync(CancellationToken.None);
                int downloadsBefore = store.DownloadCallCount;

                await store.MoveItemToFolderAsync(item.FileId, "FS2026/10_CH_Chassis/Subassemblies", CancellationToken.None);
                var sum = await engine.RunFullSyncAsync(CancellationToken.None);

                const string newRel = "FS2026/10_CH_Chassis/Subassemblies/pim.sldprt";
                var newFull = Path.Combine(tempDir, newRel.Replace('/', Path.DirectorySeparatorChar));
                Assert.False(sum.IsOffline);
                Assert.Equal(downloadsBefore, store.DownloadCallCount);
                Assert.Equal("pim", File.ReadAllText(newFull));
                Assert.True(new FileInfo(newFull).IsReadOnly);
                Assert.False(File.Exists(Path.Combine(tempDir, Rel.Replace('/', Path.DirectorySeparatorChar))));
                Assert.Equal(newRel, db.GetByFileId(item.FileId)!.RelativePath);
                Assert.Null(db.GetByRelativePath(Rel));
            }
            finally
            {
                DeleteTempDir(tempDir);
            }
        }

        [Fact]
        public async Task CheckIn_VersionArchive_IsServerSideCopy_WithUploadedContent()
        {
            var store = new FakeRemoteStore();
            var cfg = VaultConfig.CreateDefault("FS2026");
            var tempDir = NewTempDir();
            try
            {
                using var db = new LocalStateDb(Path.Combine(tempDir, "state.db"));
                var checkIn = new CheckInService(store, db, new VersionArchive(store, new VaultPathResolver(cfg)), tempDir, Me, cfg);
                var full = Path.Combine(tempDir, Rel.Replace('/', Path.DirectorySeparatorChar));
                Directory.CreateDirectory(Path.GetDirectoryName(full)!);
                File.WriteAllText(full, "v1-icerik");

                var res = await checkIn.CheckInAsync(Rel, "v1", null, CancellationToken.None);

                Assert.True(res.IsSuccess);
                Assert.Equal(1, store.CopyCallCount);
                var archivePath = new VaultPathResolver(cfg).GetVersionArchiveFilePath(Rel, 1, "00");
                var archive = await store.GetFileByRelativePathAsync(archivePath, CancellationToken.None);
                Assert.NotNull(archive);
                using var ms = new MemoryStream();
                await store.DownloadAsync(archive!.FileId, ms, CancellationToken.None);
                Assert.Equal("v1-icerik", Encoding.UTF8.GetString(ms.ToArray()));
                var history = await store.GetHistoryAsync(res.UpdatedFile!.FileId, CancellationToken.None);
                Assert.Equal(archive.FileId, history.Single(h => h.EventType == "CheckIn").VersionArchiveFileId);
            }
            finally
            {
                DeleteTempDir(tempDir);
            }
        }

        [Fact]
        public async Task CheckIn_AfterVersionLoweredByAdmin_DoesNotOverwriteExistingArchive()
        {
            var store = new FakeRemoteStore();
            var cfg = VaultConfig.CreateDefault("FS2026");
            var tempDir = NewTempDir();
            try
            {
                using var db = new LocalStateDb(Path.Combine(tempDir, "state.db"));
                var resolver = new VaultPathResolver(cfg);
                var checkIn = new CheckInService(store, db, new VersionArchive(store, resolver), tempDir, Me, cfg);
                var lockSvc = new LockService(store, db, tempDir, Me, TimeSpan.Zero);
                var full = Path.Combine(tempDir, Rel.Replace('/', Path.DirectorySeparatorChar));
                Directory.CreateDirectory(Path.GetDirectoryName(full)!);

                File.WriteAllText(full, "v1");
                Assert.True((await checkIn.CheckInAsync(Rel, "v1", null, CancellationToken.None)).IsSuccess);
                Assert.True((await lockSvc.TryAcquireAsync(db.GetByRelativePath(Rel)!, CancellationToken.None)).IsSuccess);
                File.WriteAllText(full, "v2-ilk");
                Assert.True((await checkIn.CheckInAsync(Rel, "v2", null, CancellationToken.None)).IsSuccess);

                // Yönetici "hata düzeltme" ile sürümü v1'e geri alır; bir sonraki check-in yine v2 olur.
                var vf = db.GetByRelativePath(Rel)!;
                await store.UpdateMetadataAsync(vf.FileId, WorkflowState.Calismada, "00", 1, Me.Email, null, null, CancellationToken.None);
                vf.Version = 1;
                db.UpsertFile(vf);

                Assert.True((await lockSvc.TryAcquireAsync(db.GetByRelativePath(Rel)!, CancellationToken.None)).IsSuccess);
                File.WriteAllText(full, "v2-ikinci");
                var res = await checkIn.CheckInAsync(Rel, "v2 tekrar", null, CancellationToken.None);
                Assert.True(res.IsSuccess);
                Assert.Equal(2, res.UpdatedFile!.Version);

                async Task<string> Read(string path)
                {
                    var item = await store.GetFileByRelativePathAsync(path, CancellationToken.None);
                    Assert.NotNull(item);
                    using var ms = new MemoryStream();
                    await store.DownloadAsync(item!.FileId, ms, CancellationToken.None);
                    return Encoding.UTF8.GetString(ms.ToArray());
                }
                var basePath = resolver.GetVersionArchiveFilePath(Rel, 2, "00");
                Assert.Equal("v2-ilk", await Read(basePath));
                Assert.Equal("v2-ikinci", await Read(VersionArchive.ArchiveSlotPath(basePath, 2)));
            }
            finally
            {
                DeleteTempDir(tempDir);
            }
        }

        private static string NewTempDir()
        {
            var dir = Path.Combine(Path.GetTempPath(), "PdmBridgeReliability_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            return dir;
        }

        private static void DeleteTempDir(string dir)
        {
            try
            {
                foreach (var f in Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories))
                    File.SetAttributes(f, FileAttributes.Normal);
                Directory.Delete(dir, true);
            }
            catch (IOException) { }
        }
    }
}
