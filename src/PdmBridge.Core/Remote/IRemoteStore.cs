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
        Task<VaultConfig?> TryLoadVaultConfigAsync(CancellationToken ct);
        Task SaveVaultConfigAsync(VaultConfig config, CancellationToken ct);
        Task<string> EnsureFolderByPathAsync(string relativeFolderPath, CancellationToken ct);

        Task<string> GetStartPageTokenAsync(CancellationToken ct);
        Task<IReadOnlyList<RemoteItem>> ListTreeAsync(CancellationToken ct);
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
            CancellationToken ct);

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

        Task<bool> DeleteFolderIfEmptyAsync(string folderFileId, CancellationToken ct);
        Task MoveItemToFolderAsync(string fileId, string newParentFolderPath, CancellationToken ct);
    }
}
