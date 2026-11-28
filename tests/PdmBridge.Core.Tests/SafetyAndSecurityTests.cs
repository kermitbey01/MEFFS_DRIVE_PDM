using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Google.Apis.Drive.v3;
using PdmBridge.Core.Models;
using PdmBridge.Core.Remote;
using PdmBridge.Core.State;
using PdmBridge.Core.Sync;
using PdmBridge.Core.Vault;
using Xunit;
using DriveFile = Google.Apis.Drive.v3.Data.File;

namespace PdmBridge.Core.Tests
{
    public sealed class SafetyAndSecurityTests
    {
        private static readonly UserIdentity Me = new UserIdentity { Email = "me@team.com", DisplayName = "Ben" };

        // ---------- SyncPlanner: Drive'da görünmeyen dosyalar ----------

        private static (IReadOnlyList<SyncAction> Actions, SyncAction Target) PlanOrphan(
            LocalDiskFile? local,
            VaultFile db,
            IReadOnlyList<LockRecord>? locks = null,
            bool includeOtherRemoteFile = true)
        {
            var cfg = VaultConfig.CreateDefault("FS2026");
            var remote = new List<RemoteItem>();
            if (includeOtherRemoteFile)
            {
                remote.Add(new RemoteItem
                {
                    FileId = "other",
                    Name = "other.sldprt",
                    RelativePath = "FS2026/Chassis/other.sldprt",
                    HeadRevisionId = "r1",
                    Md5Checksum = "m-other"
                });
            }

            var actions = SyncPlanner.Plan(
                remote,
                locks ?? Array.Empty<LockRecord>(),
                local == null ? new List<LocalDiskFile>() : new List<LocalDiskFile> { local },
                new List<VaultFile> { db },
                Me,
                new VaultPathResolver(cfg));

            return (actions, actions.FirstOrDefault(a => a.RelativePath == db.RelativePath)!);
        }

        private static VaultFile OrphanDb(string md5 = "m1") => new VaultFile
        {
            FileId = "gone",
            RelativePath = "FS2026/Chassis/gone.sldprt",
            BaseRevisionId = "r1",
            Md5 = md5,
            Status = LocalSyncStatus.Synced
        };

        [Fact]
        public void SyncPlanner_RemoteMissing_UnmodifiedLocal_IsMovedToTrash_NotKept()
        {
            var (_, target) = PlanOrphan(
                new LocalDiskFile { RelativePath = "FS2026/Chassis/gone.sldprt", Md5 = "m1" },
                OrphanDb());

            Assert.Equal(SyncActionType.DeleteLocal, target.Type);
        }

        [Fact]
        public void SyncPlanner_RemoteMissing_LocallyModified_IsNeverTouched()
        {
            var (_, target) = PlanOrphan(
                new LocalDiskFile { RelativePath = "FS2026/Chassis/gone.sldprt", Md5 = "m-EDITED" },
                OrphanDb());

            Assert.Equal(SyncActionType.KeepOrphanedLocal, target.Type);
            Assert.Equal(LocalSyncStatus.Conflict, target.UpdatedVaultFile.Status);
        }

        [Fact]
        public void SyncPlanner_RemoteMissing_CheckedOutByMe_IsNeverTouched()
        {
            var db = OrphanDb();
            db.LockOwnerEmail = Me.Email;
            db.Status = LocalSyncStatus.CheckedOutByMe;

            var (_, target) = PlanOrphan(
                new LocalDiskFile { RelativePath = db.RelativePath, Md5 = "m1" },
                db);

            Assert.Equal(SyncActionType.KeepOrphanedLocal, target.Type);
        }

        [Fact]
        public void SyncPlanner_RemoteMissing_ActiveLockOnDriveIsMine_IsNeverTouched()
        {
            var locks = new[] { new LockRecord { LockId = "L1", FileId = "gone", OwnerEmail = "ME@team.com" } };
            var (_, target) = PlanOrphan(
                new LocalDiskFile { RelativePath = "FS2026/Chassis/gone.sldprt", Md5 = "m1" },
                OrphanDb(),
                locks);

            Assert.Equal(SyncActionType.KeepOrphanedLocal, target.Type);
        }

