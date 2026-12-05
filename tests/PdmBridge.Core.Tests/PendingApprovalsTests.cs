using System.Collections.Generic;
using System.Linq;
using PdmBridge.Core.Models;
using PdmBridge.Core.Vault;
using PdmBridge.Core.Workflow;
using Xunit;

namespace PdmBridge.Core.Tests
{
    public class PendingApprovalsTests
    {
        private static VaultConfig Config()
        {
            var cfg = VaultConfig.CreateDefault("FS2026");
            cfg.Admins.Add("admin@team.com");
            cfg.Subteams["Chassis"].Reviewers.Add("sasi.lead@team.com");
            return cfg;
        }

        private static VaultFile F(string rel, WorkflowState state) =>
            new VaultFile { FileId = rel.GetHashCode().ToString(), RelativePath = rel, State = state };

        private static readonly List<VaultFile> Files = new List<VaultFile>
        {
            F("FS2026/10_CH_Chassis/Parts/pim.sldprt", WorkflowState.Kontrolde),
            F("FS2026/10_CH_Chassis/Drawings/pim.slddrw", WorkflowState.Kontrolde),
            F("FS2026/10_CH_Chassis/Parts/plaka.sldprt", WorkflowState.Calismada),
            F("FS2026/20_SU_Suspension/Parts/rot.sldprt", WorkflowState.Kontrolde),
            new VaultFile { RelativePath = "FS2026/10_CH_Chassis/Parts/yeni.sldprt", State = WorkflowState.Kontrolde } // kasada değil
        };

        [Fact]
        public void Admin_SeesEveryFileWaitingForReview()
        {
            var list = PendingApprovals.For(Files, Config(), "Admin@Team.com");
            Assert.Equal(new[] { "FS2026/10_CH_Chassis/Drawings/pim.slddrw", "FS2026/10_CH_Chassis/Parts/pim.sldprt", "FS2026/20_SU_Suspension/Parts/rot.sldprt" },
                list.Select(f => f.RelativePath));
        }

        [Fact]
        public void Reviewer_SeesOnlyOwnSubteam_AndDesignerSeesNothing()
        {
            var cfg = Config();
            Assert.True(PendingApprovals.CanApproveAnything(cfg, "sasi.lead@team.com"));
            Assert.Equal(2, PendingApprovals.For(Files, cfg, "sasi.lead@team.com").Count);
            Assert.All(PendingApprovals.For(Files, cfg, "sasi.lead@team.com"), f => Assert.Contains("/10_CH_Chassis/", f.RelativePath));

            Assert.False(PendingApprovals.CanApproveAnything(cfg, "designer@team.com"));
            Assert.Empty(PendingApprovals.For(Files, cfg, "designer@team.com"));
        }
    }
}
