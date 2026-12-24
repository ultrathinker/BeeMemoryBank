namespace BeeMemoryBank.Web.Models;

// Responses from the internal API

public record ArticleDto(
    Guid Id,
    string Title,
    string TreePath,
    bool EmbeddingPending,
    string Status,
    DateTime CreatedAt,
    DateTime UpdatedAt,
    List<string>? ConceptTags = null,
    int RelatedCount = 0,
    int RelatedStrength = 0,
    bool Protected = false,
    string? ProtectionHint = null,
    string? Version = null);

// What the article is now, when a save was based on an older version (HTTP 409, code VersionMismatch).
public record ArticleConflictDto(
    string CurrentVersion,
    string CurrentTitle,
    string CurrentTreePath,
    DateTime CurrentUpdatedAt,
    string? CurrentContent,
    List<string>? CurrentTags = null);

public record ArticleContentDto(Guid Id, string Content);

public record EditContentDto(Guid Id, bool Protected, bool Unlocked, string? Content, int? UnlockExpiresInSeconds = null, int? UnlockDurationSeconds = null);

public record UnlockArticleDto(Guid Id, string Content, int? UnlockExpiresInSeconds = null, int? UnlockDurationSeconds = null);

public record UnlockDurationDto(int UnlockExpiresInSeconds, int UnlockDurationSeconds);

public record SessionStatusDto(bool IsUnlocked);

public record SessionSettingsDto(int ExpireHours, bool SlidingExpiration);

public record FolderInfoDto(Guid Id, string Path, string Name, int ArticleCount, DateTime CreatedAt, DateTime UpdatedAt, bool IsSystem = false);

public record TreeChildrenDto(
    string Path,
    List<FolderInfoDto> Folders,
    List<ArticleDto> Articles,
    bool IsReadOnly = false,
    bool IsSystem = false);

public record FolderPermissionsDto(string Path, bool CanRead, bool CanWrite, bool IsReadOnly);

public record ReadOnlyPathsDto(string[] Paths);

public record SearchResponseDto(
    List<FolderInfoDto> Folders,
    List<ArticleDto> Articles,
    int Page = 1,
    int PageSize = 0,
    int Total = 0,
    bool HasMore = false);

public record ConceptTagDto(string Name, int ArticleCount);

public record ConceptGraphEdgeDto(string Source, string Target, int Weight);

public record RelatedArticleDto(
    Guid Id,
    string Title,
    string TreePath,
    List<string> SharedConcepts,
    int Strength,
    List<string>? Reasons = null,
    int? SemanticPercent = null,
    bool PossibleDuplicate = false);

public record SnapshotDto(Guid? FileId, string FileName, long SizeBytes, DateTime CreatedAt);