        [Fact]
        public void SyncPlanner_EmptyRemoteListing_DoesNotTouchAnything()
        {
            var (actions, _) = PlanOrphan(
                new LocalDiskFile { RelativePath = "FS2026/Chassis/gone.sldprt", Md5 = "m1" },
                OrphanDb(),
                includeOtherRemoteFile: false);

            Assert.DoesNotContain(actions, a =>
                a.Type == SyncActionType.DeleteLocal || a.Type == SyncActionType.KeepOrphanedLocal);
        }

        [Fact]
        public void VaultPathResolver_IgnoresLocalTrashFolder()
        {
            var resolver = new VaultPathResolver(VaultConfig.CreateDefault("FS2026"));
            Assert.True(resolver.IsIgnored(".pdmtrash/20261127-101010/FS2026/Chassis/a.sldprt"));
            Assert.False(resolver.IsIgnored("FS2026/Chassis/.pdmtrash_not_really.sldprt"));
        }

        // ---------- SyncEngine: .pdmtrash ve poll maliyeti ----------

        private sealed class EngineFixture : IDisposable
        {
            public string Root { get; }
            public string VaultRoot { get; }
            public FakeRemoteStore Store { get; } = new FakeRemoteStore();
            public LocalStateDb Db { get; }
            public SyncEngine Engine { get; }

            public EngineFixture()
            {
                Root = Path.Combine(Path.GetTempPath(), "PdmBridgeSafety_" + Guid.NewGuid().ToString("N"));
                VaultRoot = Path.Combine(Root, "vault");
                Directory.CreateDirectory(VaultRoot);
                Db = new LocalStateDb(Path.Combine(Root, "state.db"));
                Engine = new SyncEngine(Store, Db, VaultRoot, Me, VaultConfig.CreateDefault("FS2026"));
            }

            public async Task<RemoteItem> AddRemoteAsync(string rel, string content)
            {
                using var ms = new MemoryStream(Encoding.UTF8.GetBytes(content));
                return await Store.CreateOrUpdateFileByPathAsync(rel, ms, WorkflowState.Calismada, "00", 1, "x@team.com", CancellationToken.None);
            }

            public string Full(string rel) => Path.Combine(VaultRoot, rel.Replace('/', Path.DirectorySeparatorChar));

            public void Dispose()
            {
                Engine.Dispose();
                Db.Dispose();
                try
                {
                    foreach (var f in Directory.EnumerateFiles(Root, "*", SearchOption.AllDirectories))
                        File.SetAttributes(f, FileAttributes.Normal);
                    Directory.Delete(Root, true);
                }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
        }

        [Fact]
        public async Task SyncEngine_FileDeletedOnDrive_IsMovedToPdmTrash_AndModifiedFileIsKept()
        {
            using var fx = new EngineFixture();
            var keep = await fx.AddRemoteAsync("FS2026/Chassis/keep.sldprt", "keep");
            var gone = await fx.AddRemoteAsync("FS2026/Chassis/gone.sldprt", "gone-v1");
            var edited = await fx.AddRemoteAsync("FS2026/Chassis/edited.sldprt", "edited-v1");

            var first = await fx.Engine.RunFullSyncAsync(CancellationToken.None);
            Assert.False(first.IsOffline, first.ErrorMessage);
            Assert.True(File.Exists(fx.Full("FS2026/Chassis/gone.sldprt")));

            // Kullanıcı edited.sldprt'yi yerelde değiştiriyor
            var editedPath = fx.Full("FS2026/Chassis/edited.sldprt");
            SyncEngine.SetFileReadOnly(editedPath, false);
            File.WriteAllText(editedPath, "MY UNSAVED WORK");

            // Drive'dan iki dosya da silindi
            fx.Store.RemoveItem(gone.FileId);
            fx.Store.RemoveItem(edited.FileId);

            var second = await fx.Engine.RunFullSyncAsync(CancellationToken.None);
            Assert.False(second.IsOffline, second.ErrorMessage);

            // gone.sldprt kalıcı silinmedi, .pdmtrash'e taşındı
            Assert.False(File.Exists(fx.Full("FS2026/Chassis/gone.sldprt")));
            var trashed = Directory.GetFiles(Path.Combine(fx.VaultRoot, ".pdmtrash"), "gone.sldprt", SearchOption.AllDirectories);
            Assert.Single(trashed);
            Assert.Equal("gone-v1", File.ReadAllText(trashed[0]));
            Assert.Null(fx.Db.GetByRelativePath("FS2026/Chassis/gone.sldprt"));

            // edited.sldprt'ye hiç dokunulmadı
            Assert.Equal("MY UNSAVED WORK", File.ReadAllText(editedPath));
            Assert.Equal(LocalSyncStatus.Conflict, fx.Db.GetByRelativePath("FS2026/Chassis/edited.sldprt")!.Status);

            // .pdmtrash içeriği yeni yerel dosya olarak algılanmadı
            Assert.DoesNotContain(fx.Db.GetAllFiles(), f => f.RelativePath.StartsWith(".pdmtrash", StringComparison.OrdinalIgnoreCase));
            Assert.True(File.Exists(fx.Full(keep.RelativePath)));
        }

