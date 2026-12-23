using BeeMemoryBank.Core.Services;
using BeeMemoryBank.Core.Models;
namespace BeeMemoryBank.Api.Models;

/// <param name="CanAutoUnlock">
/// True only for an agent owned by a superadmin (see Agent.CanAutoUnlock).
/// Such a key can wake a locked node by itself; an ordinary user's agent cannot — it only
/// ever works while someone else has already unlocked the vault. Surfaced so the agent
/// list/creation UI can say so plainly instead of leaving it as an invisible difference.
/// </param>
public record AgentListItem(int Id, string Name, string? Description, string KeyPrefix, DateTime CreatedAt, DateTime? LastAccessedAt, long RequestCount, int OwnerUserId = 0, string? OwnerName = null, bool CanAutoUnlock = false);

public record AgentCreatedResponse(int Id, string Name, string ApiKey, bool CanAutoUnlock = false);

public record ArticleResponse(
    Guid Id,
    string Title,
    string TreePath,
    List<string> ConceptTags,
    bool EmbeddingPending,
    string Status,
    DateTime CreatedAt,
    DateTime UpdatedAt,
    bool Protected = false,
    string? ProtectionHint = null,
    // The article's version (ArticleVersionToken): what If-Match takes, and the ETag of GET /api/articles/{id}.
    string? Version = null)
{
    public static ArticleResponse From(BeeMemoryBank.Core.Models.Article a, List<string> conceptTags) => new(
        a.Id, a.Title, a.TreePath, conceptTags, a.EmbeddingPending, a.Status, a.CreatedAt, a.UpdatedAt,
        a.Protected, a.ProtectionHint, BeeMemoryBank.Core.Models.ArticleVersionToken.Of(a));
}

public record ArticleContentResponse(Guid Id, string Content);

// Edit-load helper for protected articles: Unlocked=true means Content holds the plaintext (either
// a non-protected body or one unlocked from the recent-unlock cache). Unlocked=false → Edit shows the
// passphrase gate (Content is null). UnlockExpiresInSeconds is set only when a protected body came
// from the recent-unlock cache: how long until that window closes (relative, so a skewed browser
// clock can't distort the countdown the page shows).
// UnlockDurationSeconds is the time this article keeps its password after each unlock or save (15 min unless a person chose another).
public record EditContentResponse(Guid Id, bool Protected, bool Unlocked, string? Content, int? UnlockExpiresInSeconds = null, int? UnlockDurationSeconds = null);

// POST /api/articles/{id}/unlock: the plaintext plus how long the recent-unlock window now lasts.
public record UnlockArticleResponse(Guid Id, string Content, int? UnlockExpiresInSeconds, int? UnlockDurationSeconds = null);

// POST /api/articles/{id}/unlock-duration: the time a person chose for one unlocked article, in seconds.
public record UnlockDurationRequest(int Seconds);

public record UnlockDurationResponse(int UnlockExpiresInSeconds, int UnlockDurationSeconds);

/// <param name="Sealed">True when this node's database is encrypted (docs/design/step-b-spec.md 5.6): then <see cref="State"/> says whether it is open.</param>
/// <param name="State">The gate's state (<c>Plain</c>, <c>Closed</c>, <c>Opening</c>, <c>Importing</c>, <c>Open</c>, <c>Closing</c>).</param>
public record SessionStatusResponse(bool IsUnlocked, bool Sealed = false, string State = "Plain");

public record SessionSettingsResponse(int ExpireHours, bool SlidingExpiration);

public record UnlockResponse(bool IsUnlocked, string? MigratedSyntheticUsername);

public record RecoveryKeyResponse(string RecoveryKey);

/// <summary>Response for GET /api/keys/auto-unlock/status and the enable/disable endpoints.</summary>
/// <param name="Enabled">Whether the os_auto_unlock slot is currently active.</param>
/// <param name="Supported">Whether the current platform supports OS auto-unlock (Windows only).</param>
public record AutoUnlockStatusResponse(bool Enabled, bool Supported);

