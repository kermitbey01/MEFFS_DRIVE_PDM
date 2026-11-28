using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using PdmBridge.Core.Models;

namespace PdmBridge.Core.Vault
{
    public sealed class VaultPathResolver
    {
        /// <summary>Drive'dan silinen dosyaların yerelde taşındığı klasör (kasa köküne göre).</summary>
        public const string LocalTrashFolderName = ".pdmtrash";

        private readonly VaultConfig _config;

        public VaultPathResolver(VaultConfig config)
        {
            _config = config ?? throw new ArgumentNullException(nameof(config));
        }

        public static string Normalize(string path)
        {
            if (string.IsNullOrWhiteSpace(path))
                return string.Empty;
            return path.Replace('\\', '/').Trim('/');
        }

        public bool IsSystemPath(string relativePath)
        {
            var norm = Normalize(relativePath);
            var sys = Normalize(_config.SystemFolder);
            return !string.IsNullOrEmpty(sys) &&
                   (string.Equals(norm, sys, StringComparison.OrdinalIgnoreCase) ||
                    norm.StartsWith(sys + "/", StringComparison.OrdinalIgnoreCase));
        }

        public static bool IsLocalTrashPath(string relativePath)
        {
            var norm = Normalize(relativePath);
            return string.Equals(norm, LocalTrashFolderName, StringComparison.OrdinalIgnoreCase) ||
                   norm.StartsWith(LocalTrashFolderName + "/", StringComparison.OrdinalIgnoreCase);
        }

        public bool IsVersionArchivePath(string relativePath)
        {
            var norm = Normalize(relativePath);
            var verFolder = Normalize(_config.VersionsFolderName);
            if (string.IsNullOrEmpty(verFolder))
                return false;

            var segments = norm.Split(new[] { '/' }, StringSplitOptions.RemoveEmptyEntries);
            return segments.Any(s => string.Equals(s, verFolder, StringComparison.OrdinalIgnoreCase));
        }

        public bool IsIgnored(string relativePath)
        {
            var norm = Normalize(relativePath);
            if (string.IsNullOrEmpty(norm))
                return true;

            if (IsSystemPath(norm))
                return true;

            if (IsLocalTrashPath(norm))
                return true;

            if (!_config.SyncVersionsLocally && IsVersionArchivePath(norm))
                return true;

            var fileName = Path.GetFileName(norm);
            foreach (var pattern in _config.IgnorePatterns)
            {
                if (WildcardMatch(fileName, pattern) || WildcardMatch(norm, pattern))
                    return true;
            }

            return false;
        }

        public (string? SubteamName, string? SubteamFolder, string InnerRelativePath) MatchSubteam(string relativePath)
        {
            var norm = Normalize(relativePath);
            foreach (var kv in _config.Subteams)
            {
                foreach (var rawFolder in kv.Value.Folders)
                {
                    var folder = Normalize(rawFolder);
                    if (string.IsNullOrEmpty(folder))
                        continue;

                    if (string.Equals(norm, folder, StringComparison.OrdinalIgnoreCase))
                        return (kv.Key, folder, string.Empty);

                    if (norm.StartsWith(folder + "/", StringComparison.OrdinalIgnoreCase))
                    {
                        var inner = norm.Substring(folder.Length + 1);
                        return (kv.Key, folder, inner);
                    }
                }
            }

            return (null, null, norm);
        }