        [Fact]
        public async Task SyncEngine_Poll_UsesCachedTree_InsteadOfFullListing()
        {
            using var fx = new EngineFixture();
            await fx.AddRemoteAsync("FS2026/Chassis/a.sldprt", "a");

            await fx.Engine.RunFullSyncAsync(CancellationToken.None);
            Assert.Equal(1, fx.Store.ListTreeCallCount);

            for (int i = 0; i < 5; i++)
            {
                var sum = await fx.Engine.PollChangesAsync(CancellationToken.None);
                Assert.False(sum.IsOffline, sum.ErrorMessage);
            }

            Assert.Equal(1, fx.Store.ListTreeCallCount);
        }

        // ---------- Undo Check-out ----------

        [Fact]
        public async Task UndoCheckOut_BacksUpLocalChanges_BeforeRestoringDriveVersion()
        {
            using var fx = new EngineFixture();
            var item = await fx.AddRemoteAsync("FS2026/Chassis/bracket.sldprt", "drive-version");
            var full = fx.Full(item.RelativePath);
            Directory.CreateDirectory(Path.GetDirectoryName(full)!);
            File.WriteAllText(full, "drive-version");

            var vf = new VaultFile
            {
                FileId = item.FileId,
                RelativePath = item.RelativePath,
                BaseRevisionId = item.HeadRevisionId,
                Md5 = item.Md5Checksum
            };
            fx.Db.UpsertFile(vf);

            var lockSvc = new LockService(fx.Store, fx.Db, fx.VaultRoot, Me, TimeSpan.Zero);
            Assert.True((await lockSvc.TryAcquireAsync(vf, CancellationToken.None)).IsSuccess);

            File.WriteAllText(full, "two hours of edits");

            var result = await lockSvc.UndoCheckOutAsync(item.RelativePath, CancellationToken.None);

            Assert.NotNull(result.ConflictBackupPath);
            Assert.Contains(".conflict-", Path.GetFileName(result.ConflictBackupPath));
            Assert.Equal("two hours of edits", File.ReadAllText(result.ConflictBackupPath!));
            Assert.Equal("drive-version", File.ReadAllText(full));
            Assert.True(new FileInfo(full).IsReadOnly);
            Assert.Empty(await fx.Store.ListLocksAsync(item.FileId, CancellationToken.None));
        }

