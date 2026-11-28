using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using PdmBridge.Core.Models;
using PdmBridge.Core.Remote;
using PdmBridge.Core.State;
using PdmBridge.Core.Sync;
using PdmBridge.Core.Vault;

namespace PdmBridge.Core.Workflow
{
    public enum TransitionOutcome
    {
        Success = 0,
        FileLocked = 1,
        InvalidStateTransition = 2,
        UnauthorizedRole = 3,
        SelfApprovalBlocked = 4,
        UnapprovedDependencies = 5,
        NotFound = 6
    }

    public sealed class TransitionResult
    {
        public TransitionOutcome Outcome { get; set; }
        public VaultFile? UpdatedFile { get; set; }
        public List<string> UnapprovedDependencyPaths { get; set; } = new List<string>();
        public string Message { get; set; } = string.Empty;

        public bool IsSuccess => Outcome == TransitionOutcome.Success;
    }

    public sealed class WorkflowEngine
    {
        private readonly IRemoteStore _remote;
        private readonly LocalStateDb _db;
        private readonly VersionArchive _versionArchive;
        private readonly string _localVaultRoot;
        private UserIdentity _identity;
        private VaultConfig _config;
        private RoleResolver _roleResolver;
        private TimeSpan _settleDelay;

        public WorkflowEngine(
            IRemoteStore remote,
            LocalStateDb db,
            VersionArchive versionArchive,
            string localVaultRoot,
            UserIdentity identity,
            VaultConfig config,
            TimeSpan? settleDelay = null)
        {
            _remote = remote ?? throw new ArgumentNullException(nameof(remote));
            _db = db ?? throw new ArgumentNullException(nameof(db));
            _versionArchive = versionArchive ?? throw new ArgumentNullException(nameof(versionArchive));
            _localVaultRoot = localVaultRoot ?? throw new ArgumentNullException(nameof(localVaultRoot));
            _identity = identity ?? throw new ArgumentNullException(nameof(identity));
            _config = config ?? VaultConfig.CreateDefault();
            _roleResolver = new RoleResolver(_config);
            _settleDelay = settleDelay ?? TimeSpan.FromMilliseconds(config?.SettleDelayMs ?? 1500);
        }

        public void UpdateConfiguration(VaultConfig config, UserIdentity? identity = null)
        {
            _config = config ?? throw new ArgumentNullException(nameof(config));
            _roleResolver = new RoleResolver(_config);
            _settleDelay = TimeSpan.FromMilliseconds(_config.SettleDelayMs);
            if (identity != null)
                _identity = identity;
        }

