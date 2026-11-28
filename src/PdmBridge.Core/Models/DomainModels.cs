using System;
using System.Collections.Generic;

namespace PdmBridge.Core.Models
{
    public enum WorkflowState
    {
        Calismada = 0,
        Kontrolde = 1,
        Onaylandi = 2,
        Iptal = 3
    }

    public enum WorkflowAction
    {
        SubmitForReview = 0,
        Approve = 1,
        Reject = 2,
        StartNewRevision = 3,
        MarkObsolete = 4,
        RestoreToWork = 5
    }

    public enum UserRole
    {
        Designer = 0,
        Reviewer = 1,
        Admin = 2
    }

    public enum LocalSyncStatus
    {
        Synced = 0,
        CheckedOutByMe = 1,
        CheckedOutByOther = 2,
        OutOfDate = 3,
        LocalOnly = 4,
        Conflict = 5,
        MissingLocal = 6
    }

    public enum VersionFolderPlacement
    {
        PerSubteam = 0,
        VaultRoot = 1,
        BesideFile = 2
    }

    public static class WorkflowStateExtensions
    {
        public static string ToDisplayText(this WorkflowState state)
        {
            switch (state)
            {
                case WorkflowState.Calismada: return "Çalışmada";
                case WorkflowState.Kontrolde: return "Kontrolde";
                case WorkflowState.Onaylandi: return "Onaylandı";
                case WorkflowState.Iptal: return "İptal";
                default: return state.ToString();
            }
        }

        public static WorkflowState ParseOrDefault(string? value)
        {
            if (string.IsNullOrWhiteSpace(value))
                return WorkflowState.Calismada;

            if (Enum.TryParse<WorkflowState>(value, true, out var parsed))
                return parsed;

            switch (value!.Trim())
            {
                case "Çalışmada": return WorkflowState.Calismada;
                case "Kontrolde": return WorkflowState.Kontrolde;
                case "Onaylandı": return WorkflowState.Onaylandi;
                case "İptal": return WorkflowState.Iptal;
                default: return WorkflowState.Calismada;
            }
        }
    }

    public sealed class UserIdentity
    {
        public string Email { get; set; } = string.Empty;
        public string DisplayName { get; set; } = string.Empty;
        public string MachineName { get; set; } = Environment.MachineName;

        public string EffectiveName =>
            string.IsNullOrWhiteSpace(DisplayName) ? Email : DisplayName;
    }

    public sealed class RegisteredUserRecord
    {
        public string Email { get; set; } = string.Empty;
        public string DisplayName { get; set; } = string.Empty;
        public string MachineName { get; set; } = string.Empty;
        public DateTime LastLoginUtc { get; set; } = DateTime.UtcNow;
    }

    public sealed class RemoteItem
    {
        public string FileId { get; set; } = string.Empty;
        public string Name { get; set; } = string.Empty;
        public string ParentId { get; set; } = string.Empty;
        public string RelativePath { get; set; } = string.Empty;
        public bool IsFolder { get; set; }
        public bool IsTrashed { get; set; }
        public string Md5Checksum { get; set; } = string.Empty;
        public long Size { get; set; }
        public DateTime ModifiedTimeUtc { get; set; }
        public string HeadRevisionId { get; set; } = string.Empty;

        public WorkflowState State { get; set; } = WorkflowState.Calismada;
        public string Revision { get; set; } = "00";
        public int Version { get; set; } = 1;
        public string LastCheckInBy { get; set; } = string.Empty;
        public string ApprovedBy { get; set; } = string.Empty;
        public DateTime? ApprovedAtUtc { get; set; }
    }

    public sealed class RemoteRevision
    {
        public string Id { get; set; } = string.Empty;
        public string Md5Checksum { get; set; } = string.Empty;
        public DateTime ModifiedTimeUtc { get; set; }
        public long Size { get; set; }
    }

    public sealed class ChangeBatch
    {
        public string NextPageToken { get; set; } = string.Empty;
        public List<RemoteItem> ChangedItems { get; set; } = new List<RemoteItem>();
        public List<string> RemovedFileIds { get; set; } = new List<string>();