        [Fact]
        public async Task UndoCheckOut_NoLocalChanges_CreatesNoBackup()
        {
            using var fx = new EngineFixture();
            var item = await fx.AddRemoteAsync("FS2026/Chassis/plate.sldprt", "same");
            var full = fx.Full(item.RelativePath);
            Directory.CreateDirectory(Path.GetDirectoryName(full)!);
            File.WriteAllText(full, "same");

            var vf = new VaultFile { FileId = item.FileId, RelativePath = item.RelativePath, BaseRevisionId = item.HeadRevisionId, Md5 = item.Md5Checksum };
            fx.Db.UpsertFile(vf);
            var lockSvc = new LockService(fx.Store, fx.Db, fx.VaultRoot, Me, TimeSpan.Zero);
            await lockSvc.TryAcquireAsync(vf, CancellationToken.None);

            var result = await lockSvc.UndoCheckOutAsync(item.RelativePath, CancellationToken.None);

            Assert.Null(result.ConflictBackupPath);
            Assert.Empty(Directory.GetFiles(Path.GetDirectoryName(full)!, "*.conflict-*"));
        }

        // ---------- Kilit sırası: sunucu zamanı ----------

        [Fact]
        public void LockRecord_UsesServerCreatedTime_NotClientClock()
        {
            var serverTime = new DateTimeOffset(2026, 11, 27, 10, 0, 5, TimeSpan.Zero);
            var f = new DriveFile
            {
                Id = "lock1",
                CreatedTimeDateTimeOffset = serverTime,
                AppProperties = new Dictionary<string, string>
                {
                    ["pdmLockTarget"] = "file1",
                    ["pdmLockEmail"] = "fast-clock@team.com",
                    // İstemci saati 2 saniye ileride/geride olsa da sonuç değişmemeli
                    ["pdmLockUtc"] = "2026-11-27T10:00:03.0000000Z"
                }
            };

            var rec = GoogleDriveStore.MapToLockRecord(f);
            Assert.Equal(serverTime.UtcDateTime, rec.CreatedTimeUtc);
        }

        // ---------- Drive ağaç önbelleği (changes feed) ----------

        private static GoogleDriveStore NewStore() => new GoogleDriveStore(new DriveService(), "ROOT");

        private static DriveFile Folder(string id, string name, string parent) => new DriveFile
        {
            Id = id, Name = name, Parents = new List<string> { parent }, MimeType = "application/vnd.google-apps.folder"
        };

        private static DriveFile FileIn(string id, string name, string parent) => new DriveFile
        {
            Id = id, Name = name, Parents = new List<string> { parent }, Md5Checksum = "m-" + id
        };

        [Fact]
        public async Task TreeCache_AppliesChanges_WithoutRelisting()
        {
            var store = NewStore();
            store.SetSystemFolderIdForTest("locks", "LOCKS");
            var tree = store.ReplaceTree(new[]
            {
                Folder("S", "FS2026", "ROOT"),
                Folder("C", "Chassis", "S"),
                FileIn("a", "a.sldprt", "C"),
                Folder("SYS", ".pdmbridge", "ROOT"),
                Folder("LOCKS", "locks", "SYS")
            });
            Assert.Contains(tree, i => i.RelativePath == "FS2026/Chassis/a.sldprt");

            // Yeni klasör + içindeki dosya aynı partide (sıra karışık), a.sldprt silindi
            var batch = new ChangeBatch();
            store.ApplyChangeSet(
                batch,
                new Dictionary<string, DriveFile>
                {
                    ["b"] = FileIn("b", "b.sldprt", "P"),
                    ["P"] = Folder("P", "Parts", "C")
                },
                new[] { "a" });

            Assert.False(batch.LocksChanged);
            Assert.Contains(batch.ChangedItems, i => i.RelativePath == "FS2026/Chassis/Parts/b.sldprt");
            Assert.Contains("a", batch.RemovedFileIds);

            var cached = await store.GetCachedTreeAsync(CancellationToken.None);
            Assert.Contains(cached, i => i.RelativePath == "FS2026/Chassis/Parts/b.sldprt");
            Assert.DoesNotContain(cached, i => i.FileId == "a");
        }

