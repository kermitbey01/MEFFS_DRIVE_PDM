using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using PdmBridge.Core.Diagnostics;
using PdmBridge.Core.Remote;

namespace PdmBridge.Core.Vault
{
    public sealed class BackupManifest
    {
        public DateTime CreatedUtc { get; set; } = DateTime.UtcNow;
        public string SeasonFolder { get; set; } = string.Empty;
        public bool IncludesVersionArchive { get; set; }
        public int TotalFileCount { get; set; }
        public long TotalSizeBytes { get; set; }
        public List<string> BackedUpFiles { get; set; } = new List<string>();
    }

    public sealed class BackupResult
    {
        public string BackupZipPath { get; set; } = string.Empty;
        public int FileCount { get; set; }
        public long TotalBytes { get; set; }
    }

    public sealed class VaultBackupService
    {
        private readonly IRemoteStore _remote;

        public VaultBackupService(IRemoteStore remote)
        {
            _remote = remote ?? throw new ArgumentNullException(nameof(remote));
        }

        public async Task<BackupResult> CreateFullBackupZipAsync(
            string backupDestinationFolder,
            VaultConfig config,
            string? localVaultRoot,
            bool includeVersionArchives,
            int maxBackupsToKeep,
            CancellationToken ct)
        {
            if (string.IsNullOrWhiteSpace(backupDestinationFolder))
                throw new ArgumentException("Yedekleme klasörü boş olamaz.", nameof(backupDestinationFolder));

            Directory.CreateDirectory(backupDestinationFolder);

            var resolver = new VaultPathResolver(config);
            var tree = await _remote.ListTreeAsync(ct).ConfigureAwait(false);
            var remoteFiles = tree.Where(f => !f.IsFolder && !f.IsTrashed).ToList();

            var stamp = DateTime.Now.ToString("yyyy-MM-dd_HHmmss");
            var safeSeason = string.IsNullOrWhiteSpace(config.SeasonFolder) ? "Vault" : config.SeasonFolder.Replace('/', '_');
            var zipFileName = $"PDM_Kasa_Yedek_{safeSeason}_{stamp}.zip";
            var zipFullPath = Path.Combine(backupDestinationFolder, zipFileName);

            var manifest = new BackupManifest
            {
                CreatedUtc = DateTime.UtcNow,
                SeasonFolder = config.SeasonFolder,
                IncludesVersionArchive = includeVersionArchives
            };

            // Önce geçici adla yazılır, tamamlanınca asıl adı alır. Yarıda kalan (hata / iptal) yedek "PDM_Kasa_Yedek_*.zip"
            // gibi görünüp eski yedekleri döndürürken sağlam bir yedeğin silinmesine yol açıyordu.
            var partialPath = zipFullPath + ".partial";
            try
            {
            using (var fs = new FileStream(partialPath, FileMode.Create, FileAccess.ReadWrite, FileShare.None))
            using (var zip = new ZipArchive(fs, ZipArchiveMode.Create, leaveOpen: false))
            {
                foreach (var rf in remoteFiles)
                {
                    ct.ThrowIfCancellationRequested();
                    var rel = VaultPathResolver.Normalize(rf.RelativePath);
                    if (string.IsNullOrEmpty(rel))
                        continue;

                    if (!includeVersionArchives && resolver.IsVersionArchivePath(rel))
                        continue;

                    var entry = zip.CreateEntry(rel, CompressionLevel.Optimal);
                    using var entryStream = entry.Open();

                    // Use local disk copy if present and matches size, otherwise download directly from Drive
                    string? localCandidate = !string.IsNullOrWhiteSpace(localVaultRoot)
                        ? Path.Combine(localVaultRoot!, rel.Replace('/', Path.DirectorySeparatorChar))
                        : null;

                    // Yerel kopya yalnızca salt-okunursa (değiştirilmemiş kasa kopyası) kullanılır: check-out'ta düzenlenmiş
                    // dosyanın boyutu tesadüfen aynıysa yedek kasadakini değil yereldeki yarım işi içerirdi.
                    FileInfo? localInfo = localCandidate != null && File.Exists(localCandidate) ? new FileInfo(localCandidate) : null;
                    if (localInfo != null && localInfo.IsReadOnly && localInfo.Length == rf.Size)
                    {
                        using var localFs = new FileStream(localCandidate, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                        await localFs.CopyToAsync(entryStream, 81920, ct).ConfigureAwait(false);
                    }
                    else
                    {
                        await _remote.DownloadAsync(rf.FileId, entryStream, ct).ConfigureAwait(false);
                    }

                    manifest.TotalFileCount++;
                    manifest.TotalSizeBytes += rf.Size;
                    manifest.BackedUpFiles.Add(rel);
                }

                // Also back up any LocalOnly files not yet uploaded to Drive
                if (!string.IsNullOrWhiteSpace(localVaultRoot) && Directory.Exists(localVaultRoot))
                {
                    var rootFull = Path.GetFullPath(localVaultRoot!)
                        .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                    var backedSet = new HashSet<string>(manifest.BackedUpFiles, StringComparer.OrdinalIgnoreCase);

                    foreach (var localPath in Directory.EnumerateFiles(rootFull, "*", SearchOption.AllDirectories))
                    {
                        if (localPath.EndsWith(".pdmtemp", StringComparison.OrdinalIgnoreCase))
                            continue;

                        var rel = VaultPathResolver.Normalize(localPath.Substring(rootFull.Length + 1));
                        if (backedSet.Contains(rel) || resolver.IsIgnored(rel))
                            continue;

                        var fi = new FileInfo(localPath);
                        var entry = zip.CreateEntry(rel, CompressionLevel.Optimal);
                        using var entryStream = entry.Open();
                        using var localFs = new FileStream(localPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                        await localFs.CopyToAsync(entryStream, 81920, ct).ConfigureAwait(false);

                        manifest.TotalFileCount++;
                        manifest.TotalSizeBytes += fi.Length;
                        manifest.BackedUpFiles.Add(rel);
                    }
                }

                var manifestEntry = zip.CreateEntry("backup-manifest.json", CompressionLevel.Optimal);
                using (var mStream = manifestEntry.Open())
                {
                    var jsonBytes = Encoding.UTF8.GetBytes(
                        JsonSerializer.Serialize(manifest, new JsonSerializerOptions { WriteIndented = true }));
                    await mStream.WriteAsync(jsonBytes, 0, jsonBytes.Length, ct).ConfigureAwait(false);
                }
            }
            File.Move(partialPath, zipFullPath);
            }
            catch
            {
                try { if (File.Exists(partialPath)) File.Delete(partialPath); } catch (IOException) { /* bir sonraki yedekte üzerine yazılır */ }
                throw;
            }

            if (maxBackupsToKeep > 0)
            {
                RotateOldBackups(backupDestinationFolder, maxBackupsToKeep);
            }

            return new BackupResult
            {
                BackupZipPath = zipFullPath,
                FileCount = manifest.TotalFileCount,
                TotalBytes = manifest.TotalSizeBytes
            };
        }

        private static void RotateOldBackups(string folder, int maxKeep)
        {
            try
            {
                var existing = new DirectoryInfo(folder)
                    .GetFiles("PDM_Kasa_Yedek_*.zip")
                    .OrderByDescending(f => f.CreationTimeUtc)
                    .Skip(maxKeep)
                    .ToList();

                foreach (var old in existing)
                {
                    old.Delete();
                }
            }
            catch (Exception ex)
            {
                PdmLog.Warn($"Eski yedekler temizlenemedi: {folder}", ex);
            }
        }
    }
}
