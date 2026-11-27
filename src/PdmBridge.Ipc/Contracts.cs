using System;
using System.Collections.Generic;
using PdmBridge.Core.Models;

namespace PdmBridge.Ipc
{
    public enum IpcCommandType
    {
        GetStatus = 0,
        CheckOut = 1,
        CheckIn = 2,
        UndoCheckOut = 3,
        GetLatest = 4,
        Transition = 5,
        GetHistory = 6,
        SyncNow = 7,
        ShowHistoryDialog = 8,
        ShowExplorerWindow = 9
    }

    public sealed class IpcRequest
    {
        public IpcCommandType Command { get; set; }
        public List<string> FilePaths { get; set; } = new List<string>();
        public List<string> ReferencePaths { get; set; } = new List<string>();
        public string Comment { get; set; } = string.Empty;
        public WorkflowAction TransitionAction { get; set; }
    }

    public sealed class IpcFileStatusDto
    {
        public string RelativePath { get; set; } = string.Empty;
        public string FullLocalPath { get; set; } = string.Empty;
        public string FileId { get; set; } = string.Empty;
        public WorkflowState State { get; set; }
        public string StateDisplay => State.ToDisplayText();
        public string Revision { get; set; } = "00";
        public int Version { get; set; } = 1;
        public string LockOwnerEmail { get; set; } = string.Empty;
        public string LockOwnerDisplayName { get; set; } = string.Empty;
        public bool IsLockedByMe { get; set; }
        public bool IsLockedByOther { get; set; }
        public bool IsUpToDate { get; set; } = true;
        public string ApprovedBy { get; set; } = string.Empty;
        public DateTime? ApprovedAtUtc { get; set; }
        public LocalSyncStatus SyncStatus { get; set; }
    }

    public sealed class IpcResponse
    {
        public bool Success { get; set; }
        public string Message { get; set; } = string.Empty;
        public bool IsOffline { get; set; }
        public string CurrentUserEmail { get; set; } = string.Empty;
        public string CurrentUserDisplayName { get; set; } = string.Empty;
        public string LocalVaultRoot { get; set; } = string.Empty;
        public List<IpcFileStatusDto> FileStatuses { get; set; } = new List<IpcFileStatusDto>();
        public List<HistoryEntry> HistoryEntries { get; set; } = new List<HistoryEntry>();
    }

    public static class IpcPipeNames
    {
        public static string GetPipeNameForCurrentUser()
        {
            var user = Environment.UserName ?? "default";
            return $"PdmBridge-{user}";
        }
    }
}