        [Fact]
        public async Task TreeCache_RenamedFolder_UpdatesChildPaths_AndUnrelatedFilesAreIgnored()
        {
            var store = NewStore();
            store.SetSystemFolderIdForTest("locks", "LOCKS");
            store.ReplaceTree(new[]
            {
                Folder("C", "Chassis", "ROOT"),
                FileIn("a", "a.sldprt", "C")
            });

            store.ApplyChangeSet(
                new ChangeBatch(),
                new Dictionary<string, DriveFile>
                {
                    ["C"] = Folder("C", "Sasi", "ROOT"),
                    ["x"] = FileIn("x", "personal.docx", "SOMEONE_ELSES_FOLDER")
                },
                Array.Empty<string>());

            var cached = await store.GetCachedTreeAsync(CancellationToken.None);
            Assert.Contains(cached, i => i.RelativePath == "Sasi/a.sldprt");
            Assert.DoesNotContain(cached, i => i.FileId == "x");
        }

        [Fact]
        public void TreeCache_ChangeInLocksFolder_SetsLocksChanged()
        {
            var store = NewStore();
            store.SetSystemFolderIdForTest("locks", "LOCKS");
            store.ReplaceTree(new[]
            {
                Folder("SYS", ".pdmbridge", "ROOT"),
                Folder("LOCKS", "locks", "SYS"),
                FileIn("L1", "f_1.lock", "LOCKS")
            });

            var created = new ChangeBatch();
            store.ApplyChangeSet(created,
                new Dictionary<string, DriveFile> { ["L2"] = FileIn("L2", "f_2.lock", "LOCKS") },
                Array.Empty<string>());
            Assert.True(created.LocksChanged);

            var deleted = new ChangeBatch();
            store.ApplyChangeSet(deleted, new Dictionary<string, DriveFile>(), new[] { "L1" });
            Assert.True(deleted.LocksChanged);
        }

        // ---------- Hata düzeltme modu ----------

        private static VaultConfig AdminConfig()
        {
            var cfg = VaultConfig.CreateDefault("FS2026");
            cfg.Admins.Add(Me.Email);
            return cfg;
        }

        private static async Task<(EngineFixture Fx, RemoteItem Item)> SetupFixFileAsync()
        {
            var fx = new EngineFixture();
            var item = await fx.AddRemoteAsync("FS2026/Chassis/plate.sldprt", "content");
            fx.Db.UpsertFile(new VaultFile
            {
                FileId = item.FileId,
                RelativePath = item.RelativePath,
                Revision = item.Revision,
                Version = item.Version,
                BaseRevisionId = item.HeadRevisionId,
                Md5 = item.Md5Checksum
            });
            return (fx, item);
        }

        [Fact]
        public async Task ManualFix_Snapshot_IsWrittenUnderSystemBackupFolder()
        {
            var (fx, _) = await SetupFixFileAsync();
            using (fx)
            {
                var svc = new MaintenanceService(fx.Store, fx.Db);
                var folder = await svc.CreateSnapshotAsync(AdminConfig(), Me, CancellationToken.None);

                Assert.StartsWith(".pdmbridge/debug-yedekleri/", folder);
                var meta = await fx.Store.GetFileByRelativePathAsync(folder + "/meta-veri.json", CancellationToken.None);
                Assert.NotNull(meta);

                using var ms = new MemoryStream();
                await fx.Store.DownloadAsync(meta!.FileId, ms, CancellationToken.None);
                var json = Encoding.UTF8.GetString(ms.ToArray());
                Assert.Contains("FS2026/Chassis/plate.sldprt", json);
                Assert.DoesNotContain("debug-yedekleri", json.Replace(folder, "")); // Yedek kendini içermez
            }
        }

        [Fact]
        public async Task ManualFix_ChangesRevisionAndVersion_AndRecordsHistory()
        {
            var (fx, item) = await SetupFixFileAsync();
            using (fx)
            {
                var svc = new MaintenanceService(fx.Store, fx.Db);
                var res = await svc.ApplyManualFixAsync(AdminConfig(), Me, item.RelativePath, "02", 5, "Yanlış onay düzeltmesi", CancellationToken.None);

                Assert.True(res.Success, res.Message);
                var remote = await fx.Store.GetFileItemAsync(item.FileId, CancellationToken.None);
                Assert.Equal("02", remote!.Revision);
                Assert.Equal(5, remote.Version);
                Assert.Equal("02", fx.Db.GetByRelativePath(item.RelativePath)!.Revision);

                var hist = await fx.Store.GetHistoryAsync(item.FileId, CancellationToken.None);
                var fix = Assert.Single(hist, h => h.EventType == "ManualFix");
                Assert.Contains("Rev 00 → 02", fix.Comment);
                Assert.Contains("Yanlış onay düzeltmesi", fix.Comment);
            }
        }

