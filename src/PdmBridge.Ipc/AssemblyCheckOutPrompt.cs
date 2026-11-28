using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;

namespace PdmBridge.Ipc
{
    /// <summary>
    /// Montaj check-out edilirken "içindeki parçalar da check-out edilsin mi?" sorusunun ortak mantığı.
    /// SOLIDWORKS görev paneli, Kasa Gezgini ve sağ tık menüsü aynı listeyi ve aynı metni kullanır.
    /// </summary>
    public static class AssemblyCheckOutPrompt
    {
        public const string Title = "PDM Bridge — Montaj Check-out";
        private const int MaxListed = 12;

        public static bool IsAssemblyPath(string? path) =>
            !string.IsNullOrWhiteSpace(path) &&
            string.Equals(Path.GetExtension(path), ".sldasm", StringComparison.OrdinalIgnoreCase);

        /// <summary>
        /// Check-out'a eklenebilecek alt dosyalar: kasada kayıtlı, kimsede kilitli değil, zaten seçilmemiş.
        /// alreadySelected kasa-göreli ya da tam yol olabilir.
        /// </summary>
        public static List<IpcFileStatusDto> Candidates(IEnumerable<IpcFileStatusDto> children, IEnumerable<string> alreadySelected)
        {
            var skip = new HashSet<string>(alreadySelected.Select(Normalize), StringComparer.OrdinalIgnoreCase);
            return Distinct(children)
                .Where(c => !string.IsNullOrEmpty(c.FileId) && !c.IsLockedByMe && !c.IsLockedByOther)
                .Where(c => !skip.Contains(Normalize(c.RelativePath)) && !skip.Contains(Normalize(c.FullLocalPath)))
                .ToList();
        }

        /// <summary>Başkasında kilitli olduğu için alınamayacak alt dosyalar (bilgi amaçlı listelenir).</summary>
        public static List<IpcFileStatusDto> LockedByOthers(IEnumerable<IpcFileStatusDto> children) =>
            Distinct(children).Where(c => !string.IsNullOrEmpty(c.FileId) && c.IsLockedByOther).ToList();

        public static string BuildMessage(
            IReadOnlyList<string> assemblyPaths,
            IReadOnlyList<IpcFileStatusDto> candidates,
            IReadOnlyList<IpcFileStatusDto> lockedByOthers)
        {
            var sb = new StringBuilder();
            var names = assemblyPaths.Select(p => Path.GetFileName(p)).ToList();
            sb.AppendLine(names.Count == 1
                ? $"{names[0]} check-out edilecek."
                : $"{names.Count} montaj check-out edilecek.");
            sb.AppendLine();
            sb.AppendLine("Montajın içindeki parçaları da check-out etmek istiyor musunuz?");
            sb.AppendLine("Parçaları düzenlemek istiyorsanız onları da check-out etmeniz gerekir.");
            sb.AppendLine();
            sb.AppendLine($"Birlikte check-out edilebilecek {candidates.Count} dosya:");
            AppendList(sb, candidates.Select(c => Path.GetFileName(c.RelativePath)));

            if (lockedByOthers.Count > 0)
            {
                sb.AppendLine();
                sb.AppendLine("Başkasında kilitli olduğu için alınamayacaklar:");
                AppendList(sb, lockedByOthers.Select(c =>
                    $"{Path.GetFileName(c.RelativePath)} — {(string.IsNullOrEmpty(c.LockOwnerDisplayName) ? c.LockOwnerEmail : c.LockOwnerDisplayName)}"));
            }

            sb.AppendLine();
            sb.Append("Evet: montaj + parçalar    Hayır: sadece montaj");
            return sb.ToString();
        }

        private static void AppendList(StringBuilder sb, IEnumerable<string> items)
        {
            var list = items.ToList();
            foreach (var item in list.Take(MaxListed))
                sb.AppendLine("  • " + item);
            if (list.Count > MaxListed)
                sb.AppendLine($"  … ve {list.Count - MaxListed} dosya daha");
        }

        private static IEnumerable<IpcFileStatusDto> Distinct(IEnumerable<IpcFileStatusDto> items)
        {
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var item in items)
            {
                if (item != null && !string.IsNullOrEmpty(item.RelativePath) && seen.Add(Normalize(item.RelativePath)))
                    yield return item;
            }
        }

        private static string Normalize(string path) => (path ?? string.Empty).Replace('\\', '/').Trim('/');
    }
}
