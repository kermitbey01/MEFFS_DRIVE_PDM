using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Text.Json.Serialization;
using PdmBridge.Core.Models;

namespace PdmBridge.Core.Vault
{
    public sealed class SubteamConfig
    {
        public List<string> Folders { get; set; } = new List<string>();
        public List<string> DefaultSubfolders { get; set; } = new List<string>();
        public List<string> Reviewers { get; set; } = new List<string>();
        public string? NamingRegex { get; set; }
        public string? NamingDescription { get; set; }
    }

    public sealed class VaultConfig
    {
        public string VaultName { get; set; } = "Formula Student PDM Kasası";
        public string SeasonFolder { get; set; } = "MEF27";
        public string SystemFolder { get; set; } = ".pdmbridge";
        public string VersionsFolderName { get; set; } = "_Versiyonlar";

        [JsonConverter(typeof(JsonStringEnumConverter))]
        public VersionFolderPlacement VersionPlacement { get; set; } = VersionFolderPlacement.PerSubteam;

        public bool SyncVersionsLocally { get; set; } = false;
        public string RevisionScheme { get; set; } = "numeric2";
        public string InitialRevision { get; set; } = "00";
        public bool SelfApprovalAllowed { get; set; } = false;
        public bool AdminSelfApprovalAllowed { get; set; } = true;

        public int PollSeconds { get; set; } = 15;
        public int SettleDelayMs { get; set; } = 1500;
        public int MaxParallelDownloads { get; set; } = 4;
        public long StorageQuotaBytes { get; set; } = 500L * 1024 * 1024 * 1024; // 500 GB

        public List<string> IgnorePatterns { get; set; } = new List<string>
        {
            "~$*",
            "*.bak",
            "*.swp",
            "*.tmp",
            "*.conflict-*"
        };

        public List<string> Admins { get; set; } = new List<string>();
        public string? AdminPublicKeyXml { get; set; }
        public string? AdminSignature { get; set; }

        /// <summary>
        /// İmza payload biçimi. JSON'da yoksa 0 (eski, kısmi kapsamlı imza) kabul edilir.
        /// Güncel biçim <see cref="VaultSecurity.CurrentSignatureVersion"/>.
        /// </summary>
        public int SignatureVersion { get; set; }

        public Dictionary<string, SubteamConfig> Subteams { get; set; } =
            new Dictionary<string, SubteamConfig>(StringComparer.OrdinalIgnoreCase);

        public static VaultConfig CreateDefault(string season = "MEF27")
        {
            var cfg = new VaultConfig
            {
                SeasonFolder = season
            };

            string Prefix(string name) =>
                string.IsNullOrWhiteSpace(season) ? name : $"{season.Trim('/')}/{name}";

            cfg.Subteams["Chassis"] = new SubteamConfig
            {
                Folders = new List<string> { Prefix("Chassis") },
                DefaultSubfolders = new List<string> { "Subassemblies", "Parts", "Drawings" }
            };
            cfg.Subteams["Suspension"] = new SubteamConfig
            {
                Folders = new List<string> { Prefix("Suspension") },
                DefaultSubfolders = new List<string> { "Subassemblies", "Parts", "Drawings" }
            };
            cfg.Subteams["Powertrain&Drivetrain"] = new SubteamConfig
            {
                Folders = new List<string> { Prefix("Powertrain&Drivetrain") },
                DefaultSubfolders = new List<string> { "Subassemblies", "Parts", "Drawings" }
            };
            cfg.Subteams["Electronics"] = new SubteamConfig
            {
                Folders = new List<string> { Prefix("Electronics") },
                DefaultSubfolders = new List<string> { "Enclosures", "PCBs", "Harness", "Drawings" }
            };
            cfg.Subteams["Software"] = new SubteamConfig
            {
                Folders = new List<string> { Prefix("Software") },
                DefaultSubfolders = new List<string> { "Models", "Docs" }
            };
            cfg.Subteams["Vehicle_Assembly"] = new SubteamConfig
            {
                Folders = new List<string> { Prefix("Vehicle_Assembly") },
                DefaultSubfolders = new List<string> { "MainAssembly", "Drawings" }
            };
            cfg.Subteams["Standard_Parts"] = new SubteamConfig
            {
                Folders = new List<string> { Prefix("Standard_Parts") },
                DefaultSubfolders = new List<string> { "Fasteners", "Bearings", "Connectors" }
            };

            return cfg;
        }

        public void ChangeSeasonFolder(string newSeason)
        {
            var cleanSeason = (newSeason ?? string.Empty).Replace('\\', '/').Trim('/');
            SeasonFolder = cleanSeason;

            string Prefix(string name) =>
                string.IsNullOrWhiteSpace(cleanSeason) ? name : $"{cleanSeason}/{name}";

            foreach (var kv in Subteams)
            {
                kv.Value.Folders = new List<string> { Prefix(kv.Key) };
            }
        }

        private static readonly JsonSerializerOptions JsonOptions = new JsonSerializerOptions
        {
            WriteIndented = true,
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            ReadCommentHandling = JsonCommentHandling.Skip,
            AllowTrailingCommas = true
        };

        public string ToJson() => JsonSerializer.Serialize(this, JsonOptions);

        public static VaultConfig FromJson(string json)
        {
            if (string.IsNullOrWhiteSpace(json))
                return CreateDefault();
            return JsonSerializer.Deserialize<VaultConfig>(json, JsonOptions) ?? CreateDefault();
        }
    }
}