        [Fact]
        public async Task ManualFix_IsRejected_ForNonAdmin_AndForLockedFile_AndWithoutReason()
        {
            var (fx, item) = await SetupFixFileAsync();
            using (fx)
            {
                var svc = new MaintenanceService(fx.Store, fx.Db);

                var notAdmin = await svc.ApplyManualFixAsync(VaultConfig.CreateDefault("FS2026"), Me, item.RelativePath, "02", 2, "x", CancellationToken.None);
                Assert.False(notAdmin.Success);
                await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
                    svc.CreateSnapshotAsync(VaultConfig.CreateDefault("FS2026"), Me, CancellationToken.None));

                var noReason = await svc.ApplyManualFixAsync(AdminConfig(), Me, item.RelativePath, "02", 2, "  ", CancellationToken.None);
                Assert.False(noReason.Success);

                await fx.Store.CreateLockAsync(item.FileId, item.RelativePath,
                    new UserIdentity { Email = "other@team.com", DisplayName = "Diğer" }, CancellationToken.None);
                var locked = await svc.ApplyManualFixAsync(AdminConfig(), Me, item.RelativePath, "02", 2, "x", CancellationToken.None);
                Assert.False(locked.Success);
                Assert.Contains("check-out", locked.Message);

                var remote = await fx.Store.GetFileItemAsync(item.FileId, CancellationToken.None);
                Assert.Equal("00", remote!.Revision); // Hiçbir reddedilen deneme veriyi değiştirmedi
            }
        }

        [Fact]
        public async Task AcknowledgeOutdated_RewritesLatestListWithCurrentVersions_AndRecordsHistory()
        {
            var (fx, part) = await SetupFixFileAsync();
            using (fx)
            {
                var asm = await fx.AddRemoteAsync("FS2026/Chassis/frame.sldasm", "asm");
                fx.Db.UpsertFile(new VaultFile { FileId = asm.FileId, RelativePath = asm.RelativePath, Version = 3 });
                // Montaj, parçanın v1'iyle check-in edilmiş; parça şimdi v4.
                await fx.Store.SaveReferenceManifestAsync(new AssemblyReferenceManifest
                {
                    ParentFileId = asm.FileId,
                    ParentRelativePath = asm.RelativePath,
                    ParentVersion = 3,
                    Dependencies = { new FileReferenceRecord { FileId = part.FileId, RelativePath = part.RelativePath, Version = 1, Quantity = 4 } }
                }, CancellationToken.None);
                var partVf = fx.Db.GetByFileId(part.FileId)!;
                partVf.Version = 4;
                fx.Db.UpsertFile(partVf);

                var svc = new MaintenanceService(fx.Store, fx.Db);
                Assert.False((await svc.AcknowledgeOutdatedAsync(VaultConfig.CreateDefault("FS2026"), Me, asm.RelativePath, "x", CancellationToken.None)).Success);
                Assert.False((await svc.AcknowledgeOutdatedAsync(AdminConfig(), Me, asm.RelativePath, " ", CancellationToken.None)).Success);

                var res = await svc.AcknowledgeOutdatedAsync(AdminConfig(), Me, asm.RelativePath, "Sadece renk değişti", CancellationToken.None);
                Assert.True(res.Success, res.Message);
                var dep = Assert.Single(res.Manifest!.Dependencies);
                Assert.Equal((4, 4), (dep.Version, dep.Quantity)); // sürüm güncellendi, adet korundu
                Assert.Equal(3, res.Manifest.ParentVersion);       // montajın kendi sürümü değişmedi

                var latest = await fx.Store.GetFileByRelativePathAsync($".pdmbridge/refs/{asm.FileId}_latest.json", CancellationToken.None);
                Assert.NotNull(latest);
                var hist = await fx.Store.GetHistoryAsync(asm.FileId, CancellationToken.None);
                var h = Assert.Single(hist, x => x.EventType == "ManualFix");
                Assert.Contains("v1→v4", h.Comment);
                Assert.Contains("Sadece renk değişti", h.Comment);
            }
        }

