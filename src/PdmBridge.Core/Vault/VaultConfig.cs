using System;
using System.Collections.Generic;
using System.Linq;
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

            // Standart yapı: 00_VH_Vehicle, 10_CH_Chassis/{00_Master,01_Parts,02_Subassemblies,03_Drawings}, ... 99_SP_Standard_Parts
            foreach (var def in StandardVaultLayout.Subteams)
                cfg.Subteams[def.Key] = StandardVaultLayout.CreateSubteamConfig(def, season);

            return cfg;
        }

        /// <summary>Sezon klasörünü değiştirir; alt takım klasörlerinin adları (ör. 10_CH_Chassis) korunur.</summary>
        public void ChangeSeasonFolder(string newSeason)
        {
            var cleanSeason = (newSeason ?? string.Empty).Replace('\\', '/').Trim('/');
            SeasonFolder = cleanSeason;

            foreach (var kv in Subteams)
            {
                var first = kv.Value.Folders.FirstOrDefault(f => !string.IsNullOrWhiteSpace(f));
                var name = first != null ? StandardVaultLayout.LastSegment(first) : kv.Key;
                kv.Value.Folders = new List<string> { StandardVaultLayout.SeasonPrefixed(cleanSeason, name) };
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