/// <summary>
/// Response for GET /api/session/lock-impact — everything on this node that can put the master
/// DEK back after a Lock, so the operator sees the consequence before pressing the button.
/// </summary>
/// <param name="Agents">
/// Active agent keys that carry a wrapped master DEK and whose owner is still active, i.e. the
/// ones AgentAuthMiddleware will use to re-unlock the process on their very next request.
/// Empty means no key can do that.
/// </param>
/// <param name="OsAutoUnlockEnabled">
/// Whether the os_auto_unlock slot is active. A DIFFERENT mechanism from the agent keys above:
/// OsAutoUnlockService is attempted once at API startup, so it undoes a RESTART, not a Lock
/// inside a running process.
/// </param>
/// <param name="OsAutoUnlockSupported">Whether this platform supports OS auto-unlock (Windows only).</param>
public record LockImpactResponse(
    List<AutoUnlockAgentItem> Agents,
    bool OsAutoUnlockEnabled,
    bool OsAutoUnlockSupported);

/// <summary>One agent key that can wake this node by itself. No key material is exposed —
/// name and owner are what an operator needs to decide which one to revoke.</summary>
public record AutoUnlockAgentItem(int Id, string Name, int OwnerUserId, string? OwnerName);

/// <summary>
/// An error the caller can read two ways. <c>Error</c> is prose for a human; <c>Code</c> is the
/// machine-readable half, and it exists because the Web layer was branching on the prose — an
/// endpoint reworded by one word changed the Login page's behaviour across a process boundary,
/// the same failure mode the typed exceptions fixed inside the API. Null on every response that
/// nothing needs to distinguish programmatically; add a code only when a caller actually branches
/// on it, so the set stays small enough to be a contract.
/// </summary>
public record ErrorResponse(string Error, string? Code = null);

/// <summary>The password was replaced. Says nothing else: the caller signs in normally afterwards.</summary>
public record RecoverAccessResponse(bool PasswordChanged);

/// <summary>
/// The answer of the anonymous password-hint lookup. The SAME shape for a user with a hint, a user without one and
/// a username nobody holds: <c>Hint</c> is the text only when there is one, and <c>Message</c> is the one sentence
/// every empty answer carries.
/// </summary>
public record PasswordHintResponse(string? Hint, string? Message);

/// <summary>The hint of the signed-in caller, or null when they have not written one yet.</summary>
public record CurrentPasswordHintResponse(string? PasswordHint);

/// <summary>
/// The recovery-key state of this node (release 2.7.5). <c>Required</c> and <c>Acknowledged</c> drive the blocking
/// step a new node shows; <c>HasRecoveryKey</c> and <c>NoticeDismissed</c> drive the dismissible notice an upgraded
/// node shows while it holds no recovery slot. Nothing here is key material.
/// </summary>
public record RecoveryKeyStatusResponse(bool Required, bool Acknowledged, bool HasRecoveryKey, bool NoticeDismissed);

/// <summary>The <see cref="ErrorResponse.Code"/> values callers are allowed to branch on.</summary>
public static class ErrorCodes
{
    /// <summary>The vault is locked, so a non-superadmin cannot be logged in. The Login page
    /// shows its "ask an administrator to unlock" state on this.</summary>
    public const string SessionLocked = "session_locked";

    /// <summary>
    /// A blind node's console password is already set and the request offered no current one, so
    /// nothing was changed. Callers branch on THIS rather than on the message: <c>bmb blind init</c>
    /// re-run on a configured node keeps the password it finds and goes on to the backup target, and
    /// matching prose to decide that is how the branch silently stopped being reachable when the
    /// message changed.
    /// </summary>
    public const string ConsolePasswordAlreadySet = "console_password_already_set";
}

public record FolderInfoResponse(Guid Id, string Path, string Name, int ArticleCount, DateTime CreatedAt, DateTime UpdatedAt, bool IsSystem = false, bool IsRemote = false)
{
    public static FolderInfoResponse From(BeeMemoryBank.Core.Models.Folder f, int articleCount = 0) =>
        new(f.Id, f.Path, f.Name, articleCount, f.CreatedAt, f.UpdatedAt, f.IsSystem, f.RemoteSubscriptionId.HasValue);
}

public record SearchResponse(
    List<FolderInfoResponse> Folders,
    List<ArticleResponse> Articles,
    int Page = 1,
    int PageSize = 0,
    int Total = 0,
    bool HasMore = false);

public record TreeChildrenResponse(
    string Path,
    List<FolderInfoResponse> Folders,
    List<ArticleResponse> Articles,
    bool IsReadOnly = false,
    bool IsSystem = false);