        [Fact]
        public void ManualFix_RevisionOptions_FollowSchemeAndIncludeCurrent()
        {
            var cfg = VaultConfig.CreateDefault("FS2026");
            var opts = MaintenanceService.RevisionOptions(cfg, "03");
            Assert.Equal("00", opts[0]);
            Assert.Contains("03", opts);
            Assert.Contains("13", opts);           // mevcut + 10
            Assert.True(opts.Count >= 30);

            var odd = MaintenanceService.RevisionOptions(cfg, "X9");
            Assert.Equal("X9", odd[0]);            // şemaya uymayan mevcut değer de seçilebilir

            Assert.Equal(Enumerable.Range(1, 20), MaintenanceService.VersionOptions(3));
            Assert.Equal(35, MaintenanceService.VersionOptions(25).Last());
        }

        // ---------- Sunucu saati ----------

        [Fact]
        public void ServerClock_CorrectsForwardLocalClock()
        {
            var store = NewStore();
            var localSent = DateTime.UtcNow;
            var localReceived = localSent.AddMilliseconds(400);
            // Bilgisayar 13 sn ileride: sunucu, isteğin ortasında yerel zamandan 13 sn geride.
            var serverAtMid = localSent.AddMilliseconds(200).AddSeconds(-13);

            store.RecordServerTimeSample(serverAtMid, localSent, localReceived, precise: true);

            Assert.InRange(store.ServerClockOffset.TotalSeconds, -13.05, -12.95);
            Assert.InRange((DateTime.UtcNow - store.ServerUtcNow).TotalSeconds, 12.9, 13.1);
        }

        [Fact]
        public void ServerClock_CoarseSampleDoesNotOverrideRecentPreciseSample()
        {
            var store = NewStore();
            var t = DateTime.UtcNow;
            store.RecordServerTimeSample(t.AddMilliseconds(100).AddSeconds(-13), t, t.AddMilliseconds(200), precise: true);
            store.RecordServerTimeSample(t.AddSeconds(-11), t, t.AddMilliseconds(200), precise: false);

            Assert.InRange(store.ServerClockOffset.TotalSeconds, -13.05, -12.95);
        }

        [Fact]
        public void ServerClock_IgnoresSamplesFromVerySlowRequests()
        {
            var store = NewStore();
            var t = DateTime.UtcNow;
            store.RecordServerTimeSample(t.AddMinutes(-5), t, t.AddSeconds(30), precise: true);

            Assert.Equal(TimeSpan.Zero, store.ServerClockOffset);
        }

        // ---------- vault.json imza kapsamı ----------

        private static VaultConfig SignedConfig()
        {
            var cfg = VaultConfig.CreateDefault("FS2026");
            cfg.Admins.Add("admin@team.com");
            cfg.Subteams["Chassis"].Reviewers.Add("lead@team.com");
            cfg.Subteams["Chassis"].NamingRegex = "^(CH|SU)_\\d+";
            cfg.Subteams["Chassis"].NamingDescription = "CH_001";
            VaultSecurity.SignVaultConfig(cfg);
            return cfg;
        }

        private static VaultConfig RoundTrip(VaultConfig c) => VaultConfig.FromJson(c.ToJson());

