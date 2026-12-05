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
using PdmBridge.Core.Workflow;
using Xunit;

namespace PdmBridge.Core.Tests
{
    public sealed class PdmBridgeCoreTests
    {
        [Fact]
        public void VaultPathResolver_ResolvesPerSubteamVersionPath_AndCanChangeLater()
        {
            var cfg = VaultConfig.CreateDefault("FS2026");
            var resolver = new VaultPathResolver(cfg);

            var verPath = resolver.GetVersionArchiveFilePath(
                "FS2026/10_CH_Chassis/Subassemblies/front_hoop.sldprt",
                version: 3,
                revision: "01");

            Assert.Equal(
                "FS2026/10_CH_Chassis/_Versiyonlar/Subassemblies/front_hoop.sldprt/v003_R01/front_hoop.sldprt",
                verPath);

            Assert.True(resolver.IsIgnored("FS2026/10_CH_Chassis/_Versiyonlar/Subassemblies/front_hoop.sldprt/v003_R01/front_hoop.sldprt"));
            Assert.True(resolver.IsIgnored(".pdmbridge/vault.json"));
            Assert.True(resolver.IsIgnored("FS2026/10_CH_Chassis/~$front_hoop.sldprt"));
            Assert.False(resolver.IsIgnored("FS2026/10_CH_Chassis/Subassemblies/front_hoop.sldprt"));

            // Now change season and version placement dynamically via config
            cfg.SeasonFolder = "FS2027";
            cfg.VersionPlacement = VersionFolderPlacement.VaultRoot;
            var resolver2 = new VaultPathResolver(cfg);
            var verPath2 = resolver2.GetVersionArchiveFilePath(
                "FS2027/Suspension/wishbone.sldprt",
                version: 1,
                revision: "00");

            Assert.Equal("_Versiyonlar/FS2027/Suspension/wishbone.sldprt/v001_R00/wishbone.sldprt", verPath2);
        }

        [Fact]
        public void RevisionScheme_Numeric2_StartsAt00_AndIncrementsTo01_02()
        {
            Assert.Equal("01", RevisionScheme.NextRevision("00", "numeric2"));
            Assert.Equal("02", RevisionScheme.NextRevision("01", "numeric2"));
            Assert.Equal("10", RevisionScheme.NextRevision("09", "numeric2"));
        }

        [Fact]
        public void VaultSecurity_RsaSignature_PreventsUnauthorizedRoleTamperingOnDrive()
        {
            var cfg = VaultConfig.CreateDefault("FS2026");
            cfg.Admins.Add("real.admin@team.com");

            VaultSecurity.SignVaultConfig(cfg);
            var trustedPublicKey = cfg.AdminPublicKeyXml;

            Assert.True(VaultSecurity.VerifyVaultConfigSignature(cfg, trustedPublicKey));

            // Simulate someone editing vault.json on Google Drive to make themselves an Admin or Reviewer
            var tampered = VaultConfig.FromJson(cfg.ToJson());
            tampered.Admins.Add("hacker@gmail.com");

            Assert.False(VaultSecurity.VerifyVaultConfigSignature(tampered, trustedPublicKey));
        }

        [Fact]
        public void SyncPlanner_DetectsDownload_Conflict_AndReadOnlyStates()
        {
            var cfg = VaultConfig.CreateDefault("FS2026");
            var resolver = new VaultPathResolver(cfg);
            var userA = new UserIdentity { Email = "ahmet@gmail.com", DisplayName = "Ahmet" };

            var remoteItems = new List<RemoteItem>
            {
                new RemoteItem
                {
                    FileId = "f1",
                    Name = "wishbone.sldprt",
                    RelativePath = "FS2026/20_SU_Suspension/wishbone.sldprt",
                    HeadRevisionId = "rev-2",
                    Md5Checksum = "md5-remote-2",
                    State = WorkflowState.Calismada,
                    Revision = "00",
                    Version = 2
                },
                new RemoteItem
                {
                    FileId = "f2",
                    Name = "upright.sldprt",
                    RelativePath = "FS2026/20_SU_Suspension/upright.sldprt",
                    HeadRevisionId = "rev-1",
                    Md5Checksum = "md5-upright-1",
                    State = WorkflowState.Calismada,
                    Revision = "00",
                    Version = 1
                }
            };

            var dbFiles = new List<VaultFile>
            {
                new VaultFile
                {
                    FileId = "f2",
                    RelativePath = "FS2026/20_SU_Suspension/upright.sldprt",
                    BaseRevisionId = "rev-1",
                    Md5 = "md5-upright-1"
                }
            };

            var localFiles = new List<LocalDiskFile>
            {
                new LocalDiskFile
                {
                    RelativePath = "FS2026/20_SU_Suspension/upright.sldprt",
                    Md5 = "md5-modified-without-checkout",
                    IsReadOnly = false
                }
            };

            var actions = SyncPlanner.Plan(
                remoteItems,
                Array.Empty<LockRecord>(),
                localFiles,
                dbFiles,
                userA,
                resolver);

            var f1Action = actions.Single(a => a.RelativePath == "FS2026/20_SU_Suspension/wishbone.sldprt");
            Assert.Equal(SyncActionType.Download, f1Action.Type);

            var f2Action = actions.Single(a => a.RelativePath == "FS2026/20_SU_Suspension/upright.sldprt");
            Assert.Equal(SyncActionType.Conflict, f2Action.Type);
        }