        public async Task<TransitionResult> ExecuteTransitionAsync(
            string relativePath,
            WorkflowAction action,
            string comment,
            IReadOnlyCollection<string>? batchPathsBeingApprovedTogether,
            CancellationToken ct)
        {
            var norm = VaultPathResolver.Normalize(relativePath);
            var vf = _db.GetByRelativePath(norm);
            if (vf == null || string.IsNullOrEmpty(vf.FileId))
            {
                return new TransitionResult
                {
                    Outcome = TransitionOutcome.NotFound,
                    Message = $"Dosya henüz kasada değil: {norm}"
                };
            }

            // Birbirinden bağımsız iki ön sorgu paralel: her Drive isteği ~0,3-0,8 sn sürüyor.
            var existingLocksTask = _remote.ListLocksAsync(vf.FileId, ct);
            var remoteItemTask = _remote.GetFileItemAsync(vf.FileId, ct);
            await Task.WhenAll(existingLocksTask, remoteItemTask).ConfigureAwait(false);

            // Acquire short transaction lock using the same 2-step lock mechanism to prevent concurrent transitions
            var existingLocks = existingLocksTask.Result;
            if (existingLocks.Count > 0)
            {
                var holder = existingLocks.OrderBy(l => l.CreatedTimeUtc).First();
                return new TransitionResult
                {
                    Outcome = TransitionOutcome.FileLocked,
                    Message = $"Dosya '{holder.OwnerDisplayName}' tarafından check-out edilmiş durumda. Geçişten önce check-in yapılmalı."
                };
            }

            var remoteItem = remoteItemTask.Result;
            if (remoteItem == null)
            {
                return new TransitionResult
                {
                    Outcome = TransitionOutcome.NotFound,
                    Message = $"Drive dosyası bulunamadı: {norm}"
                };
            }

            var fromState = remoteItem.State;
            var role = _roleResolver.GetRoleForPath(_identity.Email, norm);

            // Validate role & target state
            if (!TryValidateTransition(fromState, action, role, out var toState, out var errorMsg))
            {
                return new TransitionResult
                {
                    Outcome = role == UserRole.Designer &&
                              (action == WorkflowAction.Approve || action == WorkflowAction.Reject ||
                               action == WorkflowAction.StartNewRevision || action == WorkflowAction.MarkObsolete ||
                               action == WorkflowAction.RestoreToWork)
                        ? TransitionOutcome.UnauthorizedRole
                        : TransitionOutcome.InvalidStateTransition,
                    Message = errorMsg
                };
            }

            // Self-approval check when approving
            if (action == WorkflowAction.Approve)
            {
                bool enforceSelfApprovalCheck = role == UserRole.Reviewer
                    ? !_config.SelfApprovalAllowed
                    : !_config.AdminSelfApprovalAllowed;

                if (enforceSelfApprovalCheck)
                {
                    bool checkedInByMe = await DidUserCheckInSinceLastApprovalAsync(vf.FileId, remoteItem.LastCheckInBy, _identity.Email, ct)
                        .ConfigureAwait(false);

                    if (checkedInByMe)
                    {
                        return new TransitionResult
                        {
                            Outcome = TransitionOutcome.SelfApprovalBlocked,
                            Message = "Son onaydan bu yana bu dosyaya check-in yaptığınız için kendi dosyanızı onaylayamazsınız."
                        };
                    }
                }

                // Reference check for assemblies & drawings
                var unapproved = await FindUnapprovedDependenciesAsync(
                    vf.FileId,
                    remoteItem.Version,
                    batchPathsBeingApprovedTogether,
                    ct).ConfigureAwait(false);

                if (unapproved.Count > 0)
                {
                    return new TransitionResult
                    {
                        Outcome = TransitionOutcome.UnapprovedDependencies,
                        UnapprovedDependencyPaths = unapproved,
                        Message = $"Onaylanmamış alt referanslar var ({string.Join(", ", unapproved)}). Önce alt parçalar onaylanmalı veya birlikte seçilmelidir."
                    };
                }
            }

            // Acquire transition lock on Drive
            var txLock = await _remote.CreateLockAsync(vf.FileId, norm, _identity, ct).ConfigureAwait(false);
            bool txLockReleased = false;
            try
            {
                if (_settleDelay > TimeSpan.Zero)
                    await Task.Delay(_settleDelay, ct).ConfigureAwait(false);

                var allLocks = await _remote.ListLocksAsync(vf.FileId, ct).ConfigureAwait(false);
                var winner = allLocks
                    .OrderBy(l => l.CreatedTimeUtc)
                    .ThenBy(l => l.LockId, StringComparer.Ordinal)
                    .FirstOrDefault() ?? txLock;

                if (!string.Equals(winner.LockId, txLock.LockId, StringComparison.Ordinal))
                {
                    return new TransitionResult
                    {
                        Outcome = TransitionOutcome.FileLocked,
                        Message = $"Başka bir kullanıcı ({winner.OwnerDisplayName}) aynı anda işlem yapıyor."
                    };
                }

                var newRevision = action == WorkflowAction.Approve
                    ? RevisionScheme.NextRevision(remoteItem.Revision, _config.RevisionScheme)
                    : remoteItem.Revision;

                string? approvedBy = action == WorkflowAction.Approve ? _identity.Email : remoteItem.ApprovedBy;
                DateTime? approvedAt = action == WorkflowAction.Approve ? _remote.ServerUtcNow : remoteItem.ApprovedAtUtc;

                var updatedRemote = await _remote.UpdateMetadataAsync(
                    vf.FileId,
                    toState,
                    newRevision,
                    remoteItem.Version,
                    remoteItem.LastCheckInBy,
                    approvedBy,
                    approvedAt,
                    ct).ConfigureAwait(false);

                // When approved, also save a tagged snapshot (vNNN_R01) in the subteam's _Versiyonlar folder
                string archiveFileId = string.Empty;
                string archivePath = string.Empty;
                var fullLocalPath = Path.Combine(_localVaultRoot, norm.Replace('/', Path.DirectorySeparatorChar));
                if (action == WorkflowAction.Approve && File.Exists(fullLocalPath))
                {
                    using var fs = new FileStream(fullLocalPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                    var snap = await _versionArchive.SaveVersionSnapshotAsync(
                        norm,
                        fs,
                        toState,
                        newRevision,
                        remoteItem.Version,
                        _identity.Email,
                        ct).ConfigureAwait(false);
                    archiveFileId = snap.ArchiveFileId;
                    archivePath = snap.ArchiveRelativePath;
                }

                // Durum Drive'da güncellendi; geçmiş kaydını yazmak ile geçiş kilidini bırakmak birbirinden
                // bağımsız, paralel yapılır (kullanıcı iki ardışık Drive isteğini beklemesin).
                var appendHistoryTask = _remote.AppendHistoryAsync(vf.FileId, new HistoryEntry
                {
                    TimestampUtc = _remote.ServerUtcNow,
                    EventType = "StateTransition",
                    Version = remoteItem.Version,
                    Revision = newRevision,
                    FromState = fromState,
                    ToState = toState,
                    UserEmail = _identity.Email,
                    UserDisplayName = _identity.EffectiveName,
                    Comment = string.IsNullOrWhiteSpace(comment)
                        ? $"{fromState.ToDisplayText()} -> {toState.ToDisplayText()}"
                        : comment,
                    DriveRevisionId = updatedRemote.HeadRevisionId,
                    VersionArchiveFileId = archiveFileId,
                    VersionArchivePath = archivePath
                }, ct);
                var releaseLockTask = _remote.DeleteLockAsync(txLock.LockId, ct);
                txLockReleased = true;
                await Task.WhenAll(appendHistoryTask, releaseLockTask).ConfigureAwait(false);

                if (File.Exists(fullLocalPath))
                    SyncEngine.SetFileReadOnly(fullLocalPath, true);

                vf.State = toState;
                vf.Revision = newRevision;
                vf.Version = remoteItem.Version;
                vf.ApprovedBy = approvedBy ?? string.Empty;
                vf.ApprovedAtUtc = approvedAt;
                vf.LockId = string.Empty;
                vf.LockOwnerEmail = string.Empty;
                vf.LockOwnerDisplayName = string.Empty;
                vf.Status = LocalSyncStatus.Synced;
                _db.UpsertFile(vf);

                return new TransitionResult
                {
                    Outcome = TransitionOutcome.Success,
                    UpdatedFile = vf,
                    Message = $"Durum güncellendi: {toState.ToDisplayText()} ({vf.FormattedRevVer})"
                };
            }
            finally
            {
                if (!txLockReleased)
                    await _remote.DeleteLockAsync(txLock.LockId, ct).ConfigureAwait(false);
            }
        }

        private static bool TryValidateTransition(
            WorkflowState fromState,
            WorkflowAction action,
            UserRole role,
            out WorkflowState toState,
            out string errorMessage)
        {
            toState = fromState;
            errorMessage = string.Empty;

            switch (action)
            {
                case WorkflowAction.SubmitForReview:
                    if (fromState != WorkflowState.Calismada)
                    {
                        errorMessage = $"Yalnızca 'Çalışmada' durumundaki dosyalar kontrole gönderilebilir (mevcut: {fromState.ToDisplayText()}).";
                        return false;
                    }
                    toState = WorkflowState.Kontrolde;
                    return true;

                case WorkflowAction.Approve:
                    if (role != UserRole.Reviewer && role != UserRole.Admin)
                    {
                        errorMessage = "Bu alt takım klasöründe onay verme yetkiniz yok (Kontrolcü veya Yönetici olmalısınız).";
                        return false;
                    }
                    if (fromState != WorkflowState.Kontrolde)
                    {
                        errorMessage = $"Yalnızca 'Kontrolde' durumundaki dosyalar onaylanabilir (mevcut: {fromState.ToDisplayText()}).";
                        return false;
                    }
                    toState = WorkflowState.Onaylandi;
                    return true;

                case WorkflowAction.Reject:
                    if (role != UserRole.Reviewer && role != UserRole.Admin)
                    {
                        errorMessage = "Bu alt takım klasöründe reddetme yetkiniz yok (Kontrolcü veya Yönetici olmalısınız).";
                        return false;
                    }
                    if (fromState != WorkflowState.Kontrolde)
                    {
                        errorMessage = "Yalnızca 'Kontrolde' durumundaki dosyalar reddedilebilir.";
                        return false;
                    }
                    toState = WorkflowState.Calismada;
                    return true;

                case WorkflowAction.StartNewRevision:
                    if (role != UserRole.Reviewer && role != UserRole.Admin)
                    {
                        errorMessage = "Yeni revizyon başlatma yetkiniz yok (Kontrolcü veya Yönetici olmalısınız).";
                        return false;
                    }
                    if (fromState != WorkflowState.Onaylandi)
                    {
                        errorMessage = "Yalnızca 'Onaylandı' durumundaki dosyalar için yeni revizyon başlatılabilir.";
                        return false;
                    }
                    toState = WorkflowState.Calismada;
                    return true;

                case WorkflowAction.MarkObsolete:
                    if (role != UserRole.Admin)
                    {
                        errorMessage = "Dosyayı iptal etme (Obsolete) işlemini yalnızca Yöneticiler yapabilir.";
                        return false;
                    }
                    if (fromState != WorkflowState.Calismada && fromState != WorkflowState.Onaylandi)
                    {
                        errorMessage = "Dosya yalnızca 'Çalışmada' veya 'Onaylandı' durumundayken iptal edilebilir.";
                        return false;
                    }
                    toState = WorkflowState.Iptal;
                    return true;

                case WorkflowAction.RestoreToWork:
                    if (role != UserRole.Admin)
                    {
                        errorMessage = "İptal edilmiş dosyayı geri alma işlemini yalnızca Yöneticiler yapabilir.";
                        return false;
                    }
                    if (fromState != WorkflowState.Iptal)
                    {
                        errorMessage = "Yalnızca 'İptal' durumundaki dosyalar geri alınabilir.";
                        return false;
                    }
                    toState = WorkflowState.Calismada;
                    return true;

                default:
                    errorMessage = "Bilinmeyen durum geçişi.";
                    return false;
            }
        }

        private async Task<bool> DidUserCheckInSinceLastApprovalAsync(
            string fileId,
            string lastCheckInBy,
            string userEmail,
            CancellationToken ct)
        {
            if (string.Equals(lastCheckInBy?.Trim(), userEmail?.Trim(), StringComparison.OrdinalIgnoreCase))
                return true;

            var history = await _remote.GetHistoryAsync(fileId, ct).ConfigureAwait(false);
            foreach (var entry in history.OrderByDescending(h => h.TimestampUtc))
            {
                if (entry.EventType == "StateTransition" && entry.ToState == WorkflowState.Onaylandi)
                    break; // Reached previous approval boundary

                if (entry.EventType == "CheckIn" &&
                    string.Equals(entry.UserEmail?.Trim(), userEmail?.Trim(), StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }

            return false;
        }

        private async Task<List<string>> FindUnapprovedDependenciesAsync(
            string fileId,
            int version,
            IReadOnlyCollection<string>? batchApprovedPaths,
            CancellationToken ct)
        {
            var result = new List<string>();
            var manifest = await _remote.GetReferenceManifestAsync(fileId, version, ct).ConfigureAwait(false);
            if (manifest == null || manifest.Dependencies.Count == 0)
                return result;

            var batchSet = new HashSet<string>(
                (batchApprovedPaths ?? Array.Empty<string>()).Select(VaultPathResolver.Normalize),
                StringComparer.OrdinalIgnoreCase);

            foreach (var dep in manifest.Dependencies)
            {
                var depNorm = VaultPathResolver.Normalize(dep.RelativePath);
                if (batchSet.Contains(depNorm))
                    continue;

                var depVf = _db.GetByRelativePath(depNorm);
                if (depVf != null)
                {
                    if (depVf.State != WorkflowState.Onaylandi)
                        result.Add(depNorm);
                }
                else if (!string.IsNullOrEmpty(dep.FileId))
                {
                    var remoteDep = await _remote.GetFileItemAsync(dep.FileId, ct).ConfigureAwait(false);
                    if (remoteDep == null || remoteDep.State != WorkflowState.Onaylandi)
                        result.Add(depNorm);
                }
                else
                {
                    result.Add(depNorm);
                }
            }

            return result;
        }
    }
}
