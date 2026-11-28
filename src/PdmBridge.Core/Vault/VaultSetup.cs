using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using PdmBridge.Core.Diagnostics;
using PdmBridge.Core.Models;
using PdmBridge.Core.Remote;

namespace PdmBridge.Core.Vault
{
    public sealed class FileMovePlanItem
    {
        public string FileId { get; set; } = string.Empty;
        public string CurrentRelativePath { get; set; } = string.Empty;
        public string TargetFolderRelativePath { get; set; } = string.Empty;
    }

    public sealed class FolderMigrationPlan
    {
        public List<string> FoldersToCreate { get; set; } = new List<string>();
        public List<RemoteItem> EmptyOldFoldersToDelete { get; set; } = new List<RemoteItem>();
        public List<RemoteItem> NonEmptyOldFolders { get; set; } = new List<RemoteItem>();
        public List<FileMovePlanItem> FilesToRelocateFromOldFolders { get; set; } = new List<FileMovePlanItem>();
    }

    public sealed class FolderMigrationResult
    {
        public int CreatedFoldersCount { get; set; }
        public int RelocatedFilesCount { get; set; }
        public int DeletedEmptyFoldersCount { get; set; }
        public int ProtectedNonEmptyFoldersCount { get; set; }
    }

    public sealed class VaultSetup
    {
        private readonly IRemoteStore _remote;

        public VaultSetup(IRemoteStore remote)
        {
            _remote = remote ?? throw new ArgumentNullException(nameof(remote));
        }

        public IReadOnlyList<string> PreviewPlannedFolders(VaultConfig config, bool includeDefaultSubfolders = true)
        {
            var resolver = new VaultPathResolver(config);
            return resolver.BuildPlannedFolderStructure(includeDefaultSubfolders);
        }

