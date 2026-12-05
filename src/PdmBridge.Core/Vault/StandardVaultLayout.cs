using System;
using System.Collections.Generic;
using System.Linq;

namespace PdmBridge.Core.Vault
{
    /// <summary>
    /// Takımın standart kasa klasör yapısı:
    /// <code>
    /// &lt;sezon&gt;/00_VH_Vehicle
    /// &lt;sezon&gt;/10_CH_Chassis/{00_Master, 01_Parts, 02_Subassemblies, 03_Drawings}
    /// &lt;sezon&gt;/20_SU_Suspension/...
    /// &lt;sezon&gt;/30_PT_Powertrain_Drivetrain/...
    /// &lt;sezon&gt;/40_EL_Electronics/...
    /// &lt;sezon&gt;/50_SW_Software/...
    /// &lt;sezon&gt;/99_SP_Standard_Parts
    /// </code>
    /// Eski yapıdaki klasör adları (Parts, Subassemblies, Drawings, MainAssembly, Vehicle_Assembly...) da tanınır:
    /// taşıma ve "Kasaya Al" klasör önerisi ikisini birlikte kullanır.
    /// </summary>
    public static class StandardVaultLayout
    {
        public const string MasterFolder = "00_Master";
        public const string PartsFolder = "01_Parts";
        public const string SubassembliesFolder = "02_Subassemblies";
        public const string DrawingsFolder = "03_Drawings";

        /// <summary>Disiplin alt takımlarının (Chassis, Suspension...) içindeki standart klasörler.</summary>
        public static readonly IReadOnlyList<string> DisciplineSubfolders =
            new[] { MasterFolder, PartsFolder, SubassembliesFolder, DrawingsFolder };

        // Tür klasörü adları: önce yeni standart ad, sonra eski adlar.
        public static readonly IReadOnlyList<string> PartFolderNames = new[] { PartsFolder, "Parts", "Parcalar", "Parçalar" };
        public static readonly IReadOnlyList<string> AssemblyFolderNames =
            new[] { SubassembliesFolder, "Subassemblies", "Assemblies", "Alt_Montajlar", "Montajlar" };
        public static readonly IReadOnlyList<string> DrawingFolderNames =
            new[] { DrawingsFolder, "Drawings", "Teknik_Resimler", "Cizimler", "Çizimler" };
        public static readonly IReadOnlyList<string> MasterFolderNames = new[] { MasterFolder, "Master", "MainAssembly" };

        public static readonly IReadOnlyList<string> AllKindFolderNames =
            PartFolderNames.Concat(AssemblyFolderNames).Concat(DrawingFolderNames).Concat(MasterFolderNames).ToArray();

        public sealed class SubteamDefinition
        {
            public SubteamDefinition(string key, string code, string folderName, bool hasSubfolders, params string[] legacyNames)
            {
                Key = key;
                Code = code;
                FolderName = folderName;
                HasSubfolders = hasSubfolders;
                LegacyNames = legacyNames;
            }

            /// <summary>vault.json'daki alt takım adı (rollerde, filtrelerde görünen ad).</summary>
            public string Key { get; }
            /// <summary>İki harfli alt takım kodu (CH, SU...).</summary>
            public string Code { get; }
            /// <summary>Sezon klasörü altındaki klasör adı (ör. 10_CH_Chassis).</summary>
            public string FolderName { get; }
            public bool HasSubfolders { get; }
            /// <summary>Eski yapıdaki adları (taşıma ve rol/kural aktarımı için).</summary>
            public IReadOnlyList<string> LegacyNames { get; }

            public IEnumerable<string> AllNames => new[] { Key, FolderName }.Concat(LegacyNames);
        }

        public static readonly IReadOnlyList<SubteamDefinition> Subteams = new[]
        {
            new SubteamDefinition("Vehicle", "VH", "00_VH_Vehicle", false, "Vehicle_Assembly", "Vehicle_Assy"),
            new SubteamDefinition("Chassis", "CH", "10_CH_Chassis", true),
            new SubteamDefinition("Suspension", "SU", "20_SU_Suspension", true),
            new SubteamDefinition("Powertrain_Drivetrain", "PT", "30_PT_Powertrain_Drivetrain", true,
                "Powertrain&Drivetrain", "Powertrain-Drivetrain", "Powertrain", "Drivetrain"),
            new SubteamDefinition("Electronics", "EL", "40_EL_Electronics", true),
            new SubteamDefinition("Software", "SW", "50_SW_Software", true),
            new SubteamDefinition("Standard_Parts", "SP", "99_SP_Standard_Parts", false, "StandardParts", "90_SP_Standard_Parts"),
        };

        public static string SeasonPrefixed(string season, string folderName)
        {
            var s = VaultPathResolver.Normalize(season);
            return string.IsNullOrEmpty(s) ? folderName : s + "/" + folderName;
        }

