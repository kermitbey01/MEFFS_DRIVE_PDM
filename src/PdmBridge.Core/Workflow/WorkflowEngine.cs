using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using PdmBridge.Core.Diagnostics;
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

        public Task<TransitionResult> ExecuteTransitionAsync(
            string relativePath,
            WorkflowAction action,
            string comment,
            IReadOnlyCollection<string>? batchPathsBeingApprovedTogether,
            CancellationToken ct) =>
            ExecuteCoreAsync(relativePath, action, comment, batchPathsBeingApprovedTogether, null, ct);

        /// <summary>Otomatik red: hangi alt dosya yüzünden.</summary>
        private sealed class AutoRejectCause
        {
            public string ChildFileId { get; set; } = string.Empty;
            public string ChildPath { get; set; } = string.Empty;
        }

        private async Task<TransitionResult> ExecuteCoreAsync(
            string relativePath,
            WorkflowAction action,
            string comment,
            IReadOnlyCollection<string>? batchPathsBeingApprovedTogether,
            AutoRejectCause? autoReject,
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

            // Birbirinden bağımsız ön sorgular paralel: her Drive isteği ~0,3-0,8 sn sürüyor. Onayda geçmiş de burada bir
            // kez okunur (kendi dosyasını onaylama, değişmeyen dosya ve arşiv kopyası kontrolleri aynı listeyi kullanır).
            var sw = System.Diagnostics.Stopwatch.StartNew();
            long tPre = 0, tChecks = 0, tLock = 0, tUpdate = 0;
            var existingLocksTask = _remote.ListLocksAsync(vf.FileId, ct);
            var remoteItemTask = _remote.GetFileItemAsync(vf.FileId, ct);
            // Redde de okunur: reddedilen dosyanın uyarısı kontrole gönderen kişiye gösterilir.
            var historyTask = action == WorkflowAction.Approve || action == WorkflowAction.Reject
                ? _remote.GetHistoryAsync(vf.FileId, ct)
                : Task.FromResult<IReadOnlyList<HistoryEntry>>(Array.Empty<HistoryEntry>());
            await Task.WhenAll(existingLocksTask, remoteItemTask, historyTask).ConfigureAwait(false);
            var history = historyTask.Result;
            tPre = sw.ElapsedMilliseconds;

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
            // Otomatik red yetkiden bağımsızdır (alt parçası reddedilen montaj zaten onaylanamaz); yalnızca kontroldeki
            // dosyayı tasarımcıya geri gönderir.
            WorkflowState toState;
            string errorMsg;
            bool isOverride = false;
            bool valid = autoReject != null
                ? TryAutoReject(fromState, out toState, out errorMsg)
                : TryValidateTransition(fromState, action, role, out toState, out errorMsg, out isOverride);
            if (!valid)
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

            // Yöneticinin akış dışı geçişi: gerekçe zorunlu, geçmişe ayrıca işlenir.
            if (isOverride && string.IsNullOrWhiteSpace(comment))
            {
                return new TransitionResult
                {
                    Outcome = TransitionOutcome.InvalidStateTransition,
                    Message = $"{fromState.ToDisplayText()} → {toState.ToDisplayText()} normal onay akışının dışında bir geçiş; " +
                              "yönetici olarak yapabilirsiniz ama gerekçe yazmanız gerekiyor."
                };
            }

            // Self-approval check when approving
            Task<List<string>>? unapprovedTask = null;
            if (action == WorkflowAction.Approve)
            {
                bool enforceSelfApprovalCheck = role == UserRole.Reviewer
                    ? !_config.SelfApprovalAllowed
                    : !_config.AdminSelfApprovalAllowed;

                if (enforceSelfApprovalCheck)
                {
                    bool checkedInByMe = DidUserCheckInSinceLastApproval(history, remoteItem.LastCheckInBy, _identity.Email);

                    if (checkedInByMe)
                    {
                        return new TransitionResult
                        {
                            Outcome = TransitionOutcome.SelfApprovalBlocked,
                            Message = "Son onaydan bu yana bu dosyaya check-in yaptığınız için kendi dosyanızı onaylayamazsınız."
                        };
                    }
                }

                // Montaj/çizim alt referans kontrolü (~3 sn Drive sorgusu) geçiş kilidinin oluşturulması ve oturma beklemesiyle
                // (~3 sn) AYNI ANDA yürür; sonucu kilidin kazanılıp kazanılmadığına bakmadan önce beklenir.
                unapprovedTask = FindUnapprovedDependenciesAsync(
                    vf.FileId,
                    remoteItem.Version,
                    batchPathsBeingApprovedTogether,
                    ct);
            }

            // Acquire transition lock on Drive
            LockRecord txLock;
            try
            {
                txLock = await _remote.CreateLockAsync(vf.FileId, norm, _identity, ct).ConfigureAwait(false);
            }
            catch
            {
                if (unapprovedTask != null)
                {
                    try { await unapprovedTask.ConfigureAwait(false); } catch (Exception) { /* asıl hata kilit hatası */ }
                }
                throw;
            }
            bool txLockReleased = false;
            try
            {
                var settleTask = _settleDelay > TimeSpan.Zero ? Task.Delay(_settleDelay, ct) : Task.CompletedTask;
                if (unapprovedTask != null)
                {
                    var unapproved = await unapprovedTask.ConfigureAwait(false);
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
                tChecks = sw.ElapsedMilliseconds - tPre;
                await settleTask.ConfigureAwait(false);

                var allLocks = await _remote.ListLocksAsync(vf.FileId, ct).ConfigureAwait(false);
                tLock = sw.ElapsedMilliseconds - tPre - tChecks;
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

                // Son onaydan beri yeni sürüm yoksa (ör. Yeni Revizyon Başlat sonrası değişiklik yapılmadan tekrar onay)
                // içerik aynıdır: revizyon artmaz, aynı revizyon yeniden onaylanır.
                bool unchangedSinceApproval = action == WorkflowAction.Approve && IsUnchangedSinceLastApproval(history, remoteItem);
                var newRevision = action == WorkflowAction.Approve && !unchangedSinceApproval
                    ? RevisionScheme.NextRevision(remoteItem.Revision, _config.RevisionScheme)
                    : remoteItem.Revision;

                string? approvedBy = action == WorkflowAction.Approve ? _identity.Email : remoteItem.ApprovedBy;
                DateTime? approvedAt = action == WorkflowAction.Approve ? _remote.ServerUtcNow : remoteItem.ApprovedAtUtc;

                // Red: kontrole gönderen kişiye uyarı. Kontrole gönderme: uyarı temizlenir. Diğerleri: değişmez.
                string? rejectedFor = action == WorkflowAction.Reject
                    ? LastSubmitter(history) ?? remoteItem.LastCheckInBy ?? string.Empty
                    : action == WorkflowAction.SubmitForReview ? string.Empty : null;
                var updateTask = _remote.UpdateMetadataAsync(
                    vf.FileId,
                    toState,
                    newRevision,
                    remoteItem.Version,
                    remoteItem.LastCheckInBy,
                    approvedBy,
                    approvedAt,
                    ct,
                    rejectedFor);

                // Onaylanan sürümün kopyası: onay dosyanın içeriğini değiştirmez; bu sürümün check-in'inde zaten arşive
                // kaydedilmiş kopyası varsa o gösterilir (aynı içeriği ikinci kez yüklemek hem yer hem ~3 sn harcıyordu).
                // Kopyası olmayan eski kayıtlarda yerel dosya yüklenir (meta veri güncellemesiyle paralel).
                string archiveFileId = string.Empty;
                string archivePath = string.Empty;
                var fullLocalPath = Path.Combine(_localVaultRoot, norm.Replace('/', Path.DirectorySeparatorChar));
                Task<VersionArchiveResult>? snapTask = null;
                FileStream? snapStream = null;
                if (action == WorkflowAction.Approve && !unchangedSinceApproval)
                {
                    var checkInCopy = history
                        .Where(h => h.EventType == "CheckIn" && h.Version == remoteItem.Version &&
                                    (!string.IsNullOrEmpty(h.VersionArchiveFileId) || !string.IsNullOrEmpty(h.VersionArchivePath)))
                        .OrderBy(h => h.TimestampUtc)
                        .LastOrDefault();
                    if (checkInCopy != null)
                    {
                        archiveFileId = checkInCopy.VersionArchiveFileId;
                        archivePath = checkInCopy.VersionArchivePath;
                    }
                    else if (File.Exists(fullLocalPath))
                    {
                        snapStream = new FileStream(fullLocalPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                        snapTask = _versionArchive.SaveVersionSnapshotAsync(
                            norm, snapStream, toState, newRevision, remoteItem.Version, _identity.Email, ct);
                    }
                }
                RemoteItem updatedRemote;
                try
                {
                    updatedRemote = await updateTask.ConfigureAwait(false);
                    if (snapTask != null)
                    {
                        var snap = await snapTask.ConfigureAwait(false);
                        archiveFileId = snap.ArchiveFileId;
                        archivePath = snap.ArchiveRelativePath;
                    }
                }
                finally
                {
                    snapStream?.Dispose();
                }
                tUpdate = sw.ElapsedMilliseconds - tPre - tChecks - tLock;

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
                    Comment = isOverride
                        ? $"⚠ Kural dışı geçiş (yönetici, {fromState.ToDisplayText()} → {toState.ToDisplayText()}): {comment.Trim()}"
                        : string.IsNullOrWhiteSpace(comment)
                            ? $"{fromState.ToDisplayText()} -> {toState.ToDisplayText()}"
                            : comment,
                    RuleOverride = isOverride,
                    AutoRejected = autoReject != null,
                    RelatedFileId = autoReject?.ChildFileId ?? string.Empty,
                    RelatedPath = autoReject?.ChildPath ?? string.Empty,
                    DriveRevisionId = updatedRemote.HeadRevisionId,
                    VersionArchiveFileId = archiveFileId,
                    VersionArchivePath = archivePath
                }, ct);
                var releaseLockTask = _remote.DeleteLockAsync(txLock.LockId, ct);
                txLockReleased = true;
                await Task.WhenAll(appendHistoryTask, releaseLockTask).ConfigureAwait(false);
                PdmLog.Info($"Durum geçişi {norm} ({action}): {sw.ElapsedMilliseconds} ms (ön sorgu {tPre}, kontroller {tChecks}, " +
                            $"geçiş kilidi {tLock}, güncelleme {tUpdate}, kayıt {sw.ElapsedMilliseconds - tPre - tChecks - tLock - tUpdate}).");

                if (File.Exists(fullLocalPath))
                    SyncEngine.SetFileReadOnly(fullLocalPath, true);

                vf.State = toState;
                vf.Revision = newRevision;
                vf.Version = remoteItem.Version;
                vf.ApprovedBy = approvedBy ?? string.Empty;
                vf.ApprovedAtUtc = approvedAt;
                if (rejectedFor != null)
                    vf.RejectedFor = rejectedFor;
                vf.LockId = string.Empty;
                vf.LockOwnerEmail = string.Empty;
                vf.LockOwnerDisplayName = string.Empty;
                vf.Status = LocalSyncStatus.Synced;
                _db.UpsertFile(vf);

                return new TransitionResult
                {
                    Outcome = TransitionOutcome.Success,
                    UpdatedFile = vf,
                    Message = $"Durum güncellendi: {toState.ToDisplayText()} ({vf.FormattedRevVer})" +
                              (unchangedSinceApproval ? " — son onaydan beri değişmediği için revizyon artmadı" : string.Empty)
                };
            }
            finally
            {
                if (!txLockReleased)
                {
                    try
                    {
                        await _remote.DeleteLockAsync(txLock.LockId, CancellationToken.None).ConfigureAwait(false);
                    }
                    catch (Exception ex)
                    {
                        // Asıl sonucu/hatayı gizlemesin. Kalan geçiş kilidi bir sonraki işlemde "kilitli" görünür; log'a yazılır.
                        PdmLog.Warn($"Geçiş kilidi bırakılamadı: {txLock.LockId} ({norm})", ex);
                    }
                }
            }
        }

        /// <summary>
        /// Bir dosya kontrolden çıktığında (reddedildi, yeni revizyona açıldı ya da iptal edildi), onu kullanan ve kontrolde
        /// bekleyen montaj/çizimleri otomatik reddeder: o alt dosya onaylanmadan zaten onaylanamazlar. Not tasarımcıya ne
        /// yapacağını söyler. <paramref name="parentRelativePaths"/>: dosyayı kullanan montajlar (tüm seviyeler).
        /// </summary>
        public async Task<List<TransitionResult>> AutoRejectParentsAsync(
            string childRelativePath, WorkflowAction causeAction, IEnumerable<string> parentRelativePaths, CancellationToken ct)
        {
            var results = new List<TransitionResult>();
            var childNorm = VaultPathResolver.Normalize(childRelativePath);
            var child = _db.GetByRelativePath(childNorm);
            var note = AutoRejectNote(Path.GetFileName(childNorm), causeAction);
            foreach (var parentRel in parentRelativePaths.Distinct(StringComparer.OrdinalIgnoreCase))
            {
                var parent = _db.GetByRelativePath(parentRel);
                if (parent == null || parent.State != WorkflowState.Kontrolde)
                    continue;
                var res = await ExecuteCoreAsync(parentRel, WorkflowAction.Reject, note, null, new AutoRejectCause
                {
                    ChildFileId = child?.FileId ?? string.Empty,
                    ChildPath = childNorm
                }, ct).ConfigureAwait(false);
                if (res.IsSuccess)
                    res.Message = $"Otomatik reddedildi: {note}";
                results.Add(res);
            }
            return results;
        }

        /// <summary>
        /// Kontrole gönderen kişi red notunu gördü: dosyadaki "reddedildi" uyarısı kalkar. Durum, revizyon ve geçmiş
        /// değişmez (dosya zaten Çalışmada); notlar Detaylar → Notlar'da kalır. Uyarı yalnızca sahibi tarafından kapatılabilir.
        /// </summary>
        public async Task<(bool Success, string Message)> AcknowledgeRejectionAsync(string relativePath, CancellationToken ct)
        {
            var norm = VaultPathResolver.Normalize(relativePath);
            var vf = _db.GetByRelativePath(norm);
            if (vf == null || string.IsNullOrEmpty(vf.FileId))
                return (false, $"Dosya kasada değil: {norm}");

            var remote = await _remote.GetFileItemAsync(vf.FileId, ct).ConfigureAwait(false);
            if (remote == null)
                return (false, $"Drive dosyası bulunamadı: {norm}");

            if (!string.IsNullOrEmpty(remote.RejectedFor))
            {
                if (!string.Equals(remote.RejectedFor.Trim(), _identity.Email?.Trim(), StringComparison.OrdinalIgnoreCase))
                    return (false, "Bu uyarı dosyayı kontrole gönderen kişiye ait; yalnızca o kapatabilir.");
                await _remote.UpdateMetadataAsync(vf.FileId, remote.State, remote.Revision, remote.Version,
                    null, null, null, ct, rejectedFor: string.Empty).ConfigureAwait(false);
            }

            vf.RejectedFor = string.Empty;
            _db.UpsertFile(vf);
            PdmLog.Info($"Red uyarısı kapatıldı: {norm} ({_identity.Email})");
            return (true, $"{Path.GetFileName(norm)}: red uyarısı kaldırıldı.");
        }

        public static string AutoRejectNote(string childName, WorkflowAction causeAction)
        {
            string kind;
            switch (Path.GetExtension(childName).ToLowerInvariant())
            {
                case ".sldasm": kind = "alt montajının"; break;
                case ".slddrw": kind = "çiziminin"; break;
                default: kind = "parçasının"; break;
            }
            switch (causeAction)
            {
                case WorkflowAction.MarkObsolete:
                    return $"{childName} iptal edildiği için otomatik reddedilmiştir. Montajdan çıkarıp ya da yerine yenisini koyup " +
                           "tekrar onaya gönderin.";
                case WorkflowAction.StartNewRevision:
                    return $"{childName} yeniden düzenlemeye açıldığı (yeni revizyon) için otomatik reddedilmiştir. Yeni revizyonu " +
                           "tamamlandıktan sonra tekrar onaya gönderin.";
                default:
                    return $"{childName} {kind} reddinden dolayı otomatik reddedilmiştir. {(kind == "parçasının" ? "Parça" : "O dosya")} " +
                           "tamamlandıktan sonra tekrar onaya gönderin.";
            }
        }

        private static bool TryAutoReject(WorkflowState fromState, out WorkflowState toState, out string errorMessage)
        {
            toState = fromState;
            errorMessage = string.Empty;
            if (fromState != WorkflowState.Kontrolde)
            {
                errorMessage = "Dosya kontrolde değil; otomatik red gerekmedi.";
                return false;
            }
            toState = WorkflowState.Calismada;
            return true;
        }

        /// <summary>Dosyayı en son kontrole gönderen kişi (reddedilince uyarı ona gösterilir).</summary>
        private static string? LastSubmitter(IReadOnlyList<HistoryEntry> history) =>
            history
                .Where(h => h.EventType == "StateTransition" && h.ToState == WorkflowState.Kontrolde && !string.IsNullOrEmpty(h.UserEmail))
                .OrderBy(h => h.TimestampUtc)
                .LastOrDefault()?.UserEmail;

        /// <summary>Bu rol, bu durumdaki dosyada bu işlemi yapabilir mi (onay anındaki denetimle aynı kural).</summary>
        public static bool IsTransitionAllowed(WorkflowState fromState, WorkflowAction action, UserRole role) =>
            TryValidateTransition(fromState, action, role, out _, out _, out _);

        /// <summary>Geçiş yalnızca yöneticinin akış dışı yetkisiyle mi mümkün (uyarı + zorunlu gerekçe).</summary>
        public static bool IsRuleOverride(WorkflowState fromState, WorkflowAction action, UserRole role) =>
            TryValidateTransition(fromState, action, role, out _, out _, out var isOverride) && isOverride;

        /// <summary>
        /// Normal akış kuralı; geçmezse yönetici için akış dışı geçiş (her durumdan her duruma bir yol):
        /// Çalışmada/İptal → Onaylandı (doğrudan onay), Kontrolde → İptal, Onaylandı/İptal → Kontrolde.
        /// </summary>
        private static bool TryValidateTransition(
            WorkflowState fromState,
            WorkflowAction action,
            UserRole role,
            out WorkflowState toState,
            out string errorMessage,
            out bool isOverride)
        {
            isOverride = false;
            if (TryValidateNormalTransition(fromState, action, role, out toState, out errorMessage))
                return true;
            if (role != UserRole.Admin)
                return false;

            WorkflowState? target = null;
            if (action == WorkflowAction.Approve && (fromState == WorkflowState.Calismada || fromState == WorkflowState.Iptal))
                target = WorkflowState.Onaylandi;
            else if (action == WorkflowAction.MarkObsolete && fromState == WorkflowState.Kontrolde)
                target = WorkflowState.Iptal;
            else if (action == WorkflowAction.SubmitForReview && (fromState == WorkflowState.Onaylandi || fromState == WorkflowState.Iptal))
                target = WorkflowState.Kontrolde;
            if (target == null)
                return false;

            toState = target.Value;
            errorMessage = string.Empty;
            isOverride = true;
            return true;
        }

        private static bool TryValidateNormalTransition(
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

        /// <summary>Dosya son onaylandığı sürüm ve revizyonda mı (o zamandan beri check-in yok).</summary>
        private static bool IsUnchangedSinceLastApproval(IReadOnlyList<HistoryEntry> history, RemoteItem remoteItem)
        {
            var last = history
                .Where(h => h.EventType == "StateTransition" && h.ToState == WorkflowState.Onaylandi)
                .OrderBy(h => h.TimestampUtc)
                .LastOrDefault();
            return last != null && last.Version == remoteItem.Version &&
                   string.Equals(last.Revision, remoteItem.Revision, StringComparison.OrdinalIgnoreCase);
        }

        private static bool DidUserCheckInSinceLastApproval(
            IReadOnlyList<HistoryEntry> history,
            string lastCheckInBy,
            string userEmail)
        {
            if (string.Equals(lastCheckInBy?.Trim(), userEmail?.Trim(), StringComparison.OrdinalIgnoreCase))
                return true;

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

            // Kendini listeleyen liste bozuktur (eski eklentinin çoklu check-in hatası: montajın listesi parçalara da
            // yazılmıştı). Gezgin'deki referans dizini bunları zaten yok sayıyor; onay da saymasın, yoksa parça
            // "onaylanmamış alt referans" yüzünden onaylanamaz.
            if (ReferenceIndex.IsCorrupt(manifest))
            {
                PdmLog.Warn($"Onay: {fileId} için kayıtlı referans listesi bozuk (dosya kendini listeliyor), yok sayıldı.");
                return result;
            }

            var batchSet = new HashSet<string>(
                (batchApprovedPaths ?? Array.Empty<string>()).Select(VaultPathResolver.Normalize),
                StringComparer.OrdinalIgnoreCase);

            foreach (var dep in manifest.Dependencies)
            {
                var depNorm = VaultPathResolver.Normalize(dep.RelativePath);
                if (batchSet.Contains(depNorm))
                    continue;

                // Önce kimlikle: parça montajın check-in'inden sonra yeniden adlandırıldı/taşındıysa eski yolda başka bir
                // dosya olabilir (ya da hiç olmayabilir). Yol yalnızca kimliği bilinmeyen eski kayıtlar için.
                var depVf = (!string.IsNullOrEmpty(dep.FileId) ? _db.GetByFileId(dep.FileId) : null)
                            ?? (string.IsNullOrEmpty(dep.FileId) ? _db.GetByRelativePath(depNorm) : null);
                if (depVf != null && batchSet.Contains(VaultPathResolver.Normalize(depVf.RelativePath)))
                    continue;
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