        public async Task<FolderMigrationPlan> AnalyzeFolderMigrationAsync(
            VaultConfig newConfig,
            bool includeDefaultSubfolders,
            CancellationToken ct)
        {
            var resolver = new VaultPathResolver(newConfig);
            var planned = resolver.BuildPlannedFolderStructure(includeDefaultSubfolders)
                .Select(VaultPathResolver.Normalize)
                .ToList();

            var plannedSet = new HashSet<string>(planned, StringComparer.OrdinalIgnoreCase);

            var tree = await _remote.ListTreeAsync(ct).ConfigureAwait(false);
            var existingFolders = tree.Where(i => i.IsFolder && !i.IsTrashed).ToList();
            var existingFiles = tree.Where(i => !i.IsFolder && !i.IsTrashed).ToList();

            var existingFolderPaths = new HashSet<string>(
                existingFolders.Select(f => VaultPathResolver.Normalize(f.RelativePath)),
                StringComparer.OrdinalIgnoreCase);

            var plan = new FolderMigrationPlan
            {
                FoldersToCreate = planned
            };

            foreach (var folder in existingFolders.OrderByDescending(f => f.RelativePath.Length))
            {
                var normFolder = VaultPathResolver.Normalize(folder.RelativePath);
                if (string.IsNullOrEmpty(normFolder))
                    continue;

                // Never delete .pdmbridge system folders or _Versiyonlar archive folders
                if (resolver.IsSystemPath(normFolder) || resolver.IsVersionArchivePath(normFolder))
                    continue;

                // If folder is in the new planned structure (or is an ancestor of a planned folder), keep it
                bool isInNewStructure = plannedSet.Contains(normFolder) ||
                                        plannedSet.Any(p => p.StartsWith(normFolder + "/", StringComparison.OrdinalIgnoreCase));

                if (isInNewStructure)
                    continue;

                var prefix = normFolder + "/";
                var filesInside = existingFiles
                    .Where(f => VaultPathResolver.Normalize(f.RelativePath).StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                    .ToList();

                if (filesInside.Count == 0)
                {
                    plan.EmptyOldFoldersToDelete.Add(folder);
                }
                else
                {
                    plan.NonEmptyOldFolders.Add(folder);
                    foreach (var file in filesInside)
                    {
                        if (plan.FilesToRelocateFromOldFolders.Any(x => x.FileId == file.FileId))
                            continue;

                        var targetFolder = SuggestTargetFolderForRelocatedFile(file.RelativePath, newConfig);
                        plan.FilesToRelocateFromOldFolders.Add(new FileMovePlanItem
                        {
                            FileId = file.FileId,
                            CurrentRelativePath = file.RelativePath,
                            TargetFolderRelativePath = targetFolder
                        });
                    }
                }
            }

            return plan;
        }

        public async Task ApplyApprovedSetupAsync(
            VaultConfig config,
            IReadOnlyList<string> approvedFolders,
            string? localVaultRoot,
            CancellationToken ct)
        {
            await ApplyApprovedSetupAndMigrationAsync(
                config,
                approvedFolders,
                cleanEmptyOldFolders: false,
                relocateFilesFromOldFolders: false,
                localVaultRoot,
                ct).ConfigureAwait(false);
        }

        public async Task<FolderMigrationResult> ApplyApprovedSetupAndMigrationAsync(
            VaultConfig config,
            IReadOnlyList<string> approvedFolders,
            bool cleanEmptyOldFolders,
            bool relocateFilesFromOldFolders,
            string? localVaultRoot,
            CancellationToken ct)
        {
            var result = new FolderMigrationResult();

            // 1) Ensure system folders exist
            var sys = VaultPathResolver.Normalize(config.SystemFolder);
            if (!string.IsNullOrEmpty(sys))
            {
                await _remote.EnsureFolderByPathAsync(sys, ct).ConfigureAwait(false);
                await _remote.EnsureFolderByPathAsync($"{sys}/locks", ct).ConfigureAwait(false);
                await _remote.EnsureFolderByPathAsync($"{sys}/history", ct).ConfigureAwait(false);
                await _remote.EnsureFolderByPathAsync($"{sys}/refs", ct).ConfigureAwait(false);
                await _remote.EnsureFolderByPathAsync($"{sys}/users", ct).ConfigureAwait(false);
            }

            await _remote.SaveVaultConfigAsync(config, ct).ConfigureAwait(false);

            var resolver = new VaultPathResolver(config);

            // 2) Create approved new folders
            if (approvedFolders != null)
            {
                foreach (var folder in approvedFolders)
                {
                    var norm = VaultPathResolver.Normalize(folder);
                    if (string.IsNullOrEmpty(norm))
                        continue;

                    await _remote.EnsureFolderByPathAsync(norm, ct).ConfigureAwait(false);
                    result.CreatedFoldersCount++;

                    if (!string.IsNullOrEmpty(localVaultRoot) &&
                        !resolver.IsSystemPath(norm) &&
                        !resolver.IsVersionArchivePath(norm))
                    {
                        var localDir = Path.Combine(localVaultRoot, norm.Replace('/', Path.DirectorySeparatorChar));
                        Directory.CreateDirectory(localDir);
                    }
                }
            }

            // 3) Optional: Safely relocate files from old folders and delete ONLY empty old folders
            if (cleanEmptyOldFolders)
            {
                var migrationPlan = await AnalyzeFolderMigrationAsync(config, includeDefaultSubfolders: true, ct)
                    .ConfigureAwait(false);

                if (relocateFilesFromOldFolders && migrationPlan.FilesToRelocateFromOldFolders.Count > 0)
                {
                    foreach (var moveItem in migrationPlan.FilesToRelocateFromOldFolders)
                    {
                        await _remote.MoveItemToFolderAsync(moveItem.FileId, moveItem.TargetFolderRelativePath, ct)
                            .ConfigureAwait(false);
                        result.RelocatedFilesCount++;
                    }

                    // Re-analyze after relocating files so newly emptied old folders can be cleaned up
                    migrationPlan = await AnalyzeFolderMigrationAsync(config, includeDefaultSubfolders: true, ct)
                        .ConfigureAwait(false);
                }

                result.ProtectedNonEmptyFoldersCount = migrationPlan.NonEmptyOldFolders.Count;

                // Delete empty old folders from deepest to shallowest
                foreach (var oldEmpty in migrationPlan.EmptyOldFoldersToDelete
                    .OrderByDescending(f => f.RelativePath.Count(c => c == '/'))
                    .ThenByDescending(f => f.RelativePath.Length))
                {
                    bool deleted = await _remote.DeleteFolderIfEmptyAsync(oldEmpty.FileId, ct).ConfigureAwait(false);
                    if (deleted)
                        result.DeletedEmptyFoldersCount++;
                    else
                        result.ProtectedNonEmptyFoldersCount++;
                }

                // Also clean empty obsolete directories locally (never deletes any local file!)
                if (!string.IsNullOrEmpty(localVaultRoot) && Directory.Exists(localVaultRoot))
                {
                    var approvedSet = new HashSet<string>(
                        (approvedFolders ?? Array.Empty<string>()).Select(VaultPathResolver.Normalize),
                        StringComparer.OrdinalIgnoreCase);
                    CleanEmptyLocalDirectories(localVaultRoot!, approvedSet);
                }
            }

            return result;
        }

        private static string SuggestTargetFolderForRelocatedFile(string oldRelativePath, VaultConfig newConfig)
        {
            var norm = VaultPathResolver.Normalize(oldRelativePath);
            var segments = norm.Split(new[] { '/' }, StringSplitOptions.RemoveEmptyEntries);

            // Try matching any subteam name in the old path
            foreach (var kv in newConfig.Subteams)
            {
                if (segments.Any(s => string.Equals(s, kv.Key, StringComparison.OrdinalIgnoreCase)))
                {
                    var targetRoot = kv.Value.Folders.FirstOrDefault();
                    if (!string.IsNullOrWhiteSpace(targetRoot))
                        return VaultPathResolver.Normalize(targetRoot!);
                }
            }

            var season = VaultPathResolver.Normalize(newConfig.SeasonFolder);
            return string.IsNullOrEmpty(season)
                ? "_Korunan_Eski_Dosyalar"
                : $"{season}/_Korunan_Eski_Dosyalar";
        }

        private static void CleanEmptyLocalDirectories(string localVaultRoot, HashSet<string> keepFolders)
        {
            var rootFull = Path.GetFullPath(localVaultRoot)
                .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

            var allDirs = Directory.GetDirectories(rootFull, "*", SearchOption.AllDirectories)
                .OrderByDescending(d => d.Length)
                .ToList();

            foreach (var dir in allDirs)
            {
                var rel = VaultPathResolver.Normalize(dir.Substring(rootFull.Length + 1));
                bool isKeepOrParentOfKeep = keepFolders.Contains(rel) ||
                                            keepFolders.Any(k => k.StartsWith(rel + "/", StringComparison.OrdinalIgnoreCase));
                if (isKeepOrParentOfKeep)
                    continue;

                // Strictly verify the local directory has ZERO files and ZERO subdirectories before deleting
                if (!Directory.EnumerateFileSystemEntries(dir).Any())
                {
                    try
                    {
                        Directory.Delete(dir, recursive: false);
                    }
                    catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
                    {
                        PdmLog.Debug($"Boş yerel klasör silinemedi ({dir}): {ex.Message}");
                    }
                }
            }
        }
    }
}