public record MoveArticleResponse(Guid Id, string NewPath);

public record FolderCreateResult(Guid Id, string Path, string Name);

public record FolderRenameResult(string OldPath, string NewPath, int ArticlesMoved);

public record FolderDeleteResult(string Path, int ArticlesDeleted);

public record FolderMoveResult(string OldPath, string NewPath, int ArticlesMoved);

public record SnapshotInfo(string FileName, long SizeBytes, DateTime CreatedAt, long? CpSequenceNum = null, Guid? ProducerNodeId = null, bool Signed = false);

public record ActivityItem(
    string EventType,
    Guid? ArticleId,
    string? ArticleTitle,
    string? TreePath,
    DateTime Timestamp,
    Guid NodeId,
    string? NodeName,
    string? ActorType,
    string? ActorName,
    string? ViaAgentName);

// Locked: the comment is sealed under the article's passphrase and this caller has not unlocked it;
// Text is then CommentService.LockedText.
public record CommentResponse(int Id, Guid ArticleId, string Text, DateTime CreatedAt, bool Locked = false);

public record ActivityResponse(
    List<ActivityItem> Items,
    int Total,
    int Offset,
    int Limit);

/// <param name="Endpoints">Where the host's LAN listener serves its sync routes, its TLS anchors and its LAN port (docs/design/lan-peer-sync.md 8):
/// optional members a joiner of an older version ignores.</param>
/// <param name="RevokedPeers">The peers the host has revoked, with the version of each revoke (2.8.0): the joiner keeps them as revoked rows, so
/// an add older than the revoke that reaches it later is refused. Optional, and apart from <paramref name="Whitelist"/> on purpose: a joiner of
/// 2.7.5 or older makes an active row of every entry there, and ignores this member.</param>
public record JoinResponse(JoinRemoteIdentity RemoteNode, JoinKeySlot KeySlot, List<JoinWhitelistEntry> Whitelist,
    List<BeeMemoryBank.Sync.NodeEndpointEntry>? Endpoints = null, string? TlsLeafSpki = null, string? TlsCaKey = null, int? LanPort = null,
    List<BeeMemoryBank.Sync.JoinRevokedPeer>? RevokedPeers = null, string? JoinedAsDisplayName = null);

public record JoinRemoteIdentity(Guid NodeId, string DisplayName, string Ed25519PublicKeyB64, int ProtocolVersion,
    string? Ownership = null, Guid? OwnerPersonId = null, string? OwnerLabel = null, BeeMemoryBank.Sync.JoinVersion? OwnershipVersion = null);

// TlsTrust / TlsSpki: how this node reaches that peer (<c>pin</c> with the key's pin, or <c>public-ca</c>); absent = nothing recorded.
// Optional on the wire: a node of an older version neither sends nor reads them, and the joiner then checks that peer the ordinary way.
// LamportTs / SourceNodeId: the version of the host's row, the newest of Versions (informational: a joiner of this version takes Versions).
// Versions: the host's version of each concern of the row (migration 045), which the joiner's row takes, so an event the host had already
// superseded for a field loses there as it does on the host, and one the host never saw is judged field by field there as well; absent (a host of
// 2.7.5) = every concern at version 0, as before, the fields undated (WhitelistEntry.UndatedFields); each JoinVersion says whether the host holds that field undated.
public record JoinWhitelistEntry(
    Guid NodeId, string DisplayName, string Ed25519PublicKeyB64, string? ApiAddress, bool IsSuperadmin = false,
    string? TlsTrust = null, string? TlsSpki = null, long? LamportTs = null, Guid? SourceNodeId = null,
    BeeMemoryBank.Sync.JoinPeerVersions? Versions = null,
    string? Ownership = null, Guid? OwnerPersonId = null, string? OwnerLabel = null);

public record JoinKeySlot(
    string EncryptedMasterDekB64,
    string IvB64,
    string SaltB64,
    int ArgonMemory,
    int ArgonIterations,
    int ArgonParallelism);

public record LoginResponse(int UserId, string Username, string DisplayName, string Role, bool IsUnlocked, string? MigratedSyntheticUsername = null, string? SecurityStamp = null);

