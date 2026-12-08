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
            // Var olan bir arşiv kopyasının üzerine asla yazılmaz (o sürüm kalıcı olarak kaybolurdu): ilk boş yuva kullanılır.
            var basePath = _pathResolver.GetVersionArchiveFilePath(workingRelativePath, version, revision);
            for (int slot = 1; slot <= MaxArchiveSlots; slot++)
            {
                var archivePath = ArchiveSlotPath(basePath, slot);
                if (await _remote.GetFileByRelativePathAsync(archivePath, ct).ConfigureAwait(false) == null)
                    return await UploadSnapshotAsync(archivePath, contentStream, state, revision, version, userEmail, ct).ConfigureAwait(false);
            }
            throw new IOException($"Sürüm arşivi için boş yer bulunamadı: {basePath}");
        }

        /// <summary>
        /// Check-in'de yeni yüklenen çalışma dosyasının arşiv kopyası: önce Drive'ın sunucu tarafı kopyası denenir (aynı
        /// içeriği ikinci kez yüklemek check-in süresini ikiye katlıyordu). Kopya olmazsa (hedef zaten var / hata) eski
        /// yönteme, yerel dosyanın yüklenmesine düşülür.
        /// </summary>
        public async Task<VersionArchiveResult> SaveVersionSnapshotFromRemoteAsync(
            string workingRelativePath,
            string sourceFileId,
            Func<Stream> openLocalContent,
            WorkflowState state,
            string revision,
            int version,
            string userEmail,
            CancellationToken ct)
        {
            var basePath = _pathResolver.GetVersionArchiveFilePath(workingRelativePath, version, revision);
            for (int attempt = 1; attempt <= MaxArchiveSlots; attempt++)
            {
                var archivePath = ArchiveSlotPath(basePath, attempt);
                try
                {
                    var copy = await _remote.CopyFileToPathAsync(sourceFileId, archivePath, state, revision, version, userEmail, ct)
                        .ConfigureAwait(false);
                    if (copy != null)
                        return new VersionArchiveResult { ArchiveFileId = copy.FileId, ArchiveRelativePath = archivePath };
                    // null: bu yolda zaten bir arşiv kopyası var (ör. yönetici sürüm numarasını geri aldı). Üzerine yazmak
                    // o eski sürümü kalıcı olarak silerdi: bir sonraki boş yuvaya geçilir.
                    Diagnostics.PdmLog.Warn($"Arşiv yolu dolu, yeni yuva kullanılıyor: {archivePath}");
                }
                catch (Exception ex) when (!(ex is OperationCanceledException))
                {
                    Diagnostics.PdmLog.Warn($"Arşiv kopyası Drive'da kopyalanamadı, yükleniyor: {archivePath}", ex);
                    var existing = await _remote.GetFileByRelativePathAsync(archivePath, ct).ConfigureAwait(false);
                    if (existing != null)
                        continue;
                    using var stream = openLocalContent();
                    return await UploadSnapshotAsync(archivePath, stream, state, revision, version, userEmail, ct).ConfigureAwait(false);
                }
            }
            throw new IOException($"Sürüm arşivi için boş yer bulunamadı: {basePath}");
        }

        private const int MaxArchiveSlots = 20;

        /// <summary>1: normal yol (…/v003_R00/ad); 2+: …/v003_R00_2/ad — aynı sürüm numarası ikinci kez kullanılırsa.</summary>
        internal static string ArchiveSlotPath(string basePath, int slot)
        {
            if (slot <= 1)
                return basePath;
            var norm = VaultPathResolver.Normalize(basePath);
            var name = Path.GetFileName(norm);
            var dir = norm.Substring(0, Math.Max(0, norm.Length - name.Length)).TrimEnd('/');
            return $"{dir}_{slot}/{name}";
        }

        private async Task<VersionArchiveResult> UploadSnapshotAsync(string archivePath, Stream contentStream, WorkflowState state,
            string revision, int version, string userEmail, CancellationToken ct)
        {
            if (contentStream.CanSeek)
                contentStream.Position = 0;
            var item = await _remote.CreateOrUpdateFileByPathAsync(archivePath, contentStream, state, revision, version, userEmail, ct)
                .ConfigureAwait(false);
            return new VersionArchiveResult { ArchiveFileId = item.FileId, ArchiveRelativePath = archivePath };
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
