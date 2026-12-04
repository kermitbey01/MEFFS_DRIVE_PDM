using System.Collections.Generic;
using System.Linq;
using PdmBridge.Core.Vault;
using Xunit;

namespace PdmBridge.Core.Tests
{
    public class VersionGraphTests
    {
        private static IEnumerable<VersionNodeInput> Linear(int upTo) =>
            Enumerable.Range(1, upTo).Select(v => new VersionNodeInput { Version = v });

        [Fact]
        public void LinearHistory_IsSingleMainLane()
        {
            var rows = VersionGraph.Build(Linear(4), currentVersion: 4);
            Assert.Equal(new[] { 4, 3, 2, 1 }, rows.Select(r => r.Version));
            Assert.All(rows, r => Assert.Equal(0, r.Lane));
            Assert.All(rows, r => Assert.True(r.IsMainLine));
            Assert.Equal(1, rows[0].LaneCount);
            Assert.False(rows.Last().HasLineBelow);           // v1'in ebeveyni yok
            Assert.Equal(new[] { 0 }, rows[1].IncomingFromLanes); // v3'e v4 aynı şeritten bağlanır
        }

        [Fact]
        public void ContinueFromOldVersion_AbandonedVersionsGoToSideLane()
        {
            // v1..v7 doğrusal, sonra v3'ten devam → v8 (güncel).
            var nodes = Linear(7).Append(new VersionNodeInput { Version = 8, BasedOnVersion = 3 });
            var rows = VersionGraph.Build(nodes, currentVersion: 8);
            var byV = rows.ToDictionary(r => r.Version);

            Assert.Equal(3, byV[8].ParentVersion);
            Assert.True(byV[8].IsMainLine);
            Assert.True(byV[3].IsMainLine);
            foreach (var v in new[] { 7, 6, 5, 4 })
            {
                Assert.False(byV[v].IsMainLine);               // terk edilen dal
                Assert.Equal(1, byV[v].Lane);
            }
            Assert.Equal(2, byV[8].LaneCount);

            // v8→v3 çizgisi ana şeritte v7..v4 satırlarından geçer.
            foreach (var v in new[] { 7, 6, 5, 4 })
                Assert.Contains(0, byV[v].PassThroughLanes);

            // Dallanma noktası: v3'e hem ana şeritten (v8) hem yan şeritten (v4) çizgi gelir.
            Assert.Equal(new[] { 0, 1 }, byV[3].IncomingFromLanes.OrderBy(x => x));
        }

        [Fact]
        public void SecondReturn_UsesAnotherLaneWhereBranchesOverlap()
        {
            // v8 v3'ten, v9 v6'dan (terk edilmiş daldan geri dönüş), güncel v9.
            var nodes = Linear(7)
                .Append(new VersionNodeInput { Version = 8, BasedOnVersion = 3 })
                .Append(new VersionNodeInput { Version = 9, BasedOnVersion = 6 });
            var rows = VersionGraph.Build(nodes, currentVersion: 9);
            var byV = rows.ToDictionary(r => r.Version);

            // Ana hat artık v9 → v6 → v5 → v4 → v3 → v2 → v1.
            Assert.True(byV[6].IsMainLine);
            Assert.False(byV[8].IsMainLine);
            Assert.False(byV[7].IsMainLine);
            Assert.NotEqual(byV[8].Lane, byV[7].Lane);          // aynı satır aralığında üst üste binmesinler
            Assert.All(rows.Where(r => r.IsMainLine), r => Assert.Equal(0, r.Lane));
        }

        [Fact]
        public void GapsInVersionNumbers_FallBackToNearestLowerVersion()
        {
            var nodes = new[] { 1, 2, 5, 6 }.Select(v => new VersionNodeInput { Version = v });
            var rows = VersionGraph.Build(nodes, currentVersion: 6);
            Assert.Equal(2, rows.Single(r => r.Version == 5).ParentVersion);
            Assert.All(rows, r => Assert.True(r.IsMainLine));
        }
    }
}