/// <param name="AccountState"><c>active</c>, or <c>offboarding</c> while a removal holds the account (release 2.12.0).</param>
/// <param name="RemovalStatus">"being removed, step k of n" while a removal of this person is open.</param>
public record UserListItemResponse(int Id, string Username, string DisplayName, string Role, DateTime CreatedAt, DateTime? LastLoginAt, bool ChatAccess,
    Guid PersonId = default, string AccountState = "active", string? RemovalStatus = null, Guid? RemovalProcessId = null, bool Replicated = false);

public record SharedDoorBlockerResponse(Guid NodeId, string DisplayName);

public record AccountsHomeResponse(Guid? NodeId, string? DisplayName, bool IsThisNode, bool IsThisNodeShared, bool ShouldOffer);

public record SharedDoorsStatusResponse(
    Guid? AccountsHomeNodeId,
    string? AccountsHomeName,
    bool IsThisNodeAccountsHome,
    bool IsThisNodeShared,
    bool ShouldOfferAccountsHome,
    IReadOnlyList<SharedDoorBlockerResponse> BlockedSharedNodes,
    long LastIssuedVersion,
    long LatestReceivedVersion,
    long AppliedVersion,
    DateTime? AppliedAt,
    string? LastError,
    IReadOnlyList<SharedDoorBlockerResponse>? SkippedSharedNodes = null,
    bool AccountsHomeChanged = false);

/// <param name="BasePolicy">What "this role has no allow rows" means — "open" (whole vault minus
/// deny rows) or "closed" (nothing). See BeeMemoryBank.Core.Models.RoleBasePolicy.</param>
/// <param name="UserCount">Active users holding this role. 0 on single-role reads, which do not
/// run the count query.</param>
/// <param name="RuleCount">Folder rules attached to this role. 0 on single-role reads.</param>
public record RoleResponse(
    string Name, string DisplayName, string? Description, bool IsSystem, string BasePolicy,
    int UserCount, int RuleCount, DateTime CreatedAt, DateTime UpdatedAt);

/// <summary>
/// Result of POST /api/keys/change-password. The message is shown to the admin verbatim: a password
/// change is node-local, and staying quiet about that was the actual defect.
/// </summary>
public record ChangePasswordResponse(int PeerCount, string Message);

/// <summary>
/// Whether another node changed the master password while this one kept the old slot. See
/// migration 018 — key slots are node-local, so this gap is real and invisible without a notice.
/// </summary>
public record MasterPasswordNoticeResponse(bool IsStale, DateTime? ChangedAt, string? ChangedByNode);

