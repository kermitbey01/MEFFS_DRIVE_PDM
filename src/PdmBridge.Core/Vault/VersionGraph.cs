using System;
using System.Collections.Generic;
using System.Linq;

namespace PdmBridge.Core.Vault
{
    /// <summary>Grafik girişi: bir sürüm ve türediği sürüm (0: bir önceki sürüm).</summary>
    public sealed class VersionNodeInput
    {
        public int Version { get; set; }
        public int BasedOnVersion { get; set; }
    }

    /// <summary>
    /// Bir satırın (sürümün) grafik çizimi. Satırlar en yeni sürüm üstte olacak şekilde sıralıdır.
    /// Şeritler (lane) soldan sağa 0,1,2…; 0 her zaman ana hat (bugünkü sürümden geriye giden zincir).
    /// </summary>
    public sealed class VersionGraphRow
    {
        public int Version { get; set; }
        public int ParentVersion { get; set; }
        /// <summary>Düğümün şeridi.</summary>
        public int Lane { get; set; }
        /// <summary>Bugünkü sürümün atası mı (değilse terk edilmiş bir dalda).</summary>
        public bool IsMainLine { get; set; }
        /// <summary>Satırın üstünden altına kesintisiz geçen çizgilerin şeritleri (bu satırda düğümü olmayan dallar).</summary>
        public List<int> PassThroughLanes { get; } = new List<int>();
        /// <summary>
        /// Bu düğüme yukarıdan bağlanan çocukların şeritleri. Düğümle aynı şeritteyse dik yarım çizgi,
        /// farklıysa o şeridin üstünden düğüme eğik çizgi (dalın ayrıldığı nokta).
        /// </summary>
        public List<int> IncomingFromLanes { get; } = new List<int>();
        /// <summary>Düğümün altında (ebeveynine doğru) devam eden çizgi var mı.</summary>
        public bool HasLineBelow { get; set; }
        /// <summary>Tüm grafikteki şerit sayısı (sütun genişliği için).</summary>
        public int LaneCount { get; set; }
    }

    /// <summary>
    /// Sürüm geçmişinden Git benzeri grafik düzeni. Her sürümün ebeveyni: BasedOnVersion (dallanma) ya da kendinden küçük
    /// en yakın sürüm. Ana hat = bugünkü sürümden ebeveynler boyunca geriye giden zincir (şerit 0). Ana hatta olmayan
    /// sürümler, ayrıldıkları noktaya kadar kendi şeritlerinde çizilir; şeritler çakışmayacak şekilde yeniden kullanılır.
    /// </summary>
    public static class VersionGraph
    {
        public static List<VersionGraphRow> Build(IEnumerable<VersionNodeInput> nodes, int currentVersion)
        {
            var list = nodes.Where(n => n.Version > 0)
                .GroupBy(n => n.Version).Select(g => g.Last())
                .OrderByDescending(n => n.Version)
                .ToList();
            if (list.Count == 0)
                return new List<VersionGraphRow>();

            var versions = list.Select(n => n.Version).ToList();             // azalan
            var rowOf = versions.Select((v, i) => (v, i)).ToDictionary(x => x.v, x => x.i);
            var parent = new Dictionary<int, int>();                          // 0: ebeveyn yok
            foreach (var n in list)
            {
                int p = 0;
                if (n.BasedOnVersion > 0 && n.BasedOnVersion < n.Version && rowOf.ContainsKey(n.BasedOnVersion))
                    p = n.BasedOnVersion;
                else
                    p = versions.Where(v => v < n.Version).DefaultIfEmpty(0).Max();
                parent[n.Version] = p;
            }

            // Ana hat: bugünkü sürümden (yoksa en yenisinden) geriye.
            int head = rowOf.ContainsKey(currentVersion) ? currentVersion : versions[0];
            var main = new HashSet<int>();
            for (int v = head; v > 0; v = parent[v])
                main.Add(v);

            // Çocuklar (ebeveyn → çocuklar).
            var children = versions.ToDictionary(v => v, _ => new List<int>());
            foreach (var v in versions)
                if (parent[v] > 0)
                    children[parent[v]].Add(v);

            // Ana hat dışındaki sürümleri zincirlere (segment) ayır: segmentin tepesi = ana hatta olmayan ve
            // aynı şeritte devam ettirecek çocuğu olmayan sürüm; segment ebeveynler boyunca ana hatta ya da
            // başka bir segmente ulaşana kadar iner.
            var lane = new Dictionary<int, int>();
            foreach (var v in main)
                lane[v] = 0;

            var laneBusyUntilRow = new List<int> { int.MaxValue };            // şerit → hangi satıra kadar dolu
            var laneBusyFromRow = new List<int> { 0 };
            foreach (var top in versions.Where(v => !main.Contains(v)))        // en yeniden eskiye
            {
                if (lane.ContainsKey(top))
                    continue;
                // Zinciri aşağı doğru topla.
                var chain = new List<int>();
                int cur = top;
                while (cur > 0 && !main.Contains(cur) && !lane.ContainsKey(cur))
                {
                    chain.Add(cur);
                    cur = parent[cur];
                }
                int fromRow = rowOf[top];
                int toRow = cur > 0 ? rowOf[cur] : rowOf[chain[chain.Count - 1]]; // ayrıldığı düğümün satırına kadar
                int chosen = -1;
                for (int l = 1; l < laneBusyUntilRow.Count; l++)
                {
                    if (laneBusyUntilRow[l] < fromRow || laneBusyFromRow[l] > toRow)
                    {
                        chosen = l;
                        break;
                    }
                }
                if (chosen < 0)
                {
                    laneBusyUntilRow.Add(-1);
                    laneBusyFromRow.Add(int.MaxValue);
                    chosen = laneBusyUntilRow.Count - 1;
                }
                laneBusyFromRow[chosen] = Math.Min(laneBusyFromRow[chosen] == int.MaxValue ? fromRow : laneBusyFromRow[chosen], fromRow);
                laneBusyUntilRow[chosen] = Math.Max(laneBusyUntilRow[chosen], toRow);
                foreach (var v in chain)
                    lane[v] = chosen;
            }

            int laneCount = Math.Max(1, lane.Values.DefaultIfEmpty(0).Max() + 1);
            var rows = versions.Select(v => new VersionGraphRow
            {
                Version = v,
                ParentVersion = parent[v],
                Lane = lane[v],
                IsMainLine = main.Contains(v),
                HasLineBelow = parent[v] > 0,
                LaneCount = laneCount
            }).ToList();

            // Kenarlar: çocuk (c) → ebeveyn (p). Çizgi çocuğun şeridinde c'nin altından p'nin satırına kadar iner,
            // p'nin satırında p'nin düğümüne bağlanır.
            foreach (var c in versions)
            {
                int p = parent[c];
                if (p == 0)
                    continue;
                int cl = lane[c];
                for (int r = rowOf[c] + 1; r < rowOf[p]; r++)
                {
                    if (!rows[r].PassThroughLanes.Contains(cl))
                        rows[r].PassThroughLanes.Add(cl);
                }
                if (!rows[rowOf[p]].IncomingFromLanes.Contains(cl))
                    rows[rowOf[p]].IncomingFromLanes.Add(cl);
            }
            return rows;
        }
    }
}
