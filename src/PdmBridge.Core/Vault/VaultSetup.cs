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
        /// <summary>Dosya bir sürüm arşivi kopyasıysa (_Versiyonlar altında) true.</summary>
        public bool IsVersionArchive { get; set; }
        /// <summary>Doluysa dosya taşınmaz (check-out'ta, hedefte aynı isim var...); eski klasörü de silinmez.</summary>
        public string? SkipReason { get; set; }
        public bool WillMove => string.IsNullOrEmpty(SkipReason);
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
        public int SkippedFilesCount { get; set; }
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

            var tree = await _remote.ListTreeAsync(ct).ConfigureAwait(false);

            IReadOnlyList<LockRecord> locks;
            try
            {
                locks = await _remote.ListAllLocksAsync(ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (!(ex is OperationCanceledException))
            {
                PdmLog.Error("Taşıma analizi: kilit listesi okunamadı; dosyalar kilit kontrolü olmadan listelenecek.", ex);
                locks = Array.Empty<LockRecord>();
            }

            return BuildMigrationPlan(newConfig, planned, tree, locks);
        }

        /// <summary>
        /// Taşıma planını Drive ağacından çıkarır (ağ çağrısı yapmaz). Yeni yapıda olmayan klasörlerdeki dosyalar
        /// alt takımlarının yeni klasörüne, türüne göre (parça → 01_Parts, montaj → 02_Subassemblies, resim →
        /// 03_Drawings, eski MainAssembly → 00_Master) taşınır. Sürüm arşivi kopyaları yeni alt takımın _Versiyonlar
        /// klasörüne iç yapısı korunarak gider. Check-out'taki ya da hedefte aynı isimli dosyası olanlar taşınmaz.
        /// </summary>
        internal static FolderMigrationPlan BuildMigrationPlan(
            VaultConfig newConfig,
            IReadOnlyList<string> plannedFolders,
            IReadOnlyList<RemoteItem> tree,
            IReadOnlyList<LockRecord> locks)
        {
            var resolver = new VaultPathResolver(newConfig);
            var planned = plannedFolders.Select(VaultPathResolver.Normalize).Where(p => p.Length > 0).ToList();
            var plannedSet = new HashSet<string>(planned, StringComparer.OrdinalIgnoreCase);
            var subteamRoots = newConfig.Subteams.Values
                .SelectMany(s => s.Folders)
                .Select(VaultPathResolver.Normalize)
                .Where(f => f.Length > 0)
                .ToList();

            var existingFolders = tree.Where(i => i.IsFolder && !i.IsTrashed).ToList();
            var existingFiles = tree.Where(i => !i.IsFolder && !i.IsTrashed).ToList();

            var plan = new FolderMigrationPlan { FoldersToCreate = planned };

            bool IsUnderSubteamRoot(string norm) =>
                subteamRoots.Any(r => norm.StartsWith(r + "/", StringComparison.OrdinalIgnoreCase));

            foreach (var folder in existingFolders.OrderByDescending(f => f.RelativePath.Length))
            {
                var normFolder = VaultPathResolver.Normalize(folder.RelativePath);
                if (string.IsNullOrEmpty(normFolder) || resolver.IsSystemPath(normFolder))
                    continue;

                // Yeni yapıdaki klasörler (ve ataları) kalır.
                if (plannedSet.Contains(normFolder) ||
                    plannedSet.Any(p => p.StartsWith(normFolder + "/", StringComparison.OrdinalIgnoreCase)))
                    continue;

                // Yeni bir alt takım klasörünün içindeki klasörler (kullanıcının açtığı alt klasörler, güncel
                // _Versiyonlar arşivi) yeni yapının parçasıdır: dokunulmaz.
                if (IsUnderSubteamRoot(normFolder))
                    continue;

                var prefix = normFolder + "/";
                var filesInside = existingFiles
                    .Where(f => VaultPathResolver.Normalize(f.RelativePath).StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                    .ToList();

                if (filesInside.Count == 0)
                {
                    plan.EmptyOldFoldersToDelete.Add(folder);
                    continue;
                }

                plan.NonEmptyOldFolders.Add(folder);
                foreach (var file in filesInside)
                {
                    if (plan.FilesToRelocateFromOldFolders.Any(x => x.FileId == file.FileId))
                        continue;

                    var norm = VaultPathResolver.Normalize(file.RelativePath);
                    plan.FilesToRelocateFromOldFolders.Add(new FileMovePlanItem
                    {
                        FileId = file.FileId,
                        CurrentRelativePath = norm,
                        IsVersionArchive = resolver.IsVersionArchivePath(norm),
                        TargetFolderRelativePath = SuggestTargetFolderForRelocatedFile(norm, newConfig, preserveSubpath: false)
                    });
                }
            }

            ResolveSkipsAndCollisions(plan, newConfig, existingFiles, locks);
            return plan;
        }

        private static void ResolveSkipsAndCollisions(
            FolderMigrationPlan plan,
            VaultConfig newConfig,
            IReadOnlyList<RemoteItem> existingFiles,
            IReadOnlyList<LockRecord> locks)
        {
            var moving = new HashSet<string>(plan.FilesToRelocateFromOldFolders.Select(m => m.FileId), StringComparer.Ordinal);

            // Taşıma bitince her yolda hangi dosya olacak: taşınmayanlar yerinde kalır.
            var occupied = new HashSet<string>(
                existingFiles.Where(f => !moving.Contains(f.FileId)).Select(f => VaultPathResolver.Normalize(f.RelativePath)),
                StringComparer.OrdinalIgnoreCase);

            string FinalPath(FileMovePlanItem m) =>
                VaultPathResolver.Normalize(m.TargetFolderRelativePath + "/" + Path.GetFileName(m.CurrentRelativePath));

            foreach (var m in plan.FilesToRelocateFromOldFolders.OrderBy(m => m.CurrentRelativePath, StringComparer.OrdinalIgnoreCase))
            {
                var lk = locks.FirstOrDefault(l => string.Equals(l.FileId, m.FileId, StringComparison.Ordinal));
                if (lk != null)
                {
                    m.SkipReason = $"Check-out durumunda ({(string.IsNullOrEmpty(lk.OwnerDisplayName) ? lk.OwnerEmail : lk.OwnerDisplayName)}); önce check-in yapılmalı";
                    occupied.Add(m.CurrentRelativePath);
                    continue;
                }

                if (occupied.Add(FinalPath(m)))
                    continue;

                // Aynı isim çakışıyor (ör. Fasteners/x ve Bearings/x ikisi de 01_Parts'a): eski alt klasör adını koru.
                m.TargetFolderRelativePath = SuggestTargetFolderForRelocatedFile(m.CurrentRelativePath, newConfig, preserveSubpath: true);
                if (occupied.Add(FinalPath(m)))
                    continue;

                m.SkipReason = "Hedef klasörde aynı isimli dosya var";
                occupied.Add(m.CurrentRelativePath);
            }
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
            CancellationToken ct,
            IProgress<string>? progress = null)
        {
            // Aynı anda iki uygulama (ör. düğmeye iki kez basıldı) aynı dosyaları taşımaya çalışıp Drive'da çakışıyordu.
            if (!await ApplyGate.WaitAsync(0, ct).ConfigureAwait(false))
                throw new InvalidOperationException("Klasör yapısı zaten uygulanıyor; bitmesini bekleyin.");
            try
            {
                return await ApplyCoreAsync(config, approvedFolders, cleanEmptyOldFolders, relocateFilesFromOldFolders,
                    localVaultRoot, ct, progress).ConfigureAwait(false);
            }
            finally
            {
                ApplyGate.Release();
            }
        }

        private static readonly SemaphoreSlim ApplyGate = new SemaphoreSlim(1, 1);

        private async Task<FolderMigrationResult> ApplyCoreAsync(
            VaultConfig config,
            IReadOnlyList<string> approvedFolders,
            bool cleanEmptyOldFolders,
            bool relocateFilesFromOldFolders,
            string? localVaultRoot,
            CancellationToken ct,
            IProgress<string>? progress)
        {
            var result = new FolderMigrationResult();
            void Report(string m) => progress?.Report(m);

            Report("Sistem klasörleri ve vault.json kaydediliyor...");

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
                int fi = 0;
                foreach (var folder in approvedFolders)
                {
                    var norm = VaultPathResolver.Normalize(folder);
                    if (string.IsNullOrEmpty(norm))
                        continue;
                    Report($"Klasör oluşturuluyor ({++fi}/{approvedFolders.Count}): {norm}");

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

            // 3) Optional: Safely relocate files from old folders and delete ONLY empty old folders.
            //    İki seçenek bağımsızdır: eskiden taşıma yalnızca "boş klasörleri temizle" de seçiliyse yapılıyordu;
            //    "taşı" işaretli, "temizle" işaretsizken hiçbir dosya taşınmıyordu.
            if (cleanEmptyOldFolders || relocateFilesFromOldFolders)
            {
                Report("Taşınacak dosyalar belirleniyor...");
                var migrationPlan = await AnalyzeFolderMigrationAsync(config, includeDefaultSubfolders: true, ct)
                    .ConfigureAwait(false);

                if (relocateFilesFromOldFolders && migrationPlan.FilesToRelocateFromOldFolders.Count > 0)
                {
                    int mi = 0, mTotal = migrationPlan.FilesToRelocateFromOldFolders.Count;
                    foreach (var skipped in migrationPlan.FilesToRelocateFromOldFolders.Where(m => !m.WillMove))
                    {
                        PdmLog.Info($"Taşınmadı: {skipped.CurrentRelativePath} ({skipped.SkipReason})");
                        result.SkippedFilesCount++;
                        mi++;
                    }

                    // Hedef klasörler önce sırayla oluşturulur: paralel taşımalar aynı klasörü aynı anda oluşturmaya
                    // çalışırsa Drive'da aynı adlı iki klasör doğardı.
                    var toMove = migrationPlan.FilesToRelocateFromOldFolders.Where(m => m.WillMove).ToList();
                    foreach (var folder in toMove.Select(m => m.TargetFolderRelativePath).Distinct(StringComparer.OrdinalIgnoreCase))
                        await _remote.EnsureFolderByPathAsync(folder, ct).ConfigureAwait(false);

                    // Taşımalar 4'erli paralel (her biri ~3-4 sn'lik Drive istekleri; sırayla yüzlerce dosyada dakikalar sürüyordu).
                    int relocated = 0, failedMoves = 0;
                    using (var throttle = new SemaphoreSlim(4, 4))
                    {
                        await Task.WhenAll(toMove.Select(async moveItem =>
                        {
                            await throttle.WaitAsync(ct).ConfigureAwait(false);
                            try
                            {
                                Report($"Dosya taşınıyor ({Interlocked.Increment(ref mi)}/{mTotal}): {Path.GetFileName(moveItem.CurrentRelativePath)}");
                                await _remote.MoveItemToFolderAsync(moveItem.FileId, moveItem.TargetFolderRelativePath, ct)
                                    .ConfigureAwait(false);
                                PdmLog.Info($"Taşındı: {moveItem.CurrentRelativePath} -> {moveItem.TargetFolderRelativePath}/");
                                Interlocked.Increment(ref relocated);
                            }
                            catch (Exception ex) when (!(ex is OperationCanceledException))
                            {
                                // Tek dosya yüzünden tüm geçiş durmasın; eski klasörü dolu kaldığı için silinmez, tekrar çalıştırılabilir.
                                PdmLog.Error($"Taşınamadı: {moveItem.CurrentRelativePath} -> {moveItem.TargetFolderRelativePath}/", ex);
                                Interlocked.Increment(ref failedMoves);
                            }
                            finally
                            {
                                throttle.Release();
                            }
                        })).ConfigureAwait(false);
                    }
                    result.RelocatedFilesCount += relocated;
                    result.SkippedFilesCount += failedMoves;

                    Report("Boşalan eski klasörler belirleniyor...");
                    // Re-analyze after relocating files so newly emptied old folders can be cleaned up
                    migrationPlan = await AnalyzeFolderMigrationAsync(config, includeDefaultSubfolders: true, ct)
                        .ConfigureAwait(false);
                }

                result.ProtectedNonEmptyFoldersCount = migrationPlan.NonEmptyOldFolders.Count;
                int di = 0, dTotal = migrationPlan.EmptyOldFoldersToDelete.Count;
                // Delete empty old folders from deepest to shallowest
                foreach (var oldEmpty in (cleanEmptyOldFolders ? migrationPlan.EmptyOldFoldersToDelete : new List<RemoteItem>())
                    .OrderByDescending(f => f.RelativePath.Count(c => c == '/'))
                    .ThenByDescending(f => f.RelativePath.Length))
                {
                    Report($"Eski boş klasör siliniyor ({++di}/{dTotal}): {oldEmpty.RelativePath}");
                    bool deleted = await _remote.DeleteFolderIfEmptyAsync(oldEmpty.FileId, ct).ConfigureAwait(false);
                    if (deleted)
                        result.DeletedEmptyFoldersCount++;
                    else
                        result.ProtectedNonEmptyFoldersCount++;
                }

                // Also clean empty obsolete directories locally (never deletes any local file!)
                if (cleanEmptyOldFolders && !string.IsNullOrEmpty(localVaultRoot) && Directory.Exists(localVaultRoot))
                {
                    var approvedSet = new HashSet<string>(
                        (approvedFolders ?? Array.Empty<string>()).Select(VaultPathResolver.Normalize),
                        StringComparer.OrdinalIgnoreCase);
                    CleanEmptyLocalDirectories(localVaultRoot!, approvedSet);
                }
            }

            PdmLog.Info($"Klasör yapısı uygulandı: {result.CreatedFoldersCount} klasör oluşturuldu/doğrulandı, " +
                        $"{result.RelocatedFilesCount} dosya taşındı, {result.SkippedFilesCount} dosya taşınmadı, " +
                        $"{result.DeletedEmptyFoldersCount} boş eski klasör silindi, {result.ProtectedNonEmptyFoldersCount} klasör korundu " +
                        $"(temizlik={cleanEmptyOldFolders}, taşıma={relocateFilesFromOldFolders}).");
            return result;
        }

        /// <summary>
        /// Eski yoldaki dosyanın yeni yapıdaki klasörü. Alt takım, yoldaki klasör adlarından bulunur (yeni ad, alt takım
        /// adı veya eski adı: Chassis, Vehicle_Assembly, Powertrain&amp;Drivetrain...).
        /// <paramref name="preserveSubpath"/> true ise tür klasörü yerine eski alt klasör yolu korunur (ad çakışmasında).
        /// </summary>
        internal static string SuggestTargetFolderForRelocatedFile(string oldRelativePath, VaultConfig newConfig, bool preserveSubpath)
        {
            var norm = VaultPathResolver.Normalize(oldRelativePath);
            var segments = norm.Split(new[] { '/' }, StringSplitOptions.RemoveEmptyEntries);
            var dirSegments = segments.Take(Math.Max(0, segments.Length - 1)).ToList();

            for (int i = 0; i < dirSegments.Count; i++)
            {
                var key = StandardVaultLayout.SubteamKeyForFolderName(newConfig, dirSegments[i]);
                if (key == null || !newConfig.Subteams.TryGetValue(key, out var sc))
                    continue;
                var root = sc.Folders.Select(VaultPathResolver.Normalize).FirstOrDefault(f => f.Length > 0);
                if (root == null)
                    continue;

                var rest = dirSegments.Skip(i + 1).ToList();

                // Sürüm arşivi: yeni alt takımın _Versiyonlar klasörüne, arşiv içindeki yapı korunarak.
                var verName = VaultPathResolver.Normalize(newConfig.VersionsFolderName);
                var verIdx = string.IsNullOrEmpty(verName)
                    ? -1
                    : rest.FindIndex(s => string.Equals(s, verName, StringComparison.OrdinalIgnoreCase));
                if (verIdx >= 0)
                    return Join(root, new[] { verName }.Concat(rest.Skip(verIdx + 1)));

                if (preserveSubpath)
                    return Join(root, rest);

                return Join(root, new[] { KindSubfolder(sc, rest, Path.GetFileName(norm)) });
            }

            var season = VaultPathResolver.Normalize(newConfig.SeasonFolder);
            return string.IsNullOrEmpty(season)
                ? "_Korunan_Eski_Dosyalar"
                : $"{season}/_Korunan_Eski_Dosyalar";
        }

        /// <summary>Dosyanın türüne göre alt takımdaki standart klasör; alt takımda öyle bir klasör yoksa boş (alt takım kökü).</summary>
        private static string KindSubfolder(SubteamConfig sc, IReadOnlyList<string> oldSubpath, string fileName)
        {
            // Eski "MainAssembly" gibi ana montaj klasöründen gelenler 00_Master'a.
            if (oldSubpath.Any(s => StandardVaultLayout.MasterFolderNames.Contains(s, StringComparer.OrdinalIgnoreCase)))
            {
                var master = StandardVaultLayout.FindSubfolder(sc, StandardVaultLayout.MasterFolderNames);
                if (master != null)
                    return master;
            }

            IReadOnlyList<string>? names;
            switch (VaultImportPlanner.KindOf(fileName))
            {
                case ImportFileKind.Part: names = StandardVaultLayout.PartFolderNames; break;
                case ImportFileKind.Assembly: names = StandardVaultLayout.AssemblyFolderNames; break;
                case ImportFileKind.Drawing: names = StandardVaultLayout.DrawingFolderNames; break;
                default: names = null; break;
            }
            return names == null ? string.Empty : StandardVaultLayout.FindSubfolder(sc, names) ?? string.Empty;
        }

        private static string Join(string root, IEnumerable<string> parts) =>
            VaultPathResolver.Normalize(string.Join("/", new[] { root }.Concat(parts.Where(p => !string.IsNullOrEmpty(p)))));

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
