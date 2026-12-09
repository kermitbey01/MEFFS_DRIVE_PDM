using PdmBridge.Core.State;
using Xunit;

namespace PdmBridge.Core.Tests
{
    public class LocalOperationTrackerTests
    {
        private const string Part = "MEF27/10_CH_Chassis/01_Parts/CH-GN-P-001_WishboneConnectionPlate.SLDPRT";

        [Fact]
        public void ActiveOperation_IsTouched()
        {
            var t = new LocalOperationTracker();
            var stamp = t.Stamp;
            using (t.Begin(Part))
            {
                Assert.True(t.TouchedSince(Part, stamp));
                Assert.True(t.TouchedSince(Part.Replace('/', '\\').ToLowerInvariant(), stamp)); // yol biçimi / büyük-küçük harf
                Assert.False(t.TouchedSince("MEF27/other.SLDPRT", stamp));
            }
        }

        [Fact]
        public void OperationEndedDuringSyncRound_IsTouched_ButNotForLaterRound()
        {
            // Check-in senkron turu sürerken bitti: o turun planı eski, atlanmalı.
            var t = new LocalOperationTracker();
            var roundStamp = t.Stamp;
            t.Begin(Part).Dispose();
            Assert.True(t.TouchedSince(Part, roundStamp));

            // Sonraki tur işlem bittikten sonra başladı: güncel bilgiyle planlar, atlanmaz.
            Assert.False(t.TouchedSince(Part, t.Stamp));
        }

        [Fact]
        public void NestedOperations_StayActiveUntilOuterEnds()
        {
            // Çakışma çözümü (dış) içinde check-in (iç) çağrılıyor.
            var t = new LocalOperationTracker();
            var outer = t.Begin(Part);
            t.Begin(Part).Dispose();
            var afterInner = t.Stamp;
            Assert.True(t.TouchedSince(Part, afterInner));
            outer.Dispose();
            outer.Dispose(); // ikinci dispose sayacı bozmamalı
            Assert.False(t.TouchedSince(Part, t.Stamp));
        }
    }
}
