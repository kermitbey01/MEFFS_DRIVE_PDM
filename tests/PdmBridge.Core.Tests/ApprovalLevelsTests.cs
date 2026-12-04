using System.Collections.Generic;
using System.Linq;
using PdmBridge.Core.Models;
using PdmBridge.Core.Workflow;
using Xunit;

namespace PdmBridge.Core.Tests
{
    public class ApprovalLevelsTests
    {
        private static VaultFile F(string id, string name, WorkflowState state, string? lockOwner = null) => new VaultFile
        {
            FileId = id,
            RelativePath = "FS2026/Chassis/" + name,
            State = state,
            LockOwnerEmail = lockOwner ?? string.Empty
        };

        private static FileReferenceRecord R(VaultFile f) => new FileReferenceRecord { FileId = f.FileId, RelativePath = f.RelativePath };

        // araba.sldasm ⊃ sasi.sldasm ⊃ {pim, plaka}; araba ayrıca direkt teker'i kullanıyor (onaylı). Listeler tüm seviyeleri içerir.
        private static readonly VaultFile Pim = F("pim", "pim.sldprt", WorkflowState.Kontrolde);
        private static readonly VaultFile Plaka = F("plaka", "plaka.sldprt", WorkflowState.Kontrolde);
        private static readonly VaultFile Teker = F("teker", "teker.sldprt", WorkflowState.Onaylandi);
        private static readonly VaultFile Sasi = F("sasi", "sasi.sldasm", WorkflowState.Kontrolde);
        private static readonly VaultFile Araba = F("araba", "araba.sldasm", WorkflowState.Kontrolde);

        private static IEnumerable<FileReferenceRecord> Deps(VaultFile f) =>
            f.FileId == "sasi" ? new[] { R(Pim), R(Plaka) }
            : f.FileId == "araba" ? new[] { R(Sasi), R(Pim), R(Plaka), R(Teker) }
            : Enumerable.Empty<FileReferenceRecord>();

        [Fact]
        public void PartsArePrimary_SubassemblySecondary_TopTertiary_ApprovedChildrenIgnored()
        {
            var all = new[] { Pim, Plaka, Teker, Sasi, Araba };
            var items = ApprovalLevels.Compute(new[] { Pim, Plaka, Sasi, Araba }, all, Deps).ToDictionary(i => i.File.FileId);

            Assert.Equal(1, items["pim"].Level);
            Assert.Equal(1, items["plaka"].Level);
            Assert.Equal(2, items["sasi"].Level);
            Assert.Equal(3, items["araba"].Level);
            Assert.True(items["pim"].CanApproveNow);
            Assert.False(items["sasi"].CanApproveNow);
            Assert.DoesNotContain(items["araba"].WaitingFor, w => w.FileId == "teker"); // onaylı: beklenmez
        }

        [Fact]
        public void AssemblyDropsToPrimary_WhenAllChildrenApproved_AndIsBlockedIfAChildWasRejected()
        {
            var pimOk = F("pim", "pim.sldprt", WorkflowState.Onaylandi);
            var plakaOk = F("plaka", "plaka.sldprt", WorkflowState.Onaylandi);
            var items = ApprovalLevels.Compute(new[] { Sasi }, new[] { pimOk, plakaOk, Sasi }, Deps);
            Assert.Equal(1, items[0].Level);
            Assert.True(items[0].CanApproveNow);

            var plakaRejected = F("plaka", "plaka.sldprt", WorkflowState.Calismada);
            var blocked = ApprovalLevels.Compute(new[] { Sasi }, new[] { pimOk, plakaRejected, Sasi }, Deps).Single();
            Assert.False(blocked.CanApproveNow);
            Assert.Contains("plaka.sldprt", Assert.Single(blocked.Blockers));
        }

        [Fact]
        public void SubmitWithChildren_SkipsApprovedAndPending_ReportsLockedAndObsolete()
        {
            var pimWork = F("pim", "pim.sldprt", WorkflowState.Calismada);
            var plakaLocked = F("plaka", "plaka.sldprt", WorkflowState.Calismada, "ali@team.com");
            var sasiWork = F("sasi", "sasi.sldasm", WorkflowState.Kontrolde);
            var eski = F("eski", "eski.sldprt", WorkflowState.Iptal);
            var araba = F("araba", "araba.sldasm", WorkflowState.Calismada);
            IEnumerable<FileReferenceRecord> deps(VaultFile f) =>
                f.FileId == "araba" ? new[] { R(sasiWork), R(pimWork), R(plakaLocked), R(Teker), R(eski) } : Enumerable.Empty<FileReferenceRecord>();

            var plan = ApprovalLevels.PlanChildSubmit(new[] { araba }, new[] { pimWork, plakaLocked, sasiWork, Teker, eski, araba }, deps);

            Assert.Equal(new[] { "pim" }, plan.ToSubmit.Select(f => f.FileId));
            Assert.Equal(new[] { "teker" }, plan.AlreadyApproved.Select(f => f.FileId));
            Assert.Equal(new[] { "sasi" }, plan.AlreadyInReview.Select(f => f.FileId));
            Assert.Equal(2, plan.CannotSubmit.Count);
        }
    }
}
