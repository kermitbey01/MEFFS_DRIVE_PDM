using System;
using System.Collections.Generic;
using System.Linq;
using PdmBridge.Core.Vault;

namespace PdmBridge.Core.Naming
{
    /// <summary>
    /// Seçilen takım ve türe göre dosyanın kasadaki klasörü: kasanın klasör yapısındaki takım klasörü (ör. MEF27/20_SU_Suspension)
    /// + türün klasörü (01_Parts, 02_Subassemblies, 00_Master). Takım klasörü listedeki addan değil kasa ayarlarından alınır.
    /// </summary>
    public static class NamingFolders
    {
        public const string SheetName = "PDM_Isimlendirme";

        public static string SheetPath(VaultConfig config)
        {
            var sys = VaultPathResolver.Normalize(config.SystemFolder);
            return string.IsNullOrEmpty(sys) ? SheetName : sys + "/" + SheetName;
        }

        /// <summary>Takım kodu → kasadaki takım klasörü (göreli yol).</summary>
        public static Dictionary<string, string> TeamFolders(VaultConfig config, NamingCatalog catalog)
        {
            var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var team in catalog.Teams)
            {
                string? folder = null;
                var def = StandardVaultLayout.Subteams.FirstOrDefault(d => string.Equals(d.Code, team.Code, StringComparison.OrdinalIgnoreCase));
                if (def != null)
                {
                    var key = config.Subteams.Keys.FirstOrDefault(k => string.Equals(k, def.Key, StringComparison.OrdinalIgnoreCase))
                              ?? StandardVaultLayout.SubteamKeyForFolderName(config, def.FolderName);
                    if (key != null && config.Subteams.TryGetValue(key, out var sc))
                        folder = sc.Folders.Select(VaultPathResolver.Normalize).FirstOrDefault(f => !string.IsNullOrEmpty(f));
                }
                if (folder == null && !string.IsNullOrEmpty(team.Folder))
                    folder = StandardVaultLayout.SeasonPrefixed(config.SeasonFolder, team.Folder);
                if (folder != null)
                    result[team.Code] = folder;
            }
            return result;
        }

        public static string TargetFolder(string teamFolder, NamingOption? type) =>
            type == null || string.IsNullOrEmpty(type.Folder) ? teamFolder : teamFolder + "/" + VaultPathResolver.Normalize(type.Folder);
    }
}