public record WhitelistEntryResponse(
    Guid NodeId,
    string DisplayName,
    string Ed25519PublicKeyB64,
    string? ApiAddress,
    bool CanGenerateEmbeddings,
    string Status,
    DateTime CreatedAt,
    DateTime UpdatedAt,
    bool AutoAcceptRestore,
    bool AutoAcceptDekRotation,
    // Exposed so the Nodes page can show which peers hold cluster-modifying authority, and offer
    // to take it away. Every peer that joined with the master password has it.
    bool IsSuperadmin = false,
    // How blind copies trust this node's TLS endpoint (BlindTrust: "pin" / "public-ca", null = not set). The pin itself is
    // public (the hash of a certificate's key) and is what the Nodes page shows next to "Pinned certificate". Whether a
    // blind copy can really be told to call the node is the pairing list's decision (BlindListener.IsCallable).
    string? TlsTrust = null,
    string? TlsSpki = null,
    string Ownership = BeeMemoryBank.Core.Models.OwnershipKinds.Unknown,
    Guid? OwnerPersonId = null,
    string? OwnerLabel = null,
    bool NeedsReview = false,
    string? RuntimeKind = null,
    string? ReportedAppVersion = null,
    string? SuggestedOwnership = null,
    Guid? SuggestedOwnerPersonId = null,
    string? SuggestedOwnerLabel = null,
    // What the caller should be told about the change just made (an address kept on this node only), or null.
    string? Notice = null)
{
    public static WhitelistEntryResponse From(BeeMemoryBank.Core.Models.WhitelistEntry e) =>
        From(e, state: null, firstSuperadmin: null);

    public static WhitelistEntryResponse From(
        BeeMemoryBank.Core.Models.WhitelistEntry e,
        BeeMemoryBank.Sync.NodeStateRecord? state,
        BeeMemoryBank.Core.Models.User? firstSuperadmin)
    {
        var (sugOwn, sugPid, sugLabel) = SuggestOwnership(e, state, firstSuperadmin);
        return new(
            e.NodeId,
            e.DisplayName,
            Convert.ToBase64String(e.Ed25519PublicKey),
            e.ApiAddress,
            e.CanGenerateEmbeddings,
            e.Status,
            e.CreatedAt,
            e.UpdatedAt,
            e.AutoAcceptRestore,
            e.AutoAcceptDekRotation,
            e.IsSuperadmin,
            e.EffectiveTlsTrust,
            e.EffectivePin,
            BeeMemoryBank.Core.Models.OwnershipKinds.Normalize(e.Ownership),
            e.OwnerPersonId,
            e.OwnerLabel,
            e.NeedsReview,
            string.IsNullOrWhiteSpace(state?.RuntimeKind) ? null : state!.RuntimeKind,
            string.IsNullOrWhiteSpace(state?.AppVersion) ? null : state!.AppVersion,
            sugOwn,
            sugPid,
            sugLabel);
    }

    public static (string Ownership, Guid? OwnerPersonId, string? OwnerLabel) SuggestOwnership(
        BeeMemoryBank.Core.Models.WhitelistEntry e,
        BeeMemoryBank.Sync.NodeStateRecord? state,
        BeeMemoryBank.Core.Models.User? firstSuperadmin)
    {
        if (BeeMemoryBank.Core.Models.BlindNodeId.IsBlind(e.NodeId)
            || BeeMemoryBank.Sync.NodeRuntimeKinds.IsInfrastructure(state?.RuntimeKind))
        {
            return (BeeMemoryBank.Core.Models.OwnershipKinds.Shared, null, null);
        }

        if (firstSuperadmin is not null && firstSuperadmin.PersonId != Guid.Empty)
        {
            var label = string.IsNullOrWhiteSpace(firstSuperadmin.DisplayName)
                ? firstSuperadmin.Username
                : firstSuperadmin.DisplayName;
            return (BeeMemoryBank.Core.Models.OwnershipKinds.Personal, firstSuperadmin.PersonId, label);
        }

        return (BeeMemoryBank.Core.Models.OwnershipKinds.Shared, null, null);
    }
}

/// <summary>The answer to PUT /api/whitelist/{nodeId}/hub: the row, and what the administrator should know about the trust just set.</summary>
/// <param name="Pin">The pin recorded (pin mode).</param>
/// <param name="PubliclyTrusted">Pin mode: the certificate would also validate through the system's chain.</param>
/// <param name="Notice">Plain words about the trade-off of the mode chosen, for the page to show.</param>
public record HubSetResponse(WhitelistEntryResponse Entry, string? Pin, bool PubliclyTrusted, string? Notice);

public enum RestoreFlowStep
{
    Idle,
    SessionsClosing,
    PreRestoreBackup,
    DownloadingSnapshot,
    ApplyingSnapshot,
    ResettingSyncState,
    UpdatingReplayShield,
    Finalizing,
    Completed,
    Failed,
    NeedsAdminDecision,

    /// <summary>Stopped before the apply because the node was stopping: nothing was replaced (a terminal state, like <see cref="Failed"/>).</summary>
    Cancelled
}

public record RestoreProgressResponse(
    Guid? EventId,
    RestoreFlowStep CurrentStep,
    int PercentageComplete,
    string? StatusMessage,
    string? ErrorMessage,
    bool RequiresMasterPassword,
    // What a restore that did happen could not finish (attachments, clean-up); null or empty when there is nothing to say.
    IReadOnlyList<string>? Warnings = null
);

public record SnapshotUploadResponse(
    Guid FileId,
    string FileName,
    long FileSizeBytes,
    string OriginatorNodeId,
    string SnapshotHash,
    string CreatedAt,
    bool NetworkRestoreAllowed,
    string? DekMismatchReason
);

public record DekRotationProgressResponse(
    Guid? EventId,
    DekRotationFlowStep CurrentStep,
    int PercentageComplete,
    string? StatusMessage,
    string? ErrorMessage
);

public record DekRotationInitiationResponse(
    Guid ProposedEventId,
    string Message
);

