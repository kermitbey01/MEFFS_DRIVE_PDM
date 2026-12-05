using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using PdmBridge.Core.Models;
using PdmBridge.Core.Remote;

namespace PdmBridge.Core.Vault
{
    /// <summary>Bir modelin (parça/montaj) teknik resmi ve resmin son check-in'inde modelin hangi sürümünü gösterdiği.</summary>
    public sealed class DrawingLink
    {
        public string DrawingFileId { get; set; } = string.Empty;
        public string DrawingPath { get; set; } = string.Empty;
        /// <summary>Resmin son check-in'inde modelin kayıtlı sürümü (0: bilinmiyor).</summary>
        public int RecordedModelVersion { get; set; }

        /// <summary>Model resimden sonra değişmiş: resim eski sürümü gösteriyor.</summary>
        public bool IsOutdated(int currentModelVersion) => RecordedModelVersion > 0 && RecordedModelVersion < currentModelVersion;
    }

    /// <summary>
    /// Teknik resimler ayrı .SLDDRW dosyalarıdır ve gösterdikleri modele SOLIDWORKS referansıyla bağlıdır; bağlantı resmin
    /// check-in'de kaydedilen referans listesinden okunur. Liste tüm seviyeleri içerir (montaj resmi, montajın parçalarını
    /// da listeler); "resmi var" yalnızca resmin doğrudan gösterdiği modeller için sayılır: listedeki bir alt montajın içinde
    /// zaten bulunan parçalar sayılmaz.
    /// </summary>
    public static class DrawingCatalog
    {
        public static bool IsDrawing(string path) =>
            string.Equals(Path.GetExtension(path), ".slddrw", StringComparison.OrdinalIgnoreCase);

        private static bool IsAssembly(string path) =>
            string.Equals(Path.GetExtension(path), ".sldasm", StringComparison.OrdinalIgnoreCase);

        /// <summary>Model FileId → o modeli doğrudan gösteren resimler.</summary>
        public static Dictionary<string, List<DrawingLink>> BuildMap(ReferenceIndex index)
        {
            var map = new Dictionary<string, List<DrawingLink>>(StringComparer.Ordinal);
            foreach (var m in index.GetAllManifests().Where(m => IsDrawing(m.ParentRelativePath)))
            {
                foreach (var d in DirectModels(m, id => index.GetChildren(id)))
                {
                    if (!map.TryGetValue(d.FileId, out var list))
                        map[d.FileId] = list = new List<DrawingLink>();
                    list.Add(new DrawingLink
                    {
                        DrawingFileId = m.ParentFileId,
                        DrawingPath = m.ParentRelativePath,
                        RecordedModelVersion = d.Version
                    });
                }
            }
            return map;
        }

        /// <summary>Resim listesinden doğrudan gösterilen modeller: başka bir listelenmiş alt montajın içinde olmayanlar.</summary>
        public static List<FileReferenceRecord> DirectModels(AssemblyReferenceManifest drawing,
            Func<string, IReadOnlyList<FileReferenceRecord>> childrenOf)
        {
            var deps = drawing.Dependencies.Where(d => !string.IsNullOrEmpty(d.FileId) && d.FileId != drawing.ParentFileId).ToList();
            var inside = new HashSet<string>(
                deps.Where(d => IsAssembly(d.RelativePath)).SelectMany(d => childrenOf(d.FileId)).Select(c => c.FileId),
                StringComparer.Ordinal);
            return deps.Where(d => !inside.Contains(d.FileId))
                .GroupBy(d => d.FileId, StringComparer.Ordinal)
                .Select(g => g.First())
                .ToList();
        }

        /// <summary>
        /// "9.1" etiketleri: (resim sürümü, o sürümde modelin kayıtlı sürümü) sırasından. Model sürümü aynı kaldıkça resim
        /// sürümü ilerler (9.1, 9.2), model değişince yeniden başlar (10.1). Model sürümü bilinmiyorsa "v3" gibi düz sürüm.
        /// </summary>
        public static Dictionary<int, string> Labels(IEnumerable<(int DrawingVersion, int ModelVersion)> history)
        {
            var result = new Dictionary<int, string>();
            int lastModel = -1, minor = 0;
            foreach (var (dv, mv) in history.OrderBy(h => h.DrawingVersion))
            {
                if (mv <= 0)
                {
                    result[dv] = "v" + dv;
                    lastModel = -1;
                    continue;
                }
                minor = mv == lastModel ? minor + 1 : 1;
                lastModel = mv;
                result[dv] = $"{mv}.{minor}";
            }
            return result;
        }

        /// <summary>Resmin her sürümünde modelin hangi sürümünü gösterdiği (sürümün kendi listesi ya da tarihe göre).</summary>
        public static async Task<Dictionary<int, string>> LabelsAsync(IRemoteStore remote, string drawingFileId,
            IEnumerable<int> drawingVersions, string modelFileId, CancellationToken ct)
        {
            var timeline = await TimelineAsync(remote, drawingFileId, drawingVersions, modelFileId, ct).ConfigureAwait(false);
            return timeline.ToDictionary(t => t.DrawingVersion, t => t.Label);
        }

        /// <summary>Zaman çizelgesi: resmin her sürümü, o sürümde modelin sürümü (0: bilinmiyor) ve "9.1" etiketi.</summary>
        public static async Task<List<(int DrawingVersion, int ModelVersion, string Label)>> TimelineAsync(IRemoteStore remote,
            string drawingFileId, IEnumerable<int> drawingVersions, string modelFileId, CancellationToken ct)
        {
            var pairs = new List<(int DrawingVersion, int ModelVersion)>();
            foreach (var v in drawingVersions.Distinct().OrderBy(v => v))
            {
                var at = await HistoricalReferences.AtVersionAsync(remote, drawingFileId, v, ct).ConfigureAwait(false);
                var mv = at?.Manifest.Dependencies.FirstOrDefault(d => string.Equals(d.FileId, modelFileId, StringComparison.Ordinal))?.Version ?? 0;
                pairs.Add((v, mv));
            }
            var labels = Labels(pairs);
            return pairs.Select(p => (p.DrawingVersion, p.ModelVersion, labels[p.DrawingVersion])).ToList();
        }
    }
}