        [Fact]
        public void VaultSecurity_DetectsTampering_OfPreviouslyUnsignedFields()
        {
            var cfg = SignedConfig();
            var key = cfg.AdminPublicKeyXml;
            Assert.True(VaultSecurity.VerifyVaultConfigSignature(RoundTrip(cfg), key));

            var t1 = RoundTrip(cfg);
            t1.IgnorePatterns.Add("*.sldasm"); // montajları senkrondan gizle
            Assert.False(VaultSecurity.VerifyVaultConfigSignature(t1, key));

            var t2 = RoundTrip(cfg);
            t2.Subteams["Chassis"].NamingRegex = ".*";
            Assert.False(VaultSecurity.VerifyVaultConfigSignature(t2, key));

            var t3 = RoundTrip(cfg);
            t3.StorageQuotaBytes = 1;
            Assert.False(VaultSecurity.VerifyVaultConfigSignature(t3, key));

            var t4 = RoundTrip(cfg);
            t4.SettleDelayMs = 0; // kilit yarış korumasını kapat
            Assert.False(VaultSecurity.VerifyVaultConfigSignature(t4, key));
        }

        [Fact]
        public void VaultSecurity_DelimiterShiftBetweenFields_IsDetected()
        {
            var cfg = SignedConfig();
            var key = cfg.AdminPublicKeyXml;

            // "^(CH|SU)_\d+" + "CH_001"  ->  "^(CH" + "SU)_\d+|CH_001": eski '|' ayırıcılı biçimde aynı metni üretirdi
            var t = RoundTrip(cfg);
            t.Subteams["Chassis"].NamingRegex = "^(CH";
            t.Subteams["Chassis"].NamingDescription = "SU)_\\d+|CH_001";
            Assert.False(VaultSecurity.VerifyVaultConfigSignature(t, key));
        }

        [Fact]
        public void VaultSecurity_LegacySignatureFormat_IsRejected()
        {
            var cfg = SignedConfig();
            var legacy = RoundTrip(cfg);
            legacy.SignatureVersion = 0;

            Assert.True(VaultSecurity.IsLegacySignature(legacy));
            Assert.False(VaultSecurity.VerifyVaultConfigSignature(legacy, cfg.AdminPublicKeyXml));
        }

        /// <summary>
        /// Koruma testi: VaultConfig/SubteamConfig'e yeni bir alan eklenip imzaya eklenmeyi unutulursa bu test kırılır.
        /// </summary>
        [Fact]
        public void VaultSecurity_EveryConfigProperty_IsCoveredBySignature()
        {
            var excluded = new HashSet<string> { nameof(VaultConfig.AdminSignature), nameof(VaultConfig.AdminPublicKeyXml) };
            var cfg = SignedConfig();
            var key = cfg.AdminPublicKeyXml;

            foreach (var prop in typeof(VaultConfig).GetProperties().Where(p => p.CanWrite && !excluded.Contains(p.Name)))
            {
                var t = RoundTrip(cfg);
                Mutate(t, prop);
                Assert.False(VaultSecurity.VerifyVaultConfigSignature(t, key), $"VaultConfig.{prop.Name} imza kapsamında değil.");
            }

            foreach (var prop in typeof(SubteamConfig).GetProperties().Where(p => p.CanWrite))
            {
                var t = RoundTrip(cfg);
                Mutate(t.Subteams["Chassis"], prop);
                Assert.False(VaultSecurity.VerifyVaultConfigSignature(t, key), $"SubteamConfig.{prop.Name} imza kapsamında değil.");
            }
        }

        private static void Mutate(object target, System.Reflection.PropertyInfo prop)
        {
            var type = prop.PropertyType;
            var value = prop.GetValue(target);

            if (type == typeof(string))
                prop.SetValue(target, (value as string ?? string.Empty) + "_x");
            else if (type == typeof(int))
                prop.SetValue(target, (int)value! + 1);
            else if (type == typeof(long))
                prop.SetValue(target, (long)value! + 1);
            else if (type == typeof(bool))
                prop.SetValue(target, !(bool)value!);
            else if (type.IsEnum)
            {
                var values = Enum.GetValues(type).Cast<object>().ToList();
                prop.SetValue(target, values[(values.IndexOf(value!) + 1) % values.Count]);
            }
            else if (value is IList<string> list)
                list.Add("tampered");
            else if (value is IDictionary dict)
                dict["Tampered"] = new SubteamConfig();
            else
                throw new InvalidOperationException($"Test, {prop.Name} ({type.Name}) türünü değiştirmeyi bilmiyor; Mutate'e ekleyin.");
        }
    }
}
