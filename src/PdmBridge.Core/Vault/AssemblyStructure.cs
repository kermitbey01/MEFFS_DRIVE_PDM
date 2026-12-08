using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using PdmBridge.Core.Models;

namespace PdmBridge.Core.Vault
{
    /// <summary>Montaj yapı ağacında bir düğüm (montajın kendisi, alt montaj ya da parça).</summary>
    public sealed class StructureNode
    {
        public string FileId { get; set; } = string.Empty;
        public string RelativePath { get; set; } = string.Empty;
        /// <summary>Bir üstteki montajda doğrudan kaç adet kullanıldığı (0: bilinmiyor). Kök için 1.</summary>
        public int QuantityInParent { get; set; }
        /// <summary>En üst montajda toplam kaç adet kullanıldığı, tüm seviyeler (0: bilinmiyor). Kök için 1.</summary>
        public int TotalInRoot { get; set; }
        /// <summary>Üst montajın son check-in'inde kaydedilen sürüm (0: bilinmiyor).</summary>
        public int RecordedVersion { get; set; }
        public bool IsAssembly => string.Equals(Path.GetExtension(RelativePath), ".sldasm", StringComparison.OrdinalIgnoreCase);
        /// <summary>Alt montajın kendi listesi yok: içi bilinmiyor (montaj SOLIDWORKS'ten check-in yapılınca dolar).</summary>
        public bool MissingList { get; set; }
        /// <summary>Döngü: bu montaj zaten üst seviyelerde var, tekrar açılmadı.</summary>
        public bool Cycle { get; set; }
        public List<StructureNode> Children { get; } = new List<StructureNode>();

        public string Key => !string.IsNullOrEmpty(FileId) ? "id:" + FileId : "path:" + VaultPathResolver.Normalize(RelativePath);

        public IEnumerable<StructureNode> SelfAndDescendants()
        {
            yield return this;
            foreach (var c in Children)
                foreach (var d in c.SelfAndDescendants())
                    yield return d;
        }
    }

    /// <summary>
    /// Montajın yapı ağacı (alt montajlar ve içlerindeki parçalar, adetleriyle). Kaynak: check-in'de kaydedilen referans
    /// listeleri. Listeler tüm seviyeleri düz olarak tutar (alt montajın parçaları üst montajda da görünür); doğrudan alt
    /// elemanlar alt montajların kendi listelerinden çıkarılır:
    /// toplam(A, x) = doğrudan(A, x) + Σ doğrudan(A, S) × toplam(S, x)   (S: A'nın doğrudan alt montajları).
    /// Adet bilinmiyorsa (eski check-in'ler) yalnızca üyelikten karar verilir: bir alt montajın içinde görünen eleman
    /// doğrudan sayılmaz.
    /// </summary>
    public static class AssemblyStructure
    {
        public static StructureNode Build(string rootFileId, string rootRelativePath, Func<string, AssemblyReferenceManifest?> manifestOf)
        {
            var root = new StructureNode
            {
                FileId = rootFileId ?? string.Empty,
                RelativePath = rootRelativePath ?? string.Empty,
                QuantityInParent = 1,
                TotalInRoot = 1
            };
            var rootManifest = string.IsNullOrEmpty(rootFileId) ? null : manifestOf(rootFileId!);
            if (rootManifest == null)
            {
                root.MissingList = true;
                return root;
            }

            var rootTotals = Totals(rootManifest);
            var onPath = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { root.Key };
            Expand(root, rootManifest, manifestOf, rootTotals, onPath);
            return root;
        }

        private static void Expand(StructureNode node, AssemblyReferenceManifest manifest,
            Func<string, AssemblyReferenceManifest?> manifestOf, Dictionary<string, int> rootTotals, HashSet<string> onPath)
        {
            foreach (var (dep, qty) in DirectChildren(manifest, manifestOf))
            {
                var child = new StructureNode
                {
                    FileId = dep.FileId ?? string.Empty,
                    RelativePath = dep.RelativePath ?? string.Empty,
                    QuantityInParent = qty,
                    RecordedVersion = dep.Version
                };
                child.TotalInRoot = rootTotals.TryGetValue(child.Key, out var t) ? t : 0;
                node.Children.Add(child);

                if (!child.IsAssembly)
                    continue;
                if (onPath.Contains(child.Key))
                {
                    child.Cycle = true;
                    continue;
                }
                var m = string.IsNullOrEmpty(child.FileId) ? null : manifestOf(child.FileId);
                if (m == null)
                {
                    child.MissingList = true;
                    continue;
                }
                onPath.Add(child.Key);
                Expand(child, m, manifestOf, rootTotals, onPath);
                onPath.Remove(child.Key);
            }

            // Önce alt montajlar, sonra parçalar; her grup kendi içinde ada göre.
            var ordered = node.Children
                .OrderBy(c => c.IsAssembly ? 0 : 1)
                .ThenBy(c => Path.GetFileName(c.RelativePath), StringComparer.OrdinalIgnoreCase)
                .ToList();
            node.Children.Clear();
            node.Children.AddRange(ordered);
        }

