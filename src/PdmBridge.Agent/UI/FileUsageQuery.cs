using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using PdmBridge.Core.Models;
using PdmBridge.Core.Vault;
using PdmBridge.Ipc;

namespace PdmBridge.Agent.UI
{
    /// <summary>Kullanım listesindeki bir satır: bugünkü yolu ve (kasadaysa) kaydı.</summary>
    internal sealed class UsageRef
    {
        public string RelativePath { get; set; } = string.Empty;
        public VaultFile? File { get; set; }
        /// <summary>Montajdaki adet (Children'da: bu montajda kaç tane; Parents'ta: o montajda kaç tane). 0: bilinmiyor.</summary>
        public int Quantity { get; set; }
        /// <summary>Children'da: montajın son check-in'inde kaydedilen sürüm (0: bilinmiyor).</summary>
        public int RecordedVersion { get; set; }
        /// <summary>Montajın son check-in'inden sonra bu dosyanın yeni sürümü yüklendi mi.</summary>
        public bool ChangedSinceParentCheckIn => File != null && RecordedVersion > 0 && File.Version > RecordedVersion;
        public string QuantityText => Quantity > 0 ? Quantity.ToString(System.Globalization.CultureInfo.InvariantCulture) : "—";
        public string FileName => Path.GetFileName(RelativePath);
        public string Folder => (Path.GetDirectoryName(RelativePath.Replace('/', '\\')) ?? string.Empty);
    }

    /// <summary>Bir dosyadan toplam ihtiyaç (en üst montajlara göre).</summary>
    internal sealed class TotalNeed
    {
        public int Total { get; set; }
        /// <summary>false: en az bir üst montajın adedi bilinmiyor (adet kaydından önceki check-in).</summary>
        public bool IsComplete { get; set; }
        public List<UsageRef> Roots { get; set; } = new List<UsageRef>();

        /// <summary>"8 adet (Arac.SLDASM: 6, Test.SLDASM: 2)" gibi kısa metin.</summary>
        public string Describe()
        {
            string Name(UsageRef r) => Path.GetFileNameWithoutExtension(r.RelativePath);
            string breakdown = Roots.Count > 1
                ? " (" + string.Join(", ", Roots.Select(r => $"{Name(r)}: {(r.Quantity > 0 ? r.Quantity.ToString() : "?")}")) + ")"
                : $" ({Name(Roots[0])} için)";
            if (IsComplete)
                return $"{Total} adet{breakdown}";
            return Total > 0
                ? $"en az {Total} adet{breakdown} — bazı montajların adedi bilinmiyor"
                : "bilinmiyor — montajı SOLIDWORKS'te açıkken check-in yapınca hesaplanır";
        }
    }

    /// <summary>"Bu montajda kullanılanlar" / "Kullanıldığı montajlar" listelerini referans dizini + yerel veritabanından kurar.</summary>
    internal static class FileUsageQuery
    {
        public static bool IsDrawing(string path) =>
            string.Equals(Path.GetExtension(path), ".slddrw", StringComparison.OrdinalIgnoreCase);

        /// <summary>Montaj ya da resim mi (yani içinde başka dosya kullanır mı).</summary>
        public static bool HasChildren(string path) =>
            AssemblyCheckOutPrompt.IsAssemblyPath(path) || IsDrawing(path);

        public static string KindText(string path)
        {
            switch (Path.GetExtension(path).ToLowerInvariant())
            {
                case ".sldasm": return "Montaj";
                case ".sldprt": return "Parça";
                case ".slddrw": return "Resim";
                default: return "Dosya";
            }
        }

        /// <summary>Dosyanın kullandıkları (tüm seviyeler). Kasada olmayanlar File=null ile döner.</summary>
        public static List<UsageRef> Children(AgentRuntime runtime, VaultFile file)
        {
            var index = runtime.ReferenceIndex;
            if (index == null || string.IsNullOrEmpty(file.FileId))
                return new List<UsageRef>();
            return Order(index.GetChildren(file.FileId)
                .Select(d =>
                {
                    var r = WithQuantity(Resolve(runtime, d.FileId, d.RelativePath, requireInVault: false), d.Quantity);
                    if (r != null && !string.IsNullOrEmpty(d.FileId))
                        r.RecordedVersion = d.Version;
                    return r;
                })
                .Where(r => r != null && !SamePath(r.RelativePath, file.RelativePath))
                .Cast<UsageRef>());
        }

        /// <summary>Dosyayı kullanan montajlar/resimler (yalnızca kasada hâlâ bulunanlar).</summary>
        public static List<UsageRef> Parents(AgentRuntime runtime, VaultFile file)
        {
            var index = runtime.ReferenceIndex;
            if (index == null || string.IsNullOrEmpty(file.FileId))
                return new List<UsageRef>();
            return Order(index.GetParents(file.FileId, file.RelativePath)
                // Silinmiş montajların eski listeleri Drive'da kalabilir; onları "kullanıldığı yer" olarak gösterme.
                .Select(p => WithQuantity(Resolve(runtime, p.FileId, p.RelativePath, requireInVault: true), p.Quantity))
                .Where(r => r != null && !SamePath(r.RelativePath, file.RelativePath))
                .Cast<UsageRef>());
        }

