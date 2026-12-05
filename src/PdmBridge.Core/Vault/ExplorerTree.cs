using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace PdmBridge.Core.Vault
{
    public enum ExplorerFilterKind
    {
        /// <summary>Kasadaki bütün dosyalar.</summary>
        All,
        /// <summary>Bütün alt takımlardaki parçalar (.SLDPRT).</summary>
        AllParts,
        /// <summary>Bütün alt takımlardaki montajlar (.SLDASM).</summary>
        AllAssemblies,
        /// <summary>Bir klasör ve altındaki her şey.</summary>
        Folder
    }

    /// <summary>Kasa gezgininin sol menüsündeki bir düğüm ve tabloya uyguladığı filtre.</summary>
    public sealed class ExplorerTreeNode
    {
        public ExplorerTreeNode(string key, string text, ExplorerFilterKind kind, IEnumerable<string>? folders = null)
        {
            Key = key;
            Text = text;
            Kind = kind;
            Folders = (folders ?? Enumerable.Empty<string>()).Select(VaultPathResolver.Normalize).ToList();
        }

        /// <summary>Yenilemelerde seçimi ve açık/kapalı durumunu korumak için sabit anahtar.</summary>
        public string Key { get; }
        public string Text { get; }
        public ExplorerFilterKind Kind { get; }
        /// <summary>Folder türünde: bu düğümün kapsadığı klasörler (alt klasörleriyle birlikte).</summary>
        public IReadOnlyList<string> Folders { get; }
        public List<ExplorerTreeNode> Children { get; } = new List<ExplorerTreeNode>();

        public bool Matches(string relativePath)
        {
            switch (Kind)
            {
                case ExplorerFilterKind.All:
                    return true;
                case ExplorerFilterKind.AllParts:
                    return HasExtension(relativePath, ".sldprt");
                case ExplorerFilterKind.AllAssemblies:
                    return HasExtension(relativePath, ".sldasm");
                default:
                    var norm = VaultPathResolver.Normalize(relativePath);
                    return Folders.Any(f => norm.StartsWith(f + "/", StringComparison.OrdinalIgnoreCase));
            }
        }

        private static bool HasExtension(string path, string ext) =>
            string.Equals(Path.GetExtension(path), ext, StringComparison.OrdinalIgnoreCase);

        public IEnumerable<ExplorerTreeNode> SelfAndDescendants()
        {
            yield return this;
            foreach (var c in Children)
                foreach (var d in c.SelfAndDescendants())
                    yield return d;
        }
    }

    /// <summary>
    /// Kasa gezgininin sol menüsü: "Tüm Alt Takımlar" (altında Parçalar / Montajlar) ve her alt takımın klasörü,
    /// klasör adlarıyla (10_CH_Chassis → 00_Master, 01_Parts...). Alt takım klasörü seçilince içindeki bütün dosyalar,
    /// alt klasör seçilince yalnızca o klasördekiler görünür.
    /// </summary>
    public static class ExplorerTree
    {
        public const string AllKey = "*all";
        public const string AllPartsKey = "*parts";
        public const string AllAssembliesKey = "*assemblies";
        public const string AllText = "Tüm Alt Takımlar";

        public static List<ExplorerTreeNode> Build(VaultConfig config, IEnumerable<string> fileRelativePaths)
        {
            if (config == null) throw new ArgumentNullException(nameof(config));
            var resolver = new VaultPathResolver(config);
            var versionsFolder = VaultPathResolver.Normalize(config.VersionsFolderName);

            // Dosyaların bulunduğu klasörler: diskte/Drive'da olup ayarda yazmayan alt klasörler de görünsün.
            var fileDirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var p in fileRelativePaths)
            {
                var norm = VaultPathResolver.Normalize(p);
                if (string.IsNullOrEmpty(norm) || resolver.IsSystemPath(norm) || resolver.IsVersionArchivePath(norm))
                    continue;
                var idx = norm.LastIndexOf('/');
                for (; idx > 0; idx = norm.LastIndexOf('/', idx - 1))
                    fileDirs.Add(norm.Substring(0, idx));
            }

            var all = new ExplorerTreeNode(AllKey, AllText, ExplorerFilterKind.All);
            all.Children.Add(new ExplorerTreeNode(AllPartsKey, "Parçalar", ExplorerFilterKind.AllParts));
            all.Children.Add(new ExplorerTreeNode(AllAssembliesKey, "Montajlar", ExplorerFilterKind.AllAssemblies));
            var result = new List<ExplorerTreeNode> { all };

            var subteamNodes = new List<ExplorerTreeNode>();
            foreach (var kv in config.Subteams)
            {
                var folders = kv.Value.Folders.Select(VaultPathResolver.Normalize)
                    .Where(f => !string.IsNullOrEmpty(f))
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToList();
                if (folders.Count == 0)
                    continue;

                if (folders.Count == 1)
                {
                    var node = new ExplorerTreeNode("st:" + kv.Key, StandardVaultLayout.LastSegment(folders[0]),
                        ExplorerFilterKind.Folder, folders);
                    AddSubfolders(node, folders[0], kv.Value.DefaultSubfolders, fileDirs, versionsFolder);
                    subteamNodes.Add(node);
                }
                else
                {
                    // Birden fazla klasörü olan alt takım: üstte alt takım adı, altında her klasör.
                    var node = new ExplorerTreeNode("st:" + kv.Key, kv.Key, ExplorerFilterKind.Folder, folders);
                    foreach (var f in folders)
                    {
                        var child = new ExplorerTreeNode("f:" + f, StandardVaultLayout.LastSegment(f), ExplorerFilterKind.Folder, new[] { f });
                        AddSubfolders(child, f, kv.Value.DefaultSubfolders, fileDirs, versionsFolder);
                        node.Children.Add(child);
                    }
                    subteamNodes.Add(node);
                }
            }

            // 00_VH, 10_CH ... 99_SP sırası klasör adlarındaki numaradan gelir.
            result.AddRange(subteamNodes.OrderBy(n => n.Text, StringComparer.OrdinalIgnoreCase));
            return result;
        }

        private static void AddSubfolders(ExplorerTreeNode node, string root, IEnumerable<string> defaultSubfolders,
            HashSet<string> fileDirs, string versionsFolder)
        {
            // Ayardaki varsayılan alt klasörler (boş olsalar da) + dosyası olan bütün alt klasörler.
            var dirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var s in defaultSubfolders)
            {
                var sn = VaultPathResolver.Normalize(s);
                if (string.IsNullOrEmpty(sn))
                    continue;
                // "a/b" yazılmışsa "a" da düğüm olsun.
                var full = root + "/" + sn;
                for (var idx = full.Length; idx > root.Length; idx = full.LastIndexOf('/', idx - 1))
                    dirs.Add(full.Substring(0, idx));
            }
            foreach (var d in fileDirs)
                if (d.StartsWith(root + "/", StringComparison.OrdinalIgnoreCase))
                    dirs.Add(d);

            AddChildren(node, root, dirs, versionsFolder);
        }

        private static void AddChildren(ExplorerTreeNode parent, string parentPath, HashSet<string> dirs, string versionsFolder)
        {
            var prefix = parentPath + "/";
            var children = dirs
                .Where(d => d.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) && d.IndexOf('/', prefix.Length) < 0)
                .Where(d =>
                {
                    var name = d.Substring(prefix.Length);
                    return !name.StartsWith(".", StringComparison.Ordinal) &&
                           !string.Equals(name, versionsFolder, StringComparison.OrdinalIgnoreCase);
                })
                .OrderBy(d => d, StringComparer.OrdinalIgnoreCase);

            foreach (var d in children)
            {
                var child = new ExplorerTreeNode("f:" + d, d.Substring(prefix.Length), ExplorerFilterKind.Folder, new[] { d });
                AddChildren(child, d, dirs, versionsFolder);
                parent.Children.Add(child);
            }
        }
    }
}