        /// <summary>Montajın doğrudan alt elemanları ve doğrudan adetleri (0: bilinmiyor).</summary>
        internal static List<(FileReferenceRecord Dep, int Quantity)> DirectChildren(AssemblyReferenceManifest manifest,
            Func<string, AssemblyReferenceManifest?> manifestOf)
        {
            var parentKey = KeyOf(manifest.ParentFileId, manifest.ParentRelativePath);
            var deps = new Dictionary<string, FileReferenceRecord>(StringComparer.OrdinalIgnoreCase);
            foreach (var d in manifest.Dependencies)
            {
                if (DrawingCatalog.IsDrawing(d.RelativePath ?? string.Empty))
                    continue;
                var k = KeyOf(d.FileId, d.RelativePath);
                if (string.Equals(k, parentKey, StringComparison.OrdinalIgnoreCase))
                    continue;
                if (!deps.TryGetValue(k, out var existing) || d.Quantity > existing.Quantity)
                    deps[k] = d;
            }

            // Bu montajın içindeki (listesi olan) alt montajlar ve onların tüm seviyeli içerikleri.
            var subs = new Dictionary<string, Dictionary<string, int>>(StringComparer.OrdinalIgnoreCase);
            foreach (var kv in deps)
            {
                var d = kv.Value;
                if (string.IsNullOrEmpty(d.FileId) ||
                    !string.Equals(Path.GetExtension(d.RelativePath), ".sldasm", StringComparison.OrdinalIgnoreCase))
                    continue;
                var m = manifestOf(d.FileId);
                if (m != null)
                    subs[kv.Key] = Totals(m);
            }

            var containers = deps.Keys.ToDictionary(
                k => k,
                k => subs.Where(s => !string.Equals(s.Key, k, StringComparison.OrdinalIgnoreCase) && s.Value.ContainsKey(k))
                         .Select(s => s.Key).ToList(),
                StringComparer.OrdinalIgnoreCase);

            // Alt montajlar önce (daha az alt montajın içinde olan önce): doğrudan adetleri parçalardan önce bilinmeli.
            var order = deps.Keys
                .OrderBy(k => subs.ContainsKey(k) ? 0 : 1)
                .ThenBy(k => containers[k].Count)
                .ToList();

            var direct = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase); // doğrudan adet (0: bilinmiyor ama doğrudan)
            var result = new List<(FileReferenceRecord, int)>();
            foreach (var k in order)
            {
                var total = deps[k].Quantity;
                // Yalnızca bu montajın doğrudan alt montajları sayılır (onların toplamı daha derindekileri zaten içerir).
                var directContainers = containers[k].Where(direct.ContainsKey).ToList();
                bool isDirect;
                int qty;
                if (directContainers.Count == 0)
                {
                    isDirect = true;
                    qty = total;
                }
                else if (total > 0 && directContainers.All(c => direct[c] > 0 && subs[c][k] > 0))
                {
                    qty = total - directContainers.Sum(c => direct[c] * subs[c][k]);
                    isDirect = qty > 0;
                }
                else
                {
                    // Adet bilinmiyor: bir alt montajın içinde görünüyorsa doğrudan sayılmaz.
                    isDirect = false;
                    qty = 0;
                }

                if (!isDirect)
                    continue;
                direct[k] = qty;
                result.Add((deps[k], qty));
            }
            return result;
        }

        private static Dictionary<string, int> Totals(AssemblyReferenceManifest m)
        {
            var totals = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            foreach (var d in m.Dependencies)
            {
                var k = KeyOf(d.FileId, d.RelativePath);
                totals[k] = totals.TryGetValue(k, out var q) ? Math.Max(q, d.Quantity) : d.Quantity;
            }
            return totals;
        }

        private static string KeyOf(string? fileId, string? relativePath) =>
            !string.IsNullOrEmpty(fileId) ? "id:" + fileId : "path:" + VaultPathResolver.Normalize(relativePath ?? string.Empty);
    }
}
