using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using PdmBridge.Core.Models;
using PdmBridge.Core.Vault;

namespace PdmBridge.Core.Remote
{
    public interface IRemoteStore
    {
        /// <summary>
        /// Sunucu (Google Drive) saatine göre şimdiki zaman. Drive'a yazılan her zaman damgası (geçmiş,
        /// onay tarihi, kilit) bununla alınır; böylece saati yanlış olan bir bilgisayar sırayı/kayıtları bozamaz.
        /// </summary>
        DateTime ServerUtcNow { get; }

        Task<VaultConfig?> TryLoadVaultConfigAsync(CancellationToken ct);
        Task SaveVaultConfigAsync(VaultConfig config, CancellationToken ct);
        Task<string> EnsureFolderByPathAsync(string relativeFolderPath, CancellationToken ct);

        Task<string> GetStartPageTokenAsync(CancellationToken ct);
        /// <summary>Drive'daki ağacı baştan listeler (pahalı) ve bellek içi ağaç önbelleğini yeniler.</summary>
        Task<IReadOnlyList<RemoteItem>> ListTreeAsync(CancellationToken ct);

        /// <summary>
        /// Önbellekteki ağacı döndürür; önbellek boşsa bir kez <see cref="ListTreeAsync"/> çağırır.
        /// Önbellek <see cref="GetChangesAsync"/> ile artımlı güncellenir.
        /// </summary>
        Task<IReadOnlyList<RemoteItem>> GetCachedTreeAsync(CancellationToken ct);

        /// <summary>Changes feed'ini okur ve ağaç önbelleğine uygular. Tüm ağacı listelemez.</summary>
        Task<ChangeBatch> GetChangesAsync(string pageToken, CancellationToken ct);

        Task<RemoteItem?> GetFileItemAsync(string fileId, CancellationToken ct);
        Task<RemoteItem?> GetFileByRelativePathAsync(string relativePath, CancellationToken ct);
        Task<RemoteRevision> GetHeadRevisionAsync(string fileId, CancellationToken ct);

        Task DownloadAsync(string fileId, Stream target, CancellationToken ct);
        Task<RemoteItem> UploadNewRevisionAsync(
            string fileId,
            Stream content,
            WorkflowState state,
            string revision,
            int version,
            string checkInByEmail,
            CancellationToken ct);

        /// <summary>
        /// Drive'daki dosyanın sunucu tarafı kopyasını hedef yola oluşturur (içerik yeniden yüklenmez; boyuttan bağımsız tek
        /// istek). Hedef yolda zaten dosya varsa hiçbir şey yapmaz ve null döner (çağıran yüklemeyle günceller).
        /// </summary>
        Task<RemoteItem?> CopyFileToPathAsync(
            string sourceFileId,
            string targetRelativePath,
            WorkflowState state,
            string revision,
            int version,
            string checkInByEmail,
            CancellationToken ct);

        Task<RemoteItem> CreateOrUpdateFileByPathAsync(
            string relativePath,
            Stream content,
            WorkflowState state,
            string revision,
            int version,
            string checkInByEmail,
            CancellationToken ct);

        Task<RemoteItem> UpdateMetadataAsync(
            string fileId,
            WorkflowState state,
            string revision,
            int version,
            string? checkInByEmail,
            string? approvedByEmail,
            DateTime? approvedAtUtc,
            CancellationToken ct,
            string? rejectedFor = null);

        /// <summary>Dosyanın açıklamasını (Drive dosya açıklaması) değiştirir; içerik ve PDM bilgileri değişmez.</summary>
        Task<RemoteItem> UpdateDescriptionAsync(string fileId, string description, CancellationToken ct);

        Task<IReadOnlyList<LockRecord>> ListLocksAsync(string fileId, CancellationToken ct);
        Task<IReadOnlyList<LockRecord>> ListAllLocksAsync(CancellationToken ct);
        Task<LockRecord> CreateLockAsync(string fileId, string relativePath, UserIdentity who, CancellationToken ct);
        Task DeleteLockAsync(string lockId, CancellationToken ct);

        Task<IReadOnlyList<HistoryEntry>> GetHistoryAsync(string fileId, CancellationToken ct);
        Task AppendHistoryAsync(string fileId, HistoryEntry entry, CancellationToken ct);

        Task<AssemblyReferenceManifest?> GetReferenceManifestAsync(string fileId, int? version, CancellationToken ct);
        Task SaveReferenceManifestAsync(AssemblyReferenceManifest manifest, CancellationToken ct);

        Task RegisterUserAsync(UserIdentity user, CancellationToken ct);
        Task<IReadOnlyList<RegisteredUserRecord>> ListRegisteredUsersAsync(CancellationToken ct);

        /// <summary>
        /// Bu yolda boş bir işaret dosyası oluşturarak rezerve eder (parça numarası). Aynı adla başka biri de oluşturduysa
        /// ilk oluşturan kazanır; kaybeden kendi dosyasını siler ve false alır.
        /// </summary>
        Task<bool> TryReserveAsync(string relativePath, string owner, CancellationToken ct);

        /// <summary>Dosyanın adını değiştirir (klasörü ve FileId'si aynı kalır).</summary>
        Task RenameItemAsync(string fileId, string newName, CancellationToken ct);

        /// <summary>Bir xlsx'i kasada Google Sheet'e dönüştürerek yükler (aynı adlı varsa yeni kopya oluşturur).</summary>
        Task<RemoteItem> UploadAsGoogleSheetAsync(string folderPath, string name, byte[] xlsx, CancellationToken ct);

        /// <summary>Google Sheet'i xlsx olarak indirir (xlsx dosyasıysa olduğu gibi). Bilinmeyen dosyada null.</summary>
        Task<byte[]?> DownloadSpreadsheetAsXlsxAsync(string fileId, CancellationToken ct);

        Task<bool> DeleteFolderIfEmptyAsync(string folderFileId, CancellationToken ct);
        Task MoveItemToFolderAsync(string fileId, string newParentFolderPath, CancellationToken ct);
    }
}
