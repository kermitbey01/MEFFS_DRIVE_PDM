using System.Collections.Generic;
using PdmBridge.Core.Models;
using PdmBridge.Core.Vault;
using PdmBridge.Core.Workflow;
using Xunit;

namespace PdmBridge.Core.Tests
{
    public class AvailableTransitionsTests
    {
        private const string Admin = "admin@team.com", Lead = "sasi.lead@team.com", Designer = "designer@team.com";

        private static VaultConfig Config()
        {
            var cfg = VaultConfig.CreateDefault("FS2026");
            cfg.Admins.Add(Admin);
            cfg.Subteams["Chassis"].Reviewers.Add(Lead);
            return cfg;
        }

        private static List<VaultFile> Files(WorkflowState state, string subteam = "10_CH_Chassis") =>
            new List<VaultFile> { new VaultFile { FileId = "1", RelativePath = $"FS2026/{subteam}/Parts/pim.sldprt", State = state } };

        [Fact]
        public void Designer_CanOnlySubmitOwnWork()
        {
            Assert.Equal(new[] { WorkflowAction.SubmitForReview }, AvailableTransitions.For(Files(WorkflowState.Calismada), Config(), Designer));
            Assert.Empty(AvailableTransitions.For(Files(WorkflowState.Kontrolde), Config(), Designer));
            Assert.Empty(AvailableTransitions.For(Files(WorkflowState.Onaylandi), Config(), Designer));
        }

        [Fact]
        public void Reviewer_ApprovesOwnSubteamOnly_AndCannotObsolete()
        {
            var cfg = Config();
            Assert.Equal(new[] { WorkflowAction.Approve, WorkflowAction.Reject }, AvailableTransitions.For(Files(WorkflowState.Kontrolde), cfg, Lead));
            Assert.Equal(new[] { WorkflowAction.StartNewRevision }, AvailableTransitions.For(Files(WorkflowState.Onaylandi), cfg, Lead));
            Assert.Empty(AvailableTransitions.For(Files(WorkflowState.Kontrolde, "20_SU_Suspension"), cfg, Lead)); // başka alt takım
        }

        [Fact]
        public void Admin_ReachesEveryStateFromEveryState_OutOfFlowOnesAreFlagged()
        {
            var cfg = Config();
            Assert.Equal(new[] { WorkflowAction.SubmitForReview, WorkflowAction.Approve, WorkflowAction.MarkObsolete },
                AvailableTransitions.For(Files(WorkflowState.Calismada), cfg, Admin));
            Assert.Equal(new[] { WorkflowAction.Approve, WorkflowAction.Reject, WorkflowAction.MarkObsolete },
                AvailableTransitions.For(Files(WorkflowState.Kontrolde), cfg, Admin));
            Assert.Equal(new[] { WorkflowAction.SubmitForReview, WorkflowAction.StartNewRevision, WorkflowAction.MarkObsolete },
                AvailableTransitions.For(Files(WorkflowState.Onaylandi), cfg, Admin));
            Assert.Equal(new[] { WorkflowAction.SubmitForReview, WorkflowAction.Approve, WorkflowAction.RestoreToWork },
                AvailableTransitions.For(Files(WorkflowState.Iptal), cfg, Admin));

            // Akış dışı olanlar işaretli; normal akıştakiler değil.
            Assert.True(AvailableTransitions.IsRuleOverride(Files(WorkflowState.Calismada), WorkflowAction.Approve, cfg, Admin));
            Assert.True(AvailableTransitions.IsRuleOverride(Files(WorkflowState.Kontrolde), WorkflowAction.MarkObsolete, cfg, Admin));
            Assert.False(AvailableTransitions.IsRuleOverride(Files(WorkflowState.Kontrolde), WorkflowAction.Approve, cfg, Admin));
            Assert.False(AvailableTransitions.IsRuleOverride(Files(WorkflowState.Calismada), WorkflowAction.MarkObsolete, cfg, Admin));
            // Onaylayıcı akış dışına çıkamaz.
            Assert.DoesNotContain(WorkflowAction.Approve, AvailableTransitions.For(Files(WorkflowState.Calismada), cfg, Lead));

            var mixed = new List<VaultFile>(Files(WorkflowState.Calismada));
            mixed.Add(new VaultFile { FileId = "2", RelativePath = "FS2026/10_CH_Chassis/Parts/plaka.sldprt", State = WorkflowState.Kontrolde });
            Assert.Empty(AvailableTransitions.For(mixed, cfg, Lead));
            Assert.Contains("farklı durumlarda", AvailableTransitions.ExplainNone(mixed, cfg, Lead));
            // Yönetici için Çalışmada + Kontrolde ortak: onayla ve iptal et.
            Assert.Equal(new[] { WorkflowAction.Approve, WorkflowAction.MarkObsolete }, AvailableTransitions.For(mixed, cfg, Admin));
        }
    }
}
