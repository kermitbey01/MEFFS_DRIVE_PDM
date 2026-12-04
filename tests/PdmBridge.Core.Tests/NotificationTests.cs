using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using PdmBridge.Core.Models;
using PdmBridge.Core.Notifications;
using Xunit;

namespace PdmBridge.Core.Tests
{
    public class NotificationTests
    {
        private const string Me = "me@team.com";

        private static VaultFile F(string id, WorkflowState state = WorkflowState.Calismada, string lockEmail = "", string lockName = "",
            int ver = 1, string lastCheckIn = "", string rejectedFor = "", string approvedBy = "") => new VaultFile
        {
            FileId = id, RelativePath = $"MEF27/Chassis/Parts/{id}.SLDPRT", State = state, LockOwnerEmail = lockEmail,
            LockOwnerDisplayName = lockName, Version = ver, LastCheckInBy = lastCheckIn, RejectedFor = rejectedFor,
            ApprovedBy = approvedBy, Revision = "01"
        };

        private static List<AppNotification> Detect(VaultFile before, VaultFile after, bool approver = false, ICollection<string>? submitted = null) =>
            NotificationDetector.Detect(new Dictionary<string, FileSnapshot> { [before.FileId] = FileSnapshot.Of(before) },
                new[] { after }, Me, _ => approver, submitted ?? new HashSet<string>());

        [Fact]
        public void CheckOutByOther_IncludesTheirName_OwnCheckOutIsSilent()
        {
            var n = Assert.Single(Detect(F("pim"), F("pim", lockEmail: "ali@team.com", lockName: "Ali Yılmaz")));
            Assert.Equal(NotificationKind.CheckedOutByOther, n.Kind);
            Assert.Contains("Ali Yılmaz", n.Text);
            Assert.Contains("pim.SLDPRT", n.Text);
            Assert.Empty(Detect(F("pim"), F("pim", lockEmail: Me)));
        }

        [Fact]
        public void ApprovalAndRejection_OfMySubmission()
        {
            var submitted = new HashSet<string> { "pim" };
            var ok = Assert.Single(Detect(F("pim", WorkflowState.Kontrolde), F("pim", WorkflowState.Onaylandi, approvedBy: "lead@team.com"), submitted: submitted));
            Assert.Equal(NotificationKind.Approved, ok.Kind);
            Assert.DoesNotContain("pim", submitted);

            var rej = Assert.Single(Detect(F("plaka", WorkflowState.Kontrolde), F("plaka", WorkflowState.Calismada, rejectedFor: Me)));
            Assert.Equal(NotificationKind.Rejected, rej.Kind);

            // Başkasının dosyasının onayı / reddi bana gelmez.
            Assert.Empty(Detect(F("x", WorkflowState.Kontrolde), F("x", WorkflowState.Onaylandi, lastCheckIn: "ali@team.com")));
            Assert.Empty(Detect(F("y", WorkflowState.Kontrolde), F("y", WorkflowState.Calismada, rejectedFor: "ali@team.com")));
        }

        [Fact]
        public void ApproverHearsAboutNewSubmissions_AndLockRemovalIsReported()
        {
            Assert.Equal(NotificationKind.AwaitingYourApproval,
                Assert.Single(Detect(F("pim"), F("pim", WorkflowState.Kontrolde, lastCheckIn: "ali@team.com"), approver: true)).Kind);
            Assert.Empty(Detect(F("pim"), F("pim", WorkflowState.Kontrolde, lastCheckIn: "ali@team.com"), approver: false));

            Assert.Equal(NotificationKind.LockRemoved, Assert.Single(Detect(F("pim", lockEmail: Me), F("pim"))).Kind);
            Assert.Empty(Detect(F("pim", lockEmail: Me, ver: 1), F("pim", ver: 2))); // kendi check-in'im: sürüm arttı
        }

        [Fact]
        public void Center_KeepsNotificationsUntilDismissed_AcrossRestarts_AndSkipsFirstRun()
        {
            var path = Path.Combine(Path.GetTempPath(), "PdmBridgeNotif_" + Guid.NewGuid().ToString("N") + ".json");
            try
            {
                var c = new NotificationCenter(path);
                Assert.Empty(c.ProcessSync(new[] { F("pim") }, Me, _ => false)); // ilk çalıştırma: yalnızca temel durum
                Assert.Single(c.ProcessSync(new[] { F("pim", lockEmail: "ali@team.com", lockName: "Ali") }, Me, _ => false));

                // Kendi işlemim: temel durum güncellenir, bildirim gelmez.
                c.Rebaseline(new[] { F("pim", lockEmail: Me) });
                Assert.Empty(c.ProcessSync(new[] { F("pim", lockEmail: Me) }, Me, _ => false));

                var reopened = new NotificationCenter(path);
                var n = Assert.Single(reopened.Items);
                reopened.Dismiss(n.Id);
                Assert.Empty(new NotificationCenter(path).Items);
            }
            finally
            {
                File.Delete(path);
            }
        }
    }
}
