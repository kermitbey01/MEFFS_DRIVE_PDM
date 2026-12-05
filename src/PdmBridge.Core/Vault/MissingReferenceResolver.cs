using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using PdmBridge.Core.Models;

namespace PdmBridge.Core.Vault
{
    /// <summary>
    /// SOLIDWORKS bir montajın / resmin referansını kayıtlı yolunda bulamadığında (parça kasada başka klasöre taşınmış)
    /// dosyanın kasadaki yeni yerini bulur. Kural bilerek dar tutulur, yanlış dosya hiç verilmez:
    /// <list type="bullet">
    /// <item>Aranan yol kasa klasörünün içinde olmalı (kasa dışı eski referanslara karışılmaz).</item>
    /// <item>Kasada o adla tam bir dosya olmalı ve bilgisayarda bulunmalı; birden çok aynı adlı dosya varsa çözülmez
    /// (SOLIDWORKS her zamanki gibi sorar).</item>
    /// </list>
    /// </summary>
    public static class MissingReferenceResolver
    {
        /// <summary>Bulunan dosyanın kasa köküne göre yolu; bulunamazsa null ve neden.</summary>
        public static string? Resolve(string missingFullPath, string localVaultRoot, VaultConfig config,
            IEnumerable<VaultFile> vaultFiles, Func<string, bool> localFileExists, out string reason,
            IEnumerable<(string OldName, string FileId)>? renames = null)
        {
            var files = vaultFiles as IList<VaultFile> ?? vaultFiles.ToList();
            reason = string.Empty;
            if (string.IsNullOrWhiteSpace(missingFullPath) || string.IsNullOrWhiteSpace(localVaultRoot))
            {
                reason = "yol ya da kasa klasörü boş";
                return null;
            }

            string root, missing;
            try
            {
                root = Path.GetFullPath(localVaultRoot).TrimEnd('\\', '/') + Path.DirectorySeparatorChar;
                missing = Path.GetFullPath(missingFullPath);
            }
            catch (Exception ex) when (ex is ArgumentException || ex is NotSupportedException || ex is PathTooLongException)
            {
                reason = "geçersiz yol";
                return null;
            }
            if (!missing.StartsWith(root, StringComparison.OrdinalIgnoreCase))
            {
                reason = "kasa dışında";
                return null;
            }

            var missingRel = VaultPathResolver.Normalize(missing.Substring(root.Length));
            var name = Path.GetFileName(missingRel);
            var resolver = new VaultPathResolver(config);
            // Aynı adlı dosya yoksa: dosya yeniden adlandırılmış olabilir (eski ad → FileId kaydı).
            var renamedIds = new HashSet<string>(
                (renames ?? Enumerable.Empty<(string OldName, string FileId)>())
                    .Where(r => string.Equals(r.OldName, name, StringComparison.OrdinalIgnoreCase))
                    .Select(r => r.FileId),
                StringComparer.Ordinal);
            bool byName = files.Any(f => string.Equals(Path.GetFileName(f.RelativePath), name, StringComparison.OrdinalIgnoreCase) &&
                                         !string.Equals(VaultPathResolver.Normalize(f.RelativePath), missingRel, StringComparison.OrdinalIgnoreCase));
            var candidates = files
                .Where(f => byName
                    ? string.Equals(Path.GetFileName(f.RelativePath), name, StringComparison.OrdinalIgnoreCase)
                    : !string.IsNullOrEmpty(f.FileId) && renamedIds.Contains(f.FileId))
                .Where(f => !string.Equals(VaultPathResolver.Normalize(f.RelativePath), missingRel, StringComparison.OrdinalIgnoreCase))
                .Where(f => !resolver.IsSystemPath(f.RelativePath) && !resolver.IsVersionArchivePath(f.RelativePath) &&
                            !VaultPathResolver.IsLocalTrashPath(f.RelativePath))
                .Select(f => VaultPathResolver.Normalize(f.RelativePath))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();

            if (candidates.Count == 0)
            {
                reason = "kasada bu adla dosya yok";
                return null;
            }
            if (candidates.Count > 1)
            {
                reason = $"kasada bu adla {candidates.Count} dosya var: " + string.Join(", ", candidates);
                return null;
            }
            var full = Path.Combine(root, candidates[0].Replace('/', Path.DirectorySeparatorChar));
            if (!localFileExists(full))
            {
                reason = $"{candidates[0]} henüz bu bilgisayara inmemiş";
                return null;
            }
            return candidates[0];
        }
    }
}
