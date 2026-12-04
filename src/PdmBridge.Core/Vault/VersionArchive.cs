using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using PdmBridge.Core.Models;
using PdmBridge.Core.Remote;

namespace PdmBridge.Core.Vault
{
    public sealed class VersionArchiveResult
    {
        public string ArchiveFileId { get; set; } = string.Empty;
        public string ArchiveRelativePath { get; set; } = string.Empty;
    }

    public sealed class VersionArchive
    {
        private readonly IRemoteStore _remote;
        private VaultPathResolver _pathResolver;

        public VersionArchive(IRemoteStore remote, VaultPathResolver pathResolver)
        {
            _remote = remote ?? throw new ArgumentNullException(nameof(remote));
            _pathResolver = pathResolver ?? throw new ArgumentNullException(nameof(pathResolver));
        }

        public void UpdatePathResolver(VaultPathResolver pathResolver)
        {
            _pathResolver = pathResolver ?? throw new ArgumentNullException(nameof(pathResolver));
        }

        public async Task<VersionArchiveResult> SaveVersionSnapshotAsync(
            string workingRelativePath,
            Stream contentStream,
            WorkflowState state,
            string revision,
            int version,
            string userEmail,
            CancellationToken ct)
        {
            var archivePath = _pathResolver.GetVersionArchiveFilePath(workingRelativePath, version, revision);
            if (contentStream.CanSeek)
                contentStream.Position = 0;

            var item = await _remote.CreateOrUpdateFileByPathAsync(
                archivePath,
                contentStream,
                state,
                revision,
                version,
                userEmail,
                ct).ConfigureAwait(false);

            return new VersionArchiveResult
            {
                ArchiveFileId = item.FileId,
                ArchiveRelativePath = archivePath
            };
        }

        public async Task DownloadVersionToFileAsync(
            HistoryEntry versionEntry,
            string destinationFilePath,
            CancellationToken ct)
        {
            string? targetFileId = versionEntry.VersionArchiveFileId;
            if (string.IsNullOrEmpty(targetFileId) && !string.IsNullOrEmpty(versionEntry.VersionArchivePath))
            {
                var found = await _remote.GetFileByRelativePathAsync(versionEntry.VersionArchivePath, ct).ConfigureAwait(false);
                targetFileId = found?.FileId;
            }

            if (string.IsNullOrEmpty(targetFileId))
                throw new FileNotFoundException("Seçilen sürüme ait arşiv kopyası Drive'da bulunamadı.");

            var dir = Path.GetDirectoryName(destinationFilePath);
            if (!string.IsNullOrEmpty(dir))
                Directory.CreateDirectory(dir);

            using var fs = new FileStream(destinationFilePath, FileMode.Create, FileAccess.Write, FileShare.None);
            await _remote.DownloadAsync(targetFileId!, fs, ct).ConfigureAwait(false);
        }

        public async Task<IReadOnlyList<string>> ExportHistoricalAssemblyBundleAsync(
            string assemblyFileId,
            string assemblyRelativePath,
            int targetVersion,
            string outputDirectory,
            CancellationToken ct)
        {
            Directory.CreateDirectory(outputDirectory);
            var exportedFiles = new List<string>();

            var history = await _remote.GetHistoryAsync(assemblyFileId, ct).ConfigureAwait(false);
            var targetEntry = history.FirstOrDefault(h => h.Version == targetVersion && !string.IsNullOrEmpty(h.VersionArchiveFileId))
                              ?? history.FirstOrDefault(h => h.Version == targetVersion);

            if (targetEntry == null)
                throw new InvalidOperationException($"v{targetVersion} sürüm kaydı bulunamadı.");

            var asmOutPath = Path.Combine(outputDirectory, Path.GetFileName(assemblyRelativePath));
            await DownloadVersionToFileAsync(targetEntry, asmOutPath, ct).ConfigureAwait(false);
            exportedFiles.Add(asmOutPath);

            // Sürümün kendi listesi yoksa bugünkü liste değil, o tarihteki parça sürümleri kullanılır.
            var manifest = (await HistoricalReferences.AtVersionAsync(_remote, assemblyFileId, targetVersion, ct).ConfigureAwait(false))?.Manifest;
            if (manifest != null)
            {
                foreach (var dep in manifest.Dependencies)
                {
                    if (string.IsNullOrEmpty(dep.FileId))
                        continue;

                    var depHist = await _remote.GetHistoryAsync(dep.FileId, ct).ConfigureAwait(false);
                    var depEntry = depHist.FirstOrDefault(h => h.Version == dep.Version)
                                   ?? depHist.OrderByDescending(h => h.Version).FirstOrDefault();

                    if (depEntry != null)
                    {
                        var depOutPath = Path.Combine(outputDirectory, Path.GetFileName(dep.RelativePath));
                        await DownloadVersionToFileAsync(depEntry, depOutPath, ct).ConfigureAwait(false);
                        exportedFiles.Add(depOutPath);
                    }
                }
            }

            return exportedFiles;
        }
    }
}
