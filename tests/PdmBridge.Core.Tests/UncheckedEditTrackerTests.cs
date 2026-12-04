using System.Linq;
using PdmBridge.Core.Models;
using PdmBridge.Ipc;
using Xunit;

namespace PdmBridge.Core.Tests
{
    public class UncheckedEditTrackerTests
    {
        private const string Pim = @"C:\Kasa\MEF27\Chassis\Parts\pim.SLDPRT";
        private const string Asm = @"C:\Kasa\MEF27\Vehicle\Assem1.SLDASM";

        [Fact]
        public void AsksOnceWhenACleanDocumentBecomesDirty_AndAgainAfterItIsCleanedAndEditedAgain()
        {
            var t = new UncheckedEditTracker();
            Assert.Empty(t.Observe(new[] { (Pim, false) }));
            var first = t.Observe(new[] { (Pim, true) });
            Assert.Equal(new[] { Pim }, first);
            t.MarkHandled(Pim);
            Assert.Empty(t.Observe(new[] { (Pim, true) }));       // aynı değişiklik için tekrar sorulmaz
            Assert.Empty(t.Observe(new[] { (Pim, false) }));      // geri alındı / kaydedildi
            Assert.Equal(new[] { Pim }, t.Observe(new[] { (Pim, true) })); // yeni değişiklik: yine sorulur
        }

        [Fact]
        public void DocumentsAlreadyDirtyWhenFirstSeen_AreNotAsked()
        {
            // Montajlar açılırken yeniden oluşturma gerektiğinde kendiliğinden "değişti" işaretlenir.
            var t = new UncheckedEditTracker();
            Assert.Empty(t.Observe(new[] { (Asm, true) }));
            Assert.Empty(t.Observe(new[] { (Asm, true) }));
            // Kapatılıp yeniden açılınca baştan izlenir.
            Assert.Empty(t.Observe(System.Array.Empty<(string, bool)>()));
            Assert.Empty(t.Observe(new[] { (Asm, true) }));
        }

        [Fact]
        public void Classify_CoversEveryCase()
        {
            IpcFileStatusDto S(bool mine = false, bool other = false, WorkflowState st = WorkflowState.Calismada, bool upToDate = true) =>
                new IpcFileStatusDto { FileId = "x", FullLocalPath = Pim, IsLockedByMe = mine, IsLockedByOther = other, State = st, IsUpToDate = upToDate };

            Assert.Equal(UncheckedEditKind.None, UncheckedEditTracker.Classify(null));
            Assert.Equal(UncheckedEditKind.None, UncheckedEditTracker.Classify(S(mine: true)));
            Assert.Equal(UncheckedEditKind.None, UncheckedEditTracker.Classify(new IpcFileStatusDto { SyncStatus = LocalSyncStatus.LocalOnly }));
            Assert.Equal(UncheckedEditKind.CanCheckOut, UncheckedEditTracker.Classify(S()));
            Assert.Equal(UncheckedEditKind.LockedByOther, UncheckedEditTracker.Classify(S(other: true)));
            Assert.Equal(UncheckedEditKind.NotEditableState, UncheckedEditTracker.Classify(S(st: WorkflowState.Onaylandi)));
            Assert.Equal(UncheckedEditKind.Outdated, UncheckedEditTracker.Classify(S(upToDate: false)));
            Assert.Contains("Farklı Kaydet", UncheckedEditTracker.Explain(S(other: true), UncheckedEditKind.LockedByOther));
        }
    }
}