        /// <summary>
        /// Dosyadan toplam kaç adet gerektiği: en üst montajlardaki (başka hiçbir montajın içinde olmayan) adetlerin toplamı.
        /// Listeler tüm seviyeleri içerdiği için alt montajlardaki adetler üst montajınkine zaten dahildir; onlar ayrıca
        /// toplanmaz (yoksa iki kez sayılırdı). Resimler sayılmaz. Hiçbir montajda kullanılmıyorsa null.
        /// </summary>
        public static TotalNeed? TotalRequired(AgentRuntime runtime, List<UsageRef> parents)
        {
            var assemblies = parents.Where(p => p.File != null && !IsDrawing(p.RelativePath)).ToList();
            if (assemblies.Count == 0)
                return null;

            var roots = assemblies
                .Where(p => !Parents(runtime, p.File!).Any(pp => !IsDrawing(pp.RelativePath)))
                .ToList();
            if (roots.Count == 0)
                roots = assemblies; // döngüsel/eksik liste: en azından doğrudan kullananları göster

            return new TotalNeed
            {
                Total = roots.Sum(r => r.Quantity),
                IsComplete = roots.All(r => r.Quantity > 0),
                Roots = roots
            };
        }

        /// <summary>
        /// Güncellenmesi gereken montaj/resimler (FileId → değişen alt dosyalar). byFileId: tüm kasa dosyaları FileId'ye göre
        /// (Gezgin tabloyu kurarken zaten hepsini okuduğu için tekrar veritabanına gidilmez).
        /// </summary>
        public static Dictionary<string, List<ReferenceIndex.OutdatedReference>> Outdated(
            AgentRuntime runtime, IReadOnlyDictionary<string, VaultFile> byFileId)
        {
            var index = runtime.ReferenceIndex;
            if (index == null)
                return new Dictionary<string, List<ReferenceIndex.OutdatedReference>>(StringComparer.Ordinal);
            return index.FindOutdated(id => byFileId.TryGetValue(id, out var vf) ? vf.Version : (int?)null);
        }

        /// <summary>"Güncellenmeli: pim.SLDPRT v3 → v5, Alt.SLDASM v2 → v3" gibi açıklama.</summary>
        public static string DescribeOutdated(IReadOnlyList<ReferenceIndex.OutdatedReference> changed,
            IReadOnlyDictionary<string, VaultFile> byFileId)
        {
            const int max = 6;
            var parts = changed
                .Select(c => (Name: Path.GetFileName(byFileId.TryGetValue(c.FileId, out var vf) ? vf.RelativePath : c.RelativePath), c))
                .OrderBy(x => x.Name, StringComparer.OrdinalIgnoreCase)
                .Select(x => $"{x.Name} v{x.c.RecordedVersion} → v{x.c.CurrentVersion}")
                .ToList();
            var text = string.Join("\n  ", parts.Take(max));
            if (parts.Count > max)
                text += $"\n  … ve {parts.Count - max} dosya daha";
            return "⚠ Güncellenmeli: bu montajın son check-in'inden sonra içindeki dosyalar değişti:\n  " + text +
                   "\nMontajı check-out edip SOLIDWORKS'te açın, kaydedin ve check-in yapın.";
        }

        /// <summary>FileId'den dosyanın bugünkü yolu (dosya taşınmış olabilir); bulunamazsa kayıtlı yol.</summary>
        private static UsageRef? Resolve(AgentRuntime runtime, string? fileId, string? storedPath, bool requireInVault)
        {
            var vf = string.IsNullOrEmpty(fileId) ? null : runtime.Db.GetByFileId(fileId!);
            if (vf == null && !string.IsNullOrEmpty(storedPath))
                vf = runtime.Db.GetByRelativePath(VaultPathResolver.Normalize(storedPath!));
            if (vf != null)
                return new UsageRef { RelativePath = vf.RelativePath, File = vf };
            if (requireInVault || string.IsNullOrEmpty(storedPath))
                return null;
            return new UsageRef { RelativePath = VaultPathResolver.Normalize(storedPath!) };
        }

        private static UsageRef? WithQuantity(UsageRef? r, int quantity)
        {
            if (r != null)
                r.Quantity = quantity;
            return r;
        }

        private static List<UsageRef> Order(IEnumerable<UsageRef> refs) => refs
            .GroupBy(r => r.RelativePath, StringComparer.OrdinalIgnoreCase)
            .Select(g => g.OrderByDescending(x => x.Quantity).First())
            .OrderBy(r => KindOrder(r.RelativePath))
            .ThenBy(r => r.FileName, StringComparer.OrdinalIgnoreCase)
            .ToList();

        private static int KindOrder(string path)
        {
            switch (Path.GetExtension(path).ToLowerInvariant())
            {
                case ".sldasm": return 0;
                case ".sldprt": return 1;
                case ".slddrw": return 2;
                default: return 3;
            }
        }

        private static bool SamePath(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
    }
}