        public string GetVersionArchiveFilePath(string relativePath, int version, string revision)
        {
            var norm = Normalize(relativePath);
            var fileName = Path.GetFileName(norm);
            var revClean = string.IsNullOrWhiteSpace(revision) ? _config.InitialRevision : revision.Trim();
            var versionTag = $"v{version:D3}_R{revClean}";
            var verFolder = Normalize(_config.VersionsFolderName);

            switch (_config.VersionPlacement)
            {
                case VersionFolderPlacement.PerSubteam:
                {
                    var match = MatchSubteam(norm);
                    if (!string.IsNullOrEmpty(match.SubteamFolder) && !string.IsNullOrEmpty(match.InnerRelativePath))
                    {
                        return $"{match.SubteamFolder}/{verFolder}/{match.InnerRelativePath}/{versionTag}/{fileName}";
                    }
                    // Fallback if file is outside known subteams: place under season or root _Versiyonlar
                    var season = Normalize(_config.SeasonFolder);
                    if (!string.IsNullOrEmpty(season) && norm.StartsWith(season + "/", StringComparison.OrdinalIgnoreCase))
                    {
                        var underSeason = norm.Substring(season.Length + 1);
                        return $"{season}/{verFolder}/{underSeason}/{versionTag}/{fileName}";
                    }
                    return $"{verFolder}/{norm}/{versionTag}/{fileName}";
                }

                case VersionFolderPlacement.BesideFile:
                {
                    var dir = Normalize(Path.GetDirectoryName(norm) ?? string.Empty);
                    return string.IsNullOrEmpty(dir)
                        ? $"{verFolder}/{fileName}/{versionTag}/{fileName}"
                        : $"{dir}/{verFolder}/{fileName}/{versionTag}/{fileName}";
                }

                case VersionFolderPlacement.VaultRoot:
                default:
                    return $"{verFolder}/{norm}/{versionTag}/{fileName}";
            }
        }

        public (bool IsValid, string? ErrorMessage) ValidateFileNaming(string relativePath)
        {
            var match = MatchSubteam(relativePath);
            if (match.SubteamName == null || !_config.Subteams.TryGetValue(match.SubteamName, out var subCfg))
                return (true, null);

            if (string.IsNullOrWhiteSpace(subCfg.NamingRegex))
                return (true, null);

            var fileName = Path.GetFileName(Normalize(relativePath));
            if (Regex.IsMatch(fileName, subCfg.NamingRegex, RegexOptions.IgnoreCase))
                return (true, null);

            var desc = string.IsNullOrWhiteSpace(subCfg.NamingDescription)
                ? subCfg.NamingRegex
                : subCfg.NamingDescription;
            return (false, $"'{fileName}' dosya adı '{match.SubteamName}' alt takımının isimlendirme kuralına uymuyor ({desc}).");
        }

        public IReadOnlyList<string> BuildPlannedFolderStructure(bool includeDefaultSubfolders = true)
        {
            var result = new List<string>();
            var sys = Normalize(_config.SystemFolder);
            if (!string.IsNullOrEmpty(sys))
            {
                result.Add(sys);
                result.Add($"{sys}/locks");
                result.Add($"{sys}/history");
                result.Add($"{sys}/refs");
            }

            var season = Normalize(_config.SeasonFolder);
            if (!string.IsNullOrEmpty(season))
                result.Add(season);

            var verFolder = Normalize(_config.VersionsFolderName);
            foreach (var kv in _config.Subteams)
            {
                foreach (var rawFolder in kv.Value.Folders)
                {
                    var folder = Normalize(rawFolder);
                    if (string.IsNullOrEmpty(folder))
                        continue;

                    if (!result.Contains(folder, StringComparer.OrdinalIgnoreCase))
                        result.Add(folder);

                    if (_config.VersionPlacement == VersionFolderPlacement.PerSubteam && !string.IsNullOrEmpty(verFolder))
                    {
                        var vPath = $"{folder}/{verFolder}";
                        if (!result.Contains(vPath, StringComparer.OrdinalIgnoreCase))
                            result.Add(vPath);
                    }

                    if (includeDefaultSubfolders)
                    {
                        foreach (var sub in kv.Value.DefaultSubfolders)
                        {
                            var sNorm = Normalize(sub);
                            if (string.IsNullOrEmpty(sNorm)) continue;
                            var fullSub = $"{folder}/{sNorm}";
                            if (!result.Contains(fullSub, StringComparer.OrdinalIgnoreCase))
                                result.Add(fullSub);
                        }
                    }
                }
            }

            return result;
        }

        private static bool WildcardMatch(string input, string pattern)
        {
            if (string.IsNullOrWhiteSpace(pattern))
                return false;

            var regexPattern = "^" + Regex.Escape(pattern.Trim())
                .Replace("\\*", ".*")
                .Replace("\\?", ".") + "$";
            return Regex.IsMatch(input, regexPattern, RegexOptions.IgnoreCase);
        }
    }
}