public record ActivityItemDto(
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

public record ActivityResponseDto(
    List<ActivityItemDto> Items,
    int Total,
    int Offset,
    int Limit);

// Locked: sealed under the article's passphrase and not unlocked in this browser session.
public record CommentDto(int Id, Guid ArticleId, string Text, DateTime CreatedAt, bool Locked = false);

public record WhitelistEntryDto(
    Guid NodeId,
    string DisplayName,
    string Ed25519PublicKeyB64,
    string? ApiAddress,
    bool CanGenerateEmbeddings,
    string Status,
    DateTime CreatedAt,
    DateTime UpdatedAt,
    bool AutoAcceptRestore = false,
    bool AutoAcceptDekRotation = false,
    bool IsSuperadmin = false,
    // How blind copies trust this node's TLS endpoint: "pin", "public-ca" or null (not callable by blind copies); ADR 0007.
    string? TlsTrust = null,
    string? TlsSpki = null,
    string Ownership = "unknown",
    Guid? OwnerPersonId = null,
    string? OwnerLabel = null,
    bool NeedsReview = false,
    string? RuntimeKind = null,
    string? ReportedAppVersion = null,
    string? SuggestedOwnership = null,
    Guid? SuggestedOwnerPersonId = null,
    string? SuggestedOwnerLabel = null);

/// <summary>The answer to "Let blind copies call this node": the notice to show (the trade-off of the mode chosen) and the pin recorded.</summary>
public record HubSetDto(WhitelistEntryDto? Entry, string? Pin, bool PubliclyTrusted, string? Notice);

/// <summary>Whether another node changed the master password while this one kept the old slot.</summary>
public record MasterPasswordNoticeDto(bool IsStale, DateTime? ChangedAt, string? ChangedByNode);

/// <summary>Reply from POST /api/keys/change-password. <c>Message</c> is operator-facing prose
/// naming how many peers are still on the old password; it is shown verbatim.</summary>
public record ChangeMasterPasswordDto(int PeerCount, string Message);

public record NodeIdentityDto(Guid NodeId, string DisplayName, string Ed25519PublicKeyB64);

// CanAutoUnlock: true only for an agent owned by a superadmin (an agent's scope is its owner's,
// see AGENTS.md). Such a key
// can wake a locked node by itself; an ordinary user's agent cannot -- it only ever works while
// someone else has already unlocked the vault. Rendered in Admin/Profile so this is visible.
public record AgentDto(int Id, string Name, string? Description, string KeyPrefix, DateTime CreatedAt, DateTime? LastAccessedAt, long RequestCount, int OwnerUserId = 0, string? OwnerName = null, bool CanAutoUnlock = false);

public record AgentCreatedDto(int Id, string Name, string ApiKey, bool CanAutoUnlock = false);

// GET /api/session/lock-impact — what can put the master DEK back after a Lock. Agents are the
// superadmin-owned keys that re-unlock the process on their next request; OsAutoUnlockEnabled is
// the separate startup-only mechanism, which undoes a restart rather than a Lock.
public record LockImpactDto(
    List<AutoUnlockAgentDto> Agents,
    bool OsAutoUnlockEnabled,
    bool OsAutoUnlockSupported);

public record AutoUnlockAgentDto(int Id, string Name, int OwnerUserId, string? OwnerName);

public record ErrorDto(string Error);

public record LoginResult(
    bool Success,
    string? Error,
    bool IsLocked,
    string? Username,
    string? DisplayName,
    string? Role,
    string? UserId,
    string? MigratedSyntheticUsername,
    string? SecurityStamp,
    // The node could not take the sign-in now (another operation holds it): nothing is wrong with what was typed.
    bool IsBusy = false);

/// <summary>How the node answered the forgot-password request. <see cref="Refused"/> covers every "no" alike.</summary>
public enum RecoverAccessOutcome { Changed, Refused, TooManyAttempts, Invalid, Unavailable }

/// <param name="Message">What to show for <see cref="RecoverAccessOutcome.Invalid"/> (a password-rule message from the node); null otherwise.</param>
public record RecoverAccessResult(RecoverAccessOutcome Outcome, string? Message = null);

public record LoginResponse(int UserId, string Username, string DisplayName, string Role, bool IsUnlocked, string? MigratedSyntheticUsername = null, string? SecurityStamp = null);

/// <summary>How the node answered the anonymous password-hint lookup. <see cref="NoHint"/> covers an unknown name and a user without one alike.</summary>
public enum PasswordHintLookupOutcome { Found, NoHint, TooManyAttempts, Invalid, Unavailable }

/// <param name="Hint">The stored hint for <see cref="PasswordHintLookupOutcome.Found"/>; null otherwise.</param>
/// <param name="Message">The node's one sentence for <see cref="PasswordHintLookupOutcome.NoHint"/> (and a rule message for <see cref="PasswordHintLookupOutcome.Invalid"/>).</param>
public record PasswordHintLookupResult(PasswordHintLookupOutcome Outcome, string? Hint = null, string? Message = null);

/// <summary>The recovery-key state of the node, as GET /api/keys/recovery-status reports it (no key material).</summary>
public record RecoveryKeyStatusDto(bool Required, bool Acknowledged, bool HasRecoveryKey, bool NoticeDismissed);

public record UserDto(int Id, string Username, string DisplayName, string Role, DateTime CreatedAt, DateTime? LastLoginAt, bool ChatAccess, Guid PersonId = default,
    string AccountState = "active", string? RemovalStatus = null, Guid? RemovalProcessId = null, bool Replicated = false);

/// <summary>A removal of a superadmin as the API shows it (release 2.12.0). Plain words only; no secret, no exception text.</summary>
public record OffboardingDto(
    Guid ProcessId, Guid PersonId, string Person, string Target, string? TargetRole, int Step, int StepCount, bool Open, bool DrivenHere, bool CanTakeOver,
    string? Outcome, DateTime StartedAt, DateTime? ClosedAt, string StartedBy, bool NeedsPassword, string Status,
    List<OffboardingStepDto> Steps, List<OffboardingReviewItemDto> Review, List<string> Bridges, List<string> Reminders,
    List<OffboardingServerDto>? Servers = null, string? Blocked = null);

/// <summary>The administrator's check of one shared server: <c>later</c>, <c>waiting</c>, <c>changed</c> or <c>clean</c>.</summary>
public record OffboardingServerDto(Guid NodeId, string NodeName, string State, string Why, string? CheckedBy, DateTime? CheckedAt, bool CanConfirm);

/// <summary>This server's own list of what an administrator looks through before telling the accounts node it is clean.</summary>
public record ServerCheckDto(string Fingerprint, List<ServerCheckSectionDto> Sections);

public record ServerCheckSectionDto(string Key, string Title, string Empty, List<ServerCheckItemDto> Items);

public record ServerCheckItemDto(string Label, string Note, bool Attention);

public record OffboardingStepDto(int Number, string Title, string State, string? Sentence, List<OffboardingWaitDto> Waits);

public record OffboardingWaitDto(Guid NodeId, string NodeName, string State, string? Why, bool OpenOnce, bool CanRevoke);

public record OffboardingReviewItemDto(string Id, string Kind, string Label, string Why, bool DefaultRemove, string? Decision, string? Reason, bool Applied, string? DecidedBy);

public record OffboardingDecisionDto(string ItemId, string Decision, string? Reason = null, string? Target = null);

public record SharedDoorBlockerDto(Guid NodeId, string DisplayName);

public record SharedDoorsStatusDto(
    Guid? AccountsHomeNodeId,
    string? AccountsHomeName,
    bool IsThisNodeAccountsHome,
    bool IsThisNodeShared,
    bool ShouldOfferAccountsHome,
    List<SharedDoorBlockerDto> BlockedSharedNodes,
    long LastIssuedVersion,
    long LatestReceivedVersion,
    long AppliedVersion,
    DateTime? AppliedAt,
    string? LastError,
    List<SharedDoorBlockerDto>? SkippedSharedNodes = null,
    bool AccountsHomeChanged = false);

public record AclEntryDto(int Id, Guid FolderId, string FolderPath, string Effect, DateTime CreatedAt, bool IsReadOnly = false);

public record RoleDto(
    string Name, string DisplayName, string? Description, bool IsSystem, string BasePolicy,
    int UserCount, int RuleCount, DateTime CreatedAt, DateTime UpdatedAt);

// No Id: role rules are keyed by (role, folder, effect), not a surrogate row id.
public record RoleAclEntryDto(
    string RoleName, Guid FolderId, string FolderPath, string Effect, bool IsReadOnly, DateTime CreatedAt);

public record ArticleVersionDto(
    Guid Id,
    int VersionNumber,
    string Title,
    string TreePath,
    string? UpdatedBy,
    DateTime CreatedAt,
    string? ReplacedKind = null);

public record ArticleVersionContentDto(
    Guid Id,
    int VersionNumber,
    string Title,
    string TreePath,
    string Content,
    DateTime CreatedAt);

public record MediaDto(Guid Id, string FileName, string ContentType, long FileSize, string Kind = "image", DateTime? CreatedAt = null);

public record MediaDownloadResult { public byte[] Data { get; init; } = []; public string ContentType { get; init; } = "application/octet-stream"; public string FileName { get; init; } = ""; }

public record InitStatusDto(bool Initialized);

public record CompactionPreviewDto(
    long HeadSeq, long MinSeq, int TotalEvents, int ActivePeerCount,
    long ProposedCp, bool CanCompact, string Reason,
    List<string> Warnings, List<PeerPositionDto> PeerPositions,
    int EventsToDelete, int EventsRemaining);

public record PeerPositionDto(Guid NodeId, long LastSequenceNum, DateTime UpdatedAt);
public record CompactionResultDto(long CpAfter, int EventsDeleted, string SnapshotFileName);

public record SnapshotCheckpointDto(
    long SequenceNum, Guid NodeId, DateTime CreatedAt,
    System.Text.Json.JsonElement Payload);

public record PeerPendingDekRotationDto(
    string EventId,
    string OriginatorNodeId,
    string OriginatorDisplayName,
    string RotationTs,
    bool Failed = false);

// ─── Favorites / branding ────────────────────────────────────────────────────

public record FavoriteItemDto(Guid Id, string Title, string TreePath, bool Protected);

/// <summary><c>ManualOrder</c> false means the list is in automatic alphabetical order.</summary>
public record FavoriteListDto(List<FavoriteItemDto> Items, bool ManualOrder);

/// <summary><c>IsCustom</c> false means <c>Name</c> is the built-in default, not a node override.</summary>
public record BrandingDto(string Name, bool IsCustom, string DefaultName);