        /// <summary>Kilit klasöründe değişiklik olduysa (veya emin olunamıyorsa) true.</summary>
        public bool LocksChanged { get; set; }

        public bool HasChanges => ChangedItems.Count > 0 || RemovedFileIds.Count > 0;
    }

    public sealed class LockRecord
    {
        public string LockId { get; set; } = string.Empty;
        public string FileId { get; set; } = string.Empty;
        public string RelativePath { get; set; } = string.Empty;
        public string OwnerEmail { get; set; } = string.Empty;
        public string OwnerDisplayName { get; set; } = string.Empty;
        public string MachineName { get; set; } = string.Empty;
        public DateTime CreatedTimeUtc { get; set; }
    }

    public sealed class VaultFile
    {
        public string FileId { get; set; } = string.Empty;
        public string RelativePath { get; set; } = string.Empty;
        public string BaseRevisionId { get; set; } = string.Empty;
        public string RemoteRevisionId { get; set; } = string.Empty;
        public string Md5 { get; set; } = string.Empty;
        public long LocalMtimeTicks { get; set; }
        public long Size { get; set; }

        public string LockId { get; set; } = string.Empty;
        public string LockOwnerEmail { get; set; } = string.Empty;
        public string LockOwnerDisplayName { get; set; } = string.Empty;
        public string LockMachine { get; set; } = string.Empty;

        public WorkflowState State { get; set; } = WorkflowState.Calismada;
        public string Revision { get; set; } = "00";
        public int Version { get; set; } = 1;
        public string LastCheckInBy { get; set; } = string.Empty;
        public string ApprovedBy { get; set; } = string.Empty;
        public DateTime? ApprovedAtUtc { get; set; }
        public DateTime LastUpdatedUtc { get; set; }

        public LocalSyncStatus Status { get; set; } = LocalSyncStatus.Synced;

        public bool IsLocked => !string.IsNullOrWhiteSpace(LockOwnerEmail);

        public bool IsLockedBy(string email) =>
            !string.IsNullOrWhiteSpace(LockOwnerEmail) &&
            string.Equals(LockOwnerEmail.Trim(), email?.Trim(), StringComparison.OrdinalIgnoreCase);

        public string FormattedRevVer => $"Rev {Revision} · v{Version}";

        public VaultFile Clone() => (VaultFile)MemberwiseClone();
    }

    public sealed class HistoryEntry
    {
        public DateTime TimestampUtc { get; set; } = DateTime.UtcNow;
        public string EventType { get; set; } = "CheckIn";
        public int Version { get; set; }
        public string Revision { get; set; } = "00";
        public WorkflowState FromState { get; set; }
        public WorkflowState ToState { get; set; }
        public string UserEmail { get; set; } = string.Empty;
        public string UserDisplayName { get; set; } = string.Empty;
        public string Comment { get; set; } = string.Empty;
        public string DriveRevisionId { get; set; } = string.Empty;
        public string VersionArchiveFileId { get; set; } = string.Empty;
        public string VersionArchivePath { get; set; } = string.Empty;
    }

    public sealed class FileReferenceRecord
    {
        public string FileId { get; set; } = string.Empty;
        public string RelativePath { get; set; } = string.Empty;
        public int Version { get; set; }
        public string Revision { get; set; } = "00";
        /// <summary>
        /// Montajda kaç adet kullanıldığı (tüm seviyeler, bastırılmış bileşenler hariç; alt montaj 3 kez ve içinde
        /// parça 2 kez varsa 6). 0: bilinmiyor (adet kaydından önceki check-in'ler ya da montaj açık değilken).
        /// </summary>
        public int Quantity { get; set; }
    }

    public sealed class AssemblyReferenceManifest
    {
        public string ParentFileId { get; set; } = string.Empty;
        public string ParentRelativePath { get; set; } = string.Empty;
        public int ParentVersion { get; set; }
        public string ParentRevision { get; set; } = "00";
        public DateTime UpdatedUtc { get; set; } = DateTime.UtcNow;
        public List<FileReferenceRecord> Dependencies { get; set; } = new List<FileReferenceRecord>();
    }
}