        [Fact]
        public async Task LockService_ConcurrentRace_ProducesExactlyOneWinner()
        {
            var store = new FakeRemoteStore();
            using var ms = new MemoryStream(Encoding.UTF8.GetBytes("cad-data"));
            var remoteFile = await store.CreateOrUpdateFileByPathAsync(
                "FS2026/10_CH_Chassis/frame.sldprt",
                ms,
                WorkflowState.Calismada,
                "00",
                1,
                "creator@gmail.com",
                CancellationToken.None);

            var tempDir = Path.Combine(Path.GetTempPath(), "PdmBridgeTests_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tempDir);
            try
            {
                using var dbA = new LocalStateDb(Path.Combine(tempDir, "a.db"));
                using var dbB = new LocalStateDb(Path.Combine(tempDir, "b.db"));

                var vfA = new VaultFile
                {
                    FileId = remoteFile.FileId,
                    RelativePath = remoteFile.RelativePath,
                    BaseRevisionId = remoteFile.HeadRevisionId,
                    Md5 = remoteFile.Md5Checksum,
                    State = WorkflowState.Calismada
                };
                var vfB = new VaultFile
                {
                    FileId = remoteFile.FileId,
                    RelativePath = remoteFile.RelativePath,
                    BaseRevisionId = remoteFile.HeadRevisionId,
                    Md5 = remoteFile.Md5Checksum,
                    State = WorkflowState.Calismada
                };
                dbA.UpsertFile(vfA);
                dbB.UpsertFile(vfB);

                var lockA = new LockService(
                    store,
                    dbA,
                    tempDir,
                    new UserIdentity { Email = "userA@gmail.com", DisplayName = "User A" },
                    TimeSpan.FromMilliseconds(20));

                var lockB = new LockService(
                    store,
                    dbB,
                    tempDir,
                    new UserIdentity { Email = "userB@univ.edu.tr", DisplayName = "User B" },
                    TimeSpan.FromMilliseconds(20));

                for (int i = 0; i < 25; i++)
                {
                    // Clear locks before each iteration
                    foreach (var l in await store.ListAllLocksAsync(CancellationToken.None))
                        await store.DeleteLockAsync(l.LockId, CancellationToken.None);

                    var results = await Task.WhenAll(
                        lockA.TryAcquireAsync(vfA, CancellationToken.None),
                        lockB.TryAcquireAsync(vfB, CancellationToken.None));

                    int winners = results.Count(r => r.IsSuccess);
                    Assert.Equal(1, winners);
                }
            }
            finally
            {
                try { Directory.Delete(tempDir, true); } catch { }
            }
        }

        [Fact]
        public async Task CheckIn_UnchangedFile_ReleasesLock_WithoutNewVersion()
        {
            var store = new FakeRemoteStore();
            var cfg = VaultConfig.CreateDefault("FS2026");
            var tempDir = Path.Combine(Path.GetTempPath(), "PdmBridgeNoChange_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tempDir);
            try
            {
                using var db = new LocalStateDb(Path.Combine(tempDir, "state.db"));
                var me = new UserIdentity { Email = "designer@gmail.com", DisplayName = "Tasarımcı" };
                var archive = new VersionArchive(store, new VaultPathResolver(cfg));
                var lockSvc = new LockService(store, db, tempDir, me, TimeSpan.Zero);
                var checkInSvc = new CheckInService(store, db, archive, tempDir, me, cfg);

                var rel = "FS2026/10_CH_Chassis/Parts/pim.sldprt";
                var full = Path.Combine(tempDir, rel.Replace('/', Path.DirectorySeparatorChar));
                Directory.CreateDirectory(Path.GetDirectoryName(full)!);
                File.WriteAllText(full, "pim-v1");
                Assert.True((await checkInSvc.CheckInAsync(rel, "ilk", null, CancellationToken.None)).IsSuccess);
                var fileId = db.GetByRelativePath(rel)!.FileId;

                // Check-out et, hiç dokunmadan check-in yap → sürüm v1'de kalır, kilit kalkar, dosya salt-okunur.
                Assert.True((await lockSvc.TryAcquireAsync(db.GetByRelativePath(rel)!, CancellationToken.None)).IsSuccess);
                var unchanged = await checkInSvc.CheckInAsync(rel, "dokunmadım", null, CancellationToken.None);
                Assert.Equal(CheckInOutcome.NoChanges, unchanged.Outcome);
                Assert.True(unchanged.IsSuccess);
                Assert.Equal(1, (await store.GetFileItemAsync(fileId, CancellationToken.None))!.Version);
                Assert.Empty(await store.ListLocksAsync(fileId, CancellationToken.None));
                Assert.False(db.GetByRelativePath(rel)!.IsLocked);
                Assert.True(new FileInfo(full).IsReadOnly);

                // Check-out et, değiştir, check-in → normal şekilde v2.
                Assert.True((await lockSvc.TryAcquireAsync(db.GetByRelativePath(rel)!, CancellationToken.None)).IsSuccess);
                File.WriteAllText(full, "pim-v2");
                var changed = await checkInSvc.CheckInAsync(rel, "değiştirdim", null, CancellationToken.None);
                Assert.Equal(CheckInOutcome.Success, changed.Outcome);
                Assert.Equal(2, changed.UpdatedFile!.Version);
            }
            finally
            {
                try
                {
                    foreach (var f in Directory.EnumerateFiles(tempDir, "*", SearchOption.AllDirectories))
                        File.SetAttributes(f, FileAttributes.Normal);
                    Directory.Delete(tempDir, true);
                }
                catch (IOException) { }
            }
        }

        [Fact]
        public async Task CheckIn_VersionArchive_AndWorkflowSelfApprovalAndReferenceChecks_WorkEndToEnd()
        {
            var store = new FakeRemoteStore();
            var cfg = VaultConfig.CreateDefault("FS2026");
            cfg.Admins.Add("director@team.com");
            cfg.Subteams["Chassis"].Reviewers.Add("chassis.lead@univ.edu.tr");

            var tempDir = Path.Combine(Path.GetTempPath(), "PdmBridgeE2E_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tempDir);

            try
            {
                using var db = new LocalStateDb(Path.Combine(tempDir, "state.db"));
                var designer = new UserIdentity { Email = "designer@gmail.com", DisplayName = "Tasarımcı Ali" };
                var leadReviewer = new UserIdentity { Email = "chassis.lead@univ.edu.tr", DisplayName = "Şasi Lideri" };
                var director = new UserIdentity { Email = "director@team.com", DisplayName = "Teknik Direktör" };

                var resolver = new VaultPathResolver(cfg);
                var archive = new VersionArchive(store, resolver);
                var lockSvc = new LockService(store, db, tempDir, designer, TimeSpan.Zero);
                var checkInSvc = new CheckInService(store, db, archive, tempDir, designer, cfg);
                var workflowSvc = new WorkflowEngine(store, db, archive, tempDir, designer, cfg, TimeSpan.Zero);

                // 1) Designer creates a part and an assembly locally and checks them in
                var partRel = "FS2026/10_CH_Chassis/Parts/bracket.sldprt";
                var asmRel = "FS2026/10_CH_Chassis/Subassemblies/pedalbox.sldasm";
                var partFull = Path.Combine(tempDir, partRel.Replace('/', Path.DirectorySeparatorChar));
                var asmFull = Path.Combine(tempDir, asmRel.Replace('/', Path.DirectorySeparatorChar));
                Directory.CreateDirectory(Path.GetDirectoryName(partFull)!);
                Directory.CreateDirectory(Path.GetDirectoryName(asmFull)!);
                File.WriteAllText(partFull, "bracket-v1");
                File.WriteAllText(asmFull, "pedalbox-v1");

                var partCi1 = await checkInSvc.CheckInAsync(partRel, "İlk parça tasarımı", null, CancellationToken.None);
                Assert.True(partCi1.IsSuccess);
                Assert.Equal(1, partCi1.UpdatedFile!.Version);
                Assert.Equal("00", partCi1.UpdatedFile.Revision);

                var asmCi1 = await checkInSvc.CheckInAsync(asmRel, "İlk montaj", new[] { partRel }, CancellationToken.None);
                Assert.True(asmCi1.IsSuccess);

                // Verify version copy was saved inside FS2026/10_CH_Chassis/_Versiyonlar/... with original filename
                var expectedArchivePath = "FS2026/10_CH_Chassis/_Versiyonlar/Parts/bracket.sldprt/v001_R00/bracket.sldprt";
                var archivedItem = await store.GetFileByRelativePathAsync(expectedArchivePath, CancellationToken.None);
                Assert.NotNull(archivedItem);

                // 2) Submit assembly for review while its child part is still in Çalışmada (not Onaylandı)
                var submitAsm = await workflowSvc.ExecuteTransitionAsync(
                    asmRel, WorkflowAction.SubmitForReview, "Kontrole hazır", null, CancellationToken.None);
                Assert.True(submitAsm.IsSuccess);

                // Reviewer tries to approve assembly alone -> blocked because bracket.sldprt is not Onaylandı!
                workflowSvc.UpdateConfiguration(cfg, leadReviewer);
                var approveAsmFail = await workflowSvc.ExecuteTransitionAsync(
                    asmRel, WorkflowAction.Approve, "Onay", null, CancellationToken.None);
                Assert.Equal(TransitionOutcome.UnapprovedDependencies, approveAsmFail.Outcome);
                Assert.Contains(partRel, approveAsmFail.UnapprovedDependencyPaths);

                // 3) Test self-approval block: Reviewer checks out and checks in bracket.sldprt, then tries to approve it
                lockSvc.UpdateIdentity(leadReviewer, TimeSpan.Zero);
                checkInSvc.UpdateConfiguration(cfg, leadReviewer);
                var partVf = db.GetByRelativePath(partRel)!;
                var lockRes = await lockSvc.TryAcquireAsync(partVf, CancellationToken.None);
                Assert.True(lockRes.IsSuccess);

                File.WriteAllText(partFull, "bracket-v2-by-reviewer");
                var partCi2 = await checkInSvc.CheckInAsync(partRel, "Lider düzeltmesi", null, CancellationToken.None);
                Assert.True(partCi2.IsSuccess);
                Assert.Equal(2, partCi2.UpdatedFile!.Version);

                await workflowSvc.ExecuteTransitionAsync(
                    partRel, WorkflowAction.SubmitForReview, "Kontrole gönder", null, CancellationToken.None);

                var selfApproveAttempt = await workflowSvc.ExecuteTransitionAsync(
                    partRel, WorkflowAction.Approve, "Kendi dosyamı onaylıyorum", null, CancellationToken.None);
                Assert.Equal(TransitionOutcome.SelfApprovalBlocked, selfApproveAttempt.Outcome);

                // 4) Admin (Technical Director) approves both part and assembly -> Revision becomes 01!
                workflowSvc.UpdateConfiguration(cfg, director);
                var adminApprovePart = await workflowSvc.ExecuteTransitionAsync(
                    partRel, WorkflowAction.Approve, "Direktör onayı", null, CancellationToken.None);
                Assert.True(adminApprovePart.IsSuccess);
                Assert.Equal("01", adminApprovePart.UpdatedFile!.Revision);
                Assert.Equal(WorkflowState.Onaylandi, adminApprovePart.UpdatedFile.State);

                var adminApproveAsm = await workflowSvc.ExecuteTransitionAsync(
                    asmRel, WorkflowAction.Approve, "Montaj onayı", null, CancellationToken.None);
                Assert.True(adminApproveAsm.IsSuccess);
                Assert.Equal("01", adminApproveAsm.UpdatedFile!.Revision);
            }
            finally
            {
                try { Directory.Delete(tempDir, true); } catch { }
            }
        }
    }
}
