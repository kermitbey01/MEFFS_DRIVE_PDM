using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using PdmBridge.Core.Models;
using PdmBridge.Core.State;
using PdmBridge.Core.Vault;
using PdmBridge.Core.Workflow;
using Xunit;

namespace PdmBridge.Core.Tests
{
    public class AdminOverrideTests : IDisposable
    {
        private readonly string _dir = Path.Combine(Path.GetTempPath(), "PdmBridgeOverride_" + Guid.NewGuid().ToString("N"));
        private readonly FakeRemoteStore _store = new FakeRemoteStore();
        private readonly LocalStateDb _db;
        private readonly VaultConfig _cfg = VaultConfig.CreateDefault("FS2026");
        private readonly UserIdentity _designer = new UserIdentity { Email = "designer@gmail.com", DisplayName = "Tasarımcı" };
        private readonly UserIdentity _lead = new UserIdentity { Email = "lead@team.com", DisplayName = "Lider" };
        private readonly UserIdentity _admin = new UserIdentity { Email = "admin@team.com", DisplayName = "Yönetici" };
        private readonly WorkflowEngine _engine;
        private const string Rel = "FS2026/10_CH_Chassis/Parts/pim.sldprt";

        public AdminOverrideTests()
        {
            Directory.CreateDirectory(_dir);
            _cfg.Admins.Add(_admin.Email);
            _cfg.Subteams["Chassis"].Reviewers.Add(_lead.Email);
            _db = new LocalStateDb(Path.Combine(_dir, "state.db"));
            var archive = new VersionArchive(_store, new VaultPathResolver(_cfg));
            _engine = new WorkflowEngine(_store, _db, archive, _dir, _designer, _cfg, TimeSpan.Zero);

            var full = Path.Combine(_dir, Rel.Replace('/', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(Path.GetDirectoryName(full)!);
            File.WriteAllText(full, "A");
            var ci = new CheckInService(_store, _db, archive, _dir, _designer, _cfg)
                .CheckInAsync(Rel, "v1", null, CancellationToken.None).GetAwaiter().GetResult();
            Assert.True(ci.IsSuccess);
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

        [Fact]
        public async Task Admin_CanApproveDirectlyFromWork_OnlyWithReason_AndItIsFlaggedInHistory()
        {
            // Onaylayıcı kontrolsüz onaylayamaz.
            _engine.UpdateConfiguration(_cfg, _lead);
            Assert.False((await _engine.ExecuteTransitionAsync(Rel, WorkflowAction.Approve, "x", null, CancellationToken.None)).IsSuccess);

            _engine.UpdateConfiguration(_cfg, _admin);
            var noReason = await _engine.ExecuteTransitionAsync(Rel, WorkflowAction.Approve, "  ", null, CancellationToken.None);
            Assert.False(noReason.IsSuccess);
            Assert.Contains("gerekçe", noReason.Message);

            var ok = await _engine.ExecuteTransitionAsync(Rel, WorkflowAction.Approve, "acil üretim", null, CancellationToken.None);
            Assert.True(ok.IsSuccess, ok.Message);
            Assert.Equal(WorkflowState.Onaylandi, ok.UpdatedFile!.State);
            Assert.Equal("01", ok.UpdatedFile.Revision);

            var entry = (await _store.GetHistoryAsync(_db.GetByRelativePath(Rel)!.FileId, CancellationToken.None))
                .Single(h => h.EventType == "StateTransition");
            Assert.True(entry.RuleOverride);
            Assert.Contains("Kural dışı", entry.Comment);
            Assert.Contains("acil üretim", entry.Comment);
        }

        [Fact]
        public async Task Approval_IgnoresCorruptListThatNamesTheFileItself()
        {
            // Eski eklenti hatası: montajın listesi (plaka + pim) parçanın kendi listesi olarak yazılmış.
            var pimId = _db.GetByRelativePath(Rel)!.FileId;
            await _store.SaveReferenceManifestAsync(new AssemblyReferenceManifest
            {
                ParentFileId = pimId,
                ParentRelativePath = Rel,
                ParentVersion = 1,
                Dependencies =
                {
                    new FileReferenceRecord { FileId = "plaka-id", RelativePath = "FS2026/10_CH_Chassis/Parts/plaka.sldprt", Version = 1 },
                    new FileReferenceRecord { FileId = pimId, RelativePath = Rel, Version = 1 }
                }
            }, CancellationToken.None);
            await _engine.ExecuteTransitionAsync(Rel, WorkflowAction.SubmitForReview, "hazır", null, CancellationToken.None);

            _engine.UpdateConfiguration(_cfg, _lead);
            var res = await _engine.ExecuteTransitionAsync(Rel, WorkflowAction.Approve, "uygun", null, CancellationToken.None);

            Assert.True(res.IsSuccess, res.Message);
            Assert.Equal(WorkflowState.Onaylandi, res.UpdatedFile!.State);
        }

        [Fact]
        public async Task Approval_PointsToTheCheckInArchiveCopy_InsteadOfUploadingAgain()
        {
            await _engine.ExecuteTransitionAsync(Rel, WorkflowAction.SubmitForReview, "hazır", null, CancellationToken.None);
            _engine.UpdateConfiguration(_cfg, _lead);
            Assert.True((await _engine.ExecuteTransitionAsync(Rel, WorkflowAction.Approve, "ok", null, CancellationToken.None)).IsSuccess);

            var hist = await _store.GetHistoryAsync(_db.GetByRelativePath(Rel)!.FileId, CancellationToken.None);
            var checkIn = hist.Single(h => h.EventType == "CheckIn");
            var approval = hist.Single(h => h.EventType == "StateTransition" && h.ToState == WorkflowState.Onaylandi);
            Assert.False(string.IsNullOrEmpty(checkIn.VersionArchiveFileId));
            Assert.Equal(checkIn.VersionArchiveFileId, approval.VersionArchiveFileId);
            Assert.Null(await _store.GetFileByRelativePathAsync("FS2026/10_CH_Chassis/_Versiyonlar/Parts/pim.sldprt/v001_R01/pim.sldprt", CancellationToken.None));
        }

        [Fact]
        public async Task Reject_FlagsTheSubmitter_AndResubmitClearsIt()
        {
            await _engine.ExecuteTransitionAsync(Rel, WorkflowAction.SubmitForReview, "hazır", null, CancellationToken.None);
            _engine.UpdateConfiguration(_cfg, _lead);
            var rej = await _engine.ExecuteTransitionAsync(Rel, WorkflowAction.Reject, "delik çapı yanlış", null, CancellationToken.None);
            Assert.True(rej.IsSuccess, rej.Message);

            var id = _db.GetByRelativePath(Rel)!.FileId;
            Assert.Equal(_designer.Email, _db.GetByRelativePath(Rel)!.RejectedFor);
            Assert.Equal(_designer.Email, (await _store.GetFileItemAsync(id, CancellationToken.None))!.RejectedFor);

            _engine.UpdateConfiguration(_cfg, _designer);
            await _engine.ExecuteTransitionAsync(Rel, WorkflowAction.SubmitForReview, "düzeltildi", null, CancellationToken.None);
            Assert.Equal(string.Empty, _db.GetByRelativePath(Rel)!.RejectedFor);
        }

        [Fact]
        public async Task OnlyTheSubmitter_CanAcknowledgeTheRejection_AndItClearsTheWarning()
        {
            await _engine.ExecuteTransitionAsync(Rel, WorkflowAction.SubmitForReview, "hazır", null, CancellationToken.None);
            _engine.UpdateConfiguration(_cfg, _lead);
            await _engine.ExecuteTransitionAsync(Rel, WorkflowAction.Reject, "delik çapı", null, CancellationToken.None);

            Assert.False((await _engine.AcknowledgeRejectionAsync(Rel, CancellationToken.None)).Success); // lider değil, gönderen kapatır

            _engine.UpdateConfiguration(_cfg, _designer);
            Assert.True((await _engine.AcknowledgeRejectionAsync(Rel, CancellationToken.None)).Success);
            var vf = _db.GetByRelativePath(Rel)!;
            Assert.Equal(string.Empty, vf.RejectedFor);
            Assert.Equal(WorkflowState.Calismada, vf.State);
            Assert.Equal(string.Empty, (await _store.GetFileItemAsync(vf.FileId, CancellationToken.None))!.RejectedFor);
        }

        [Fact]
        public async Task RejectingAPart_AutoRejectsAssembliesWaitingForIt_EvenInAnotherSubteam()
        {
            const string asmRel = "FS2026/20_SU_Suspension/Subassemblies/kol.sldasm";
            var asmFull = Path.Combine(_dir, asmRel.Replace('/', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(Path.GetDirectoryName(asmFull)!);
            File.WriteAllText(asmFull, "kol");
            var archive = new VersionArchive(_store, new VaultPathResolver(_cfg));
            Assert.True((await new CheckInService(_store, _db, archive, _dir, _designer, _cfg)
                .CheckInAsync(asmRel, "kol", new[] { Rel }, CancellationToken.None)).IsSuccess);
            await _engine.ExecuteTransitionAsync(Rel, WorkflowAction.SubmitForReview, "hazır", null, CancellationToken.None);
            await _engine.ExecuteTransitionAsync(asmRel, WorkflowAction.SubmitForReview, "hazır", null, CancellationToken.None);

            // Şasi lideri pim'i reddeder; süspansiyon montajında yetkisi yok ama montaj yine de otomatik reddedilir.
            _engine.UpdateConfiguration(_cfg, _lead);
            Assert.True((await _engine.ExecuteTransitionAsync(Rel, WorkflowAction.Reject, "delik", null, CancellationToken.None)).IsSuccess);
            var auto = Assert.Single(await _engine.AutoRejectParentsAsync(Rel, WorkflowAction.Reject, new[] { asmRel }, CancellationToken.None));

            Assert.True(auto.IsSuccess, auto.Message);
            var asm = _db.GetByRelativePath(asmRel)!;
            Assert.Equal(WorkflowState.Calismada, asm.State);
            Assert.Equal(_designer.Email, asm.RejectedFor);
            var entry = (await _store.GetHistoryAsync(asm.FileId, CancellationToken.None))
                .Single(h => h.EventType == "StateTransition" && h.ToState == WorkflowState.Calismada);
            Assert.True(entry.AutoRejected);
            Assert.Equal(Rel, entry.RelatedPath);
            Assert.Contains("pim.sldprt parçasının reddinden dolayı otomatik reddedilmiştir", entry.Comment);
            Assert.Contains("tekrar onaya gönderin", entry.Comment);

            // Zaten kontrolde olmayan montaja dokunulmaz.
            Assert.Empty(await _engine.AutoRejectParentsAsync(Rel, WorkflowAction.Reject, new[] { asmRel }, CancellationToken.None));
        }

        [Fact]
        public async Task Reapproval_WithoutChanges_KeepsRevision()
        {
            await _engine.ExecuteTransitionAsync(Rel, WorkflowAction.SubmitForReview, "hazır", null, CancellationToken.None);
            _engine.UpdateConfiguration(_cfg, _lead);
            var first = await _engine.ExecuteTransitionAsync(Rel, WorkflowAction.Approve, "ok", null, CancellationToken.None);
            Assert.Equal("01", first.UpdatedFile!.Revision);

            // Yeni revizyon başlatıldı ama dosya değiştirilmeden tekrar onaya geldi.
            await _engine.ExecuteTransitionAsync(Rel, WorkflowAction.StartNewRevision, "deneme", null, CancellationToken.None);
            _engine.UpdateConfiguration(_cfg, _designer);
            await _engine.ExecuteTransitionAsync(Rel, WorkflowAction.SubmitForReview, "değişiklik yok", null, CancellationToken.None);
            _engine.UpdateConfiguration(_cfg, _lead);
            var again = await _engine.ExecuteTransitionAsync(Rel, WorkflowAction.Approve, "ok", null, CancellationToken.None);

            Assert.True(again.IsSuccess, again.Message);
            Assert.Equal("01", again.UpdatedFile!.Revision);
            Assert.Contains("revizyon artmadı", again.Message);
        }

        [Fact]
        public async Task Admin_CanObsoleteAFileUnderReview_NormalFlowStaysUnflagged()
        {
            await _engine.ExecuteTransitionAsync(Rel, WorkflowAction.SubmitForReview, "hazır", null, CancellationToken.None);

            _engine.UpdateConfiguration(_cfg, _admin);
            var res = await _engine.ExecuteTransitionAsync(Rel, WorkflowAction.MarkObsolete, "tasarım terk edildi", null, CancellationToken.None);
            Assert.True(res.IsSuccess, res.Message);
            Assert.Equal(WorkflowState.Iptal, res.UpdatedFile!.State);

            var hist = (await _store.GetHistoryAsync(_db.GetByRelativePath(Rel)!.FileId, CancellationToken.None))
                .Where(h => h.EventType == "StateTransition").OrderBy(h => h.TimestampUtc).ToList();
            Assert.False(hist[0].RuleOverride);   // Kontrole gönderme normal akış
            Assert.True(hist[1].RuleOverride);    // Kontrolde → İptal akış dışı
        }
    }
}