// ─── Reachability self-test: probe ──────────────────────────────────────────

/// <summary>
/// Request body for <c>POST /api/sync/probe</c> — the candidate public URL the user wants
/// to verify is reachable from outside their LAN. Originates from the local Web UI wizard
/// (gated by <c>RequireInternalKey</c>), not from a peer.
/// </summary>
public record SyncProbeRequest(string Url);

/// <summary>
/// Request body for <c>POST /api/sync/probe-relay</c> — sent peer-to-peer by the probing
/// node to one of its whitelisted peers, asking that peer to fetch the target URL's
/// <c>/api/sync/ping</c> and report whether it got a response.
/// </summary>
public record SyncProbeRelayRequest(string Url);

/// <summary>
/// Outcome categories for a probe. Drives the wizard UI's branching messages
/// (CGNAT hint, success, no-peers, etc.) without hardcoding UI text here.
/// </summary>
public enum SyncProbeOutcome
{
    /// <summary>A peer confirmed the target URL responded — port forwarding works.</summary>
    Reachable,

    /// <summary>
    /// A peer tried but got NO response at all (connection refused / timeout / DNS failure).
    /// This is the signal that lets a later wizard suggest a CGNAT diagnosis.
    /// </summary>
    Unreachable,

    /// <summary>No active whitelisted peers with a reachable <c>ApiAddress</c> exist to relay through.</summary>
    NoPeersAvailable,

    /// <summary>The selected peer(s) themselves couldn't be reached (offline/unreachable).</summary>
    PeerUnreachable,

    /// <summary>Authentication to the selected peer(s) failed.</summary>
    PeerAuthFailed,

    /// <summary>The supplied URL was invalid.</summary>
    InvalidUrl,
}

/// <summary>
/// Granular error category when the target was unreachable, so the wizard can distinguish
/// "nothing came back at all" (CGNAT / stealth-drop candidate) from other failures.
/// </summary>
public enum SyncProbeErrorCategory
{
    /// <summary>No error (target was reachable).</summary>
    None,

    /// <summary>TCP connection refused — port closed / not forwarded.</summary>
    ConnectionRefused,

    /// <summary>Connection timed out — packet dropped silently (firewall stealth / CGNAT).</summary>
    Timeout,

    /// <summary>DNS resolution failed — hostname wrong or not resolvable.</summary>
    DnsFailure,

    /// <summary>TLS handshake failed — cert problem, not a reachability issue.</summary>
    TlsError,

    /// <summary>An unexpected error occurred.</summary>
    Unknown,
}

/// <summary>
/// Response from <c>POST /api/sync/probe</c>. Carries enough detail for a later wizard UI
/// to show a sensible, honest message — including the CGNAT-specific hint when the target
/// was completely unreachable (i.e. <see cref="Outcome"/> is <see cref="SyncProbeOutcome.Unreachable"/>
/// with an error category indicating no response at all).
/// </summary>
public record SyncProbeResponse(
    SyncProbeOutcome Outcome,
    Guid? PeerNodeId,
    string? PeerDisplayName,
    int? TargetHttpStatusCode,
    SyncProbeErrorCategory ErrorCategory,
    string? Message);

/// <summary>
/// Response from <c>POST /api/sync/probe-relay</c> (peer-to-peer). Reports whether the
/// relay peer got any HTTP response from the target URL. ANY HTTP status (even 401/403/503)
/// counts as reachable — it proves the server is listening and the port forward works.
/// </summary>
public record SyncProbeRelayResponse(
    bool Reachable,
    int? HttpStatusCode,
    SyncProbeErrorCategory ErrorCategory,
    string? ErrorDetail);

/// <summary>Current product name plus whether it is a node override or the built-in default.</summary>
public record BrandingResponse(string Name, bool IsCustom, string DefaultName);

/// <summary>
/// One starred article as the sidebar renders it. Ordered by the endpoint, never by the client:
/// alphabetical until the user moves something, then by their manual order.
/// </summary>
public record FavoriteItem(Guid Id, string Title, string TreePath, bool Protected);

/// <summary>
/// <paramref name="ManualOrder"/> tells the UI whether a "back to A-Z" action makes sense
/// (false = already alphabetical).
/// </summary>
public record FavoriteListResponse(List<FavoriteItem> Items, bool ManualOrder);