        public static SubteamConfig CreateSubteamConfig(SubteamDefinition def, string season) => new SubteamConfig
        {
            Folders = new List<string> { SeasonPrefixed(season, def.FolderName) },
            DefaultSubfolders = def.HasSubfolders ? DisciplineSubfolders.ToList() : new List<string>()
        };

        /// <summary>Yapılandırmada hiçbir alt takımın klasörü olmayan standart klasörler (ör. "MEF27/10_CH_Chassis"). Boşsa yapı standart.</summary>
        public static IReadOnlyList<string> MissingStandardFolders(VaultConfig cfg)
        {
            var present = new HashSet<string>(
                cfg.Subteams.Values.SelectMany(s => s.Folders).Select(VaultPathResolver.Normalize),
                StringComparer.OrdinalIgnoreCase);
            return Subteams
                .Select(d => SeasonPrefixed(cfg.SeasonFolder, d.FolderName))
                .Where(f => !present.Contains(f))
                .ToList();
        }

        /// <summary>
        /// Yapılandırmanın alt takımlarını standart yapıyla değiştirir. Eski alt takımların kontrolcüleri (Reviewers) ve
        /// isimlendirme kuralları, adı eşleşen yeni alt takıma aktarılır. Standartta karşılığı olmayan alt takımlar
        /// kendi klasörleriyle olduğu gibi korunur (yönetici elle eklediyse kaybolmasın).
        /// </summary>
        public static void ApplyTo(VaultConfig cfg)
        {
            if (cfg == null) throw new ArgumentNullException(nameof(cfg));

            var old = cfg.Subteams;
            var result = new Dictionary<string, SubteamConfig>(StringComparer.OrdinalIgnoreCase);
            var consumed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (var def in Subteams)
            {
                var sc = CreateSubteamConfig(def, cfg.SeasonFolder);
                foreach (var kv in old)
                {
                    if (!MatchesDefinition(def, kv.Key, kv.Value))
                        continue;
                    consumed.Add(kv.Key);
                    foreach (var r in kv.Value.Reviewers)
                        if (!sc.Reviewers.Contains(r, StringComparer.OrdinalIgnoreCase))
                            sc.Reviewers.Add(r);
                    sc.NamingRegex ??= kv.Value.NamingRegex;
                    sc.NamingDescription ??= kv.Value.NamingDescription;
                }
                result[def.Key] = sc;
            }

            foreach (var kv in old)
                if (!consumed.Contains(kv.Key) && !result.ContainsKey(kv.Key))
                    result[kv.Key] = kv.Value;

            cfg.Subteams = result;
        }

        private static bool MatchesDefinition(SubteamDefinition def, string key, SubteamConfig sc)
        {
            if (def.AllNames.Any(n => string.Equals(n, key, StringComparison.OrdinalIgnoreCase)))
                return true;
            return sc.Folders.Any(f => def.AllNames.Any(n => string.Equals(n, LastSegment(f), StringComparison.OrdinalIgnoreCase)));
        }

        /// <summary>
        /// Bir klasör adının hangi alt takımı gösterdiğini bulur: yapılandırmadaki anahtar, klasörün son adı veya
        /// standart tanımdaki eski adlar. Bulamazsa null.
        /// </summary>
        public static string? SubteamKeyForFolderName(VaultConfig cfg, string folderName)
        {
            if (string.IsNullOrWhiteSpace(folderName))
                return null;

            foreach (var kv in cfg.Subteams)
            {
                if (string.Equals(kv.Key, folderName, StringComparison.OrdinalIgnoreCase) ||
                    kv.Value.Folders.Any(f => string.Equals(LastSegment(f), folderName, StringComparison.OrdinalIgnoreCase)))
                    return kv.Key;
            }

            foreach (var def in Subteams)
            {
                if (!def.AllNames.Any(n => string.Equals(n, folderName, StringComparison.OrdinalIgnoreCase)))
                    continue;
                // Standart tanım eşleşti; yapılandırmada bu tanımın alt takımı hangisi?
                foreach (var kv in cfg.Subteams)
                    if (MatchesDefinition(def, kv.Key, kv.Value))
                        return kv.Key;
            }
            return null;
        }

        /// <summary>Alt takımın standart alt klasörleri arasından bu tür adlarından birine uyanı (yoksa null).</summary>
        public static string? FindSubfolder(SubteamConfig sc, IEnumerable<string> names)
        {
            foreach (var n in names)
            {
                var match = sc.DefaultSubfolders.FirstOrDefault(s =>
                    string.Equals(VaultPathResolver.Normalize(s), n, StringComparison.OrdinalIgnoreCase));
                if (match != null)
                    return VaultPathResolver.Normalize(match);
            }
            return null;
        }

        internal static string LastSegment(string path)
        {
            var norm = VaultPathResolver.Normalize(path);
            var idx = norm.LastIndexOf('/');
            return idx < 0 ? norm : norm.Substring(idx + 1);
        }
    }
}
