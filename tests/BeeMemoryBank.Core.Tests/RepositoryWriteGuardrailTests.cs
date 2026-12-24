using System.Reflection;
using System.Text.RegularExpressions;
using BeeMemoryBank.Core.Interfaces;

namespace BeeMemoryBank.Core.Tests;

/// <summary>
/// Fails when a type outside <c>BeeMemoryBank.Core</c> calls a repository write method that is not
/// on <see cref="AllowList"/>.
///
/// <para>
/// MCP write tools used to inject repositories directly and write through them, bypassing the
/// services that log sync events — that produced a folder that deleted only locally and never on
/// any peer, and tags that never propagated. Both call sites are fixed, but nothing stopped it
/// happening again: "the event log sees every write" was a paragraph in AGENTS.md, a convention
/// someone has to remember. This test makes it a build failure instead.
/// </para>
///
/// <para>
/// Deliberately NOT <c>internal</c> + <c>InternalsVisibleTo</c>: there are ~80-plus existing direct
/// call sites across server/desktop/mobile, and deciding which of those legitimately predate any
/// service (bootstrap, node-local tables that are never synced, the sync wire protocol itself) from
/// which are the next version of the folder/tag bug is judgement work, not something a mechanical
/// compiler visibility sweep can decide unattended. <see cref="AllowList"/> is that judgement,
/// recorded once, in a place a reviewer can see change with every PR.
/// </para>
///
/// <para>
/// <b>Source scan, not reflection, for the call sites.</b> Reflection only sees IL in a method body;
/// telling "calls <c>_articleRepo.CreateAsync(...)</c>" from "calls
/// <c>_articleService.CreateAsync(...)</c>" from IL means resolving every <c>callvirt</c> target
/// against the interfaces below anyway, which is just a source-level answer wearing an IL-level
/// costume — and unlike a source scan, it can't point a failure message at a file and a line.
/// Reflection is still used for the OTHER half: which methods on those interfaces actually count as
/// a write. Hardcoding that list would silently go stale the moment a repository gained or renamed a
/// method (a sibling task is doing exactly that to ArticleRepository/FolderRepository as this test is
/// being written) — so instead this test reads the CURRENT shape of every <c>I*Repository</c>
/// interface off the compiled <c>BeeMemoryBank.Core</c> assembly and classifies each method by name:
/// <see cref="ReadPrefixes"/> is a short, deliberately conservative list of prefixes that are never a
/// write (<c>Get</c>, <c>List</c>, <c>Search</c>, <c>Count</c>, <c>Exists</c>, <c>Is</c>); everything
/// else defaults to "write". Defaulting to write means the occasional false positive — a check like
/// <c>ThrowIfWriteDenied</c> or a cache invalidation like <c>InvalidateVectorCache</c> would need an
/// AllowList entry if ever called from outside Core — but it never lets a real write through
/// unnoticed by starting from a wrong guess about a new method's name.
/// </para>
///
/// <para>
/// <b>What this test does NOT catch.</b> The allow-list is granted at (file, interface, method)
/// granularity, not per call site. Two entries below (see the comments on
/// <c>WhitelistEndpoints.cs</c> and <c>JoinEndpoints.cs</c>) are call sites that follow the same
/// "mutate, but publish the mesh event yourself first" discipline as their siblings in the same file
/// — except that these two specific ones do NOT publish the event, which is precisely the shape of
/// bug this test exists to prevent. They are allow-listed anyway (this test asserts access is
/// legitimate, not that every call site is bug-free — verifying "was the event actually published
/// three lines up" is a dataflow question no source-line scan answers honestly) and flagged instead
/// in the change that added this test. A human still has to read that.
/// </para>
///
/// <para>
/// <b>A write hidden inside a service is covered separately</b>, because this scan only sees repository-typed
/// variables outside Core: see <see cref="TagTypes_ExposeNoPerArticleWriteBesidesTheTransactionalSetter"/> and
/// <see cref="SetForArticleAsync_IsOnlyCalledWhereTheArticleEventIsWrittenInTheSameTransaction"/> for tags (the case that
/// slipped through: <c>bee_add_tags</c>, BMB-343), and <c>McpWriteToolEventContractTests</c> in Integration.Tests for every
/// MCP tool, which checks what a real call leaves in the event log instead of reading source.
/// </para>
/// </summary>
public class RepositoryWriteGuardrailTests
{
    private static readonly string[] ScanRoots = ["server", "desktop", "mobile"];

    /// <summary>Method-name prefixes that are never a write. Everything else defaults to "write" — see the class doc comment for why that default is the safe direction.</summary>
    private static readonly string[] ReadPrefixes = ["Get", "List", "Search", "Count", "Exists", "Is"];

    private sealed record AllowedCall(string File, string Interface, string Method, string Reason);

    // Shared reasons for entries whose justification is identical across many call sites, so the
    // list below reads as "what" without repeating "why" fifty times.
    private const string InviteLedgerReason =
        "tbl_blind_invite is this node's own ledger of the invitations it made and their redemptions: local by construction (not in SnapshotTables.Replicated), " +
        "no LamportTs/SourceNodeId on a row, so there is no sync event to log; every change writes its own audit line.";

    private const string AuditLogReason =
        "IAuditLogRepository is the local admin-activity audit trail (no LamportTs/SourceNodeId on " +
        "the row, DeleteOlderThanAsync is its only other write) — it is not the sync event log this " +
        "guardrail protects, and there is no AuditLogService to route it through.";

    private const string BootstrapReason =
        "Node bootstrap (standalone init or join): runs before any user, session or service exists, " +
        "so there is nothing yet to route the write through. Mirrors the equivalent server endpoint.";

    private const string NodeLocalSettingReason =
        "Node-local admin setting on tbl_node_identity — the interface's own doc comment says it is " +
        "never synced, so there is no sync event for a service to log.";

    /// <summary>
    /// Every (file, interface, method) triple that is known to call a repository write method
    /// directly from outside <c>BeeMemoryBank.Core</c>, with the one-line reason it is legitimate.
    /// A new triple that shows up here without a reason is exactly the failure this test is for:
    /// route the write through the service that logs the event, or add it here with a reason a
    /// reviewer can push back on.
    /// </summary>
    private static readonly AllowedCall[] AllowList =
    [
        // ── Node bootstrap: server/BeeMemoryBank.Api/Endpoints/InitEndpoints.cs (standalone) and
        // JoinEndpoints.cs (join an existing network), plus mobile's own copy of the same two flows
        // for a phone acting as its own node. All of it runs before InitializationService says the
        // node is initialized — there is no session, no unlocked vault, nothing to log an event
        // against yet.
        new("server/BeeMemoryBank.Api/Endpoints/InitEndpoints.cs", "INodeIdentityRepository", "CreateAsync", BootstrapReason),
        new("server/BeeMemoryBank.Api/Endpoints/InitEndpoints.cs", "IKeySlotRepository", "CreateAsync", BootstrapReason),
        new("server/BeeMemoryBank.Api/Endpoints/InitEndpoints.cs", "IUserRepository", "CreateAsync", BootstrapReason),
        new("server/BeeMemoryBank.Api/Endpoints/InitEndpoints.cs", "INodeIdentityRepository", "StoreSentinelAsync", BootstrapReason),
        new("server/BeeMemoryBank.Api/Endpoints/InitEndpoints.cs", "IWhitelistRepository", "CreateAsync", BootstrapReason),
        new("server/BeeMemoryBank.Api/Endpoints/InitEndpoints.cs", "ISyncPositionRepository", "UpsertAsync", BootstrapReason),
        new("server/BeeMemoryBank.Api/Endpoints/InitEndpoints.cs", "INodeIdentityRepository", "MarkInitialSyncCompletedAsync", BootstrapReason),

        new("mobile/BeeMemoryBank.Phone.Shared/Services/NodeSetupService.cs", "INodeIdentityRepository", "CreateAsync", BootstrapReason),
        new("mobile/BeeMemoryBank.Phone.Shared/Services/NodeSetupService.cs", "IKeySlotRepository", "CreateAsync", BootstrapReason),
        new("mobile/BeeMemoryBank.Phone.Shared/Services/NodeSetupService.cs", "IUserRepository", "CreateAsync", BootstrapReason),
        new("mobile/BeeMemoryBank.Phone.Shared/Services/NodeSetupService.cs", "INodeIdentityRepository", "StoreSentinelAsync", BootstrapReason),
        new("mobile/BeeMemoryBank.Phone.Shared/Services/NodeSetupService.cs", "IWhitelistRepository", "CreateAsync", BootstrapReason),
        new("mobile/BeeMemoryBank.Phone.Shared/Services/NodeSetupService.cs", "ISyncPositionRepository", "UpsertAsync", BootstrapReason),
        new("mobile/BeeMemoryBank.Phone.Shared/Services/NodeSetupService.cs", "INodeIdentityRepository", "MarkInitialSyncCompletedAsync", BootstrapReason),

        // A blind node (BMB_ROLE=blind) has no setup wizard: its identity row is created on first
        // start, before anything could be logged — and a blind node never logs events at all.
        new("server/BeeMemoryBank.Api/Startup/BlindRoleStartup.cs", "INodeIdentityRepository", "CreateAsync", BootstrapReason),

        // ── The restore bootstrap (RecoveryRestoreService): the same position as the setup wizard
        // above, reached from the other end — the node is being given an identity, a slot, an admin
        // and a sentinel on the way UP, so there is no vault to log into yet and no event this write
        // could carry. Its Lamport clock is raised only after the bootstrap, deliberately: the node
        // has to end strictly above the imported state, which is not known until the import is done.
        // These three are node-local by construction — identity, sentinel, "first pull finished" —
        // none of them is replicated content. They became visible to this scanner when the bootstrap
        // gained its resume path (the helper's `INodeIdentityRepository nodeRepo` parameter made the
        // variable name repository-typed for the whole file); the review that added them is here.
        new("server/BeeMemoryBank.Api/Services/Recovery/RecoveryRestoreService.cs", "INodeIdentityRepository", "CreateAsync", BootstrapReason),
        new("server/BeeMemoryBank.Api/Services/Recovery/RecoveryRestoreService.cs", "INodeIdentityRepository", "StoreSentinelAsync", BootstrapReason),
        new("server/BeeMemoryBank.Api/Services/Recovery/RecoveryRestoreService.cs", "INodeIdentityRepository", "MarkInitialSyncCompletedAsync",
            "Marks this node's own first pull as done (tbl_node_identity.initial_sync_completed, no LamportTs/SourceNodeId) — the interface's doc comment lists it as node-local, never synced."),

        // The recovery-key step's flags (release 2.7.5): node-local tbl_node_identity settings, no
        // LamportTs/SourceNodeId, never announced to peers, so there is no sync event to log.
        new("server/BeeMemoryBank.Api/Endpoints/KeyEndpoints.cs", "INodeIdentityRepository", "SetRecoveryKeyAcknowledgedAtAsync", NodeLocalSettingReason),
        new("server/BeeMemoryBank.Api/Endpoints/KeyEndpoints.cs", "INodeIdentityRepository", "SetRecoveryKeyNoticeDismissedAtAsync", NodeLocalSettingReason),

        // /api/join is reached AFTER the joining node already exists, by the node it is joining —
        // that side is past bootstrap, so it earns its allow-list entries individually below rather
        // than sharing BootstrapReason.
        new("server/BeeMemoryBank.Api/Endpoints/JoinEndpoints.cs", "IWhitelistRepository", "CreateAsync",
            "New peer: logs eventLogger.LogWhitelistAddAsync FIRST and stamps the returned version onto the row before creating it, exactly the discipline this guardrail wants."),
        new("server/BeeMemoryBank.Api/Endpoints/JoinEndpoints.cs", "IWhitelistRepository", "UpdateAsync",
            "Re-join with the same key: updates DisplayName/ApiAddress WITHOUT publishing a whitelist_update event first, unlike the sibling create-branch three lines below and unlike WhitelistEndpoints' own /address handler. " +
            "The re-join branch now publishes a whitelist_update first and stamps the row with that version; the direct write is what applies it locally."),
        new("server/BeeMemoryBank.Api/Endpoints/JoinEndpoints.cs", "IWhitelistRepository", "RevokeAsync",
            "POST /api/join/abort takes back the row of a failed join: publishes eventLogger.LogWhitelistRevokeAsync FIRST and stamps the returned version before revoking, exactly the discipline this guardrail wants."),
        new("server/BeeMemoryBank.Api/Endpoints/JoinEndpoints.cs", "IAuditLogRepository", "LogAsync", AuditLogReason),

        // ── Node-local settings: tbl_node_identity holds this node's own configuration, and every
        // one of these is documented on INodeIdentityRepository as never synced (each node brands,
        // times out and toggles itself independently) — there is no sync event to log.
        new("server/BeeMemoryBank.Api/Endpoints/BrandingEndpoints.cs", "INodeIdentityRepository", "SetBrandNameAsync", NodeLocalSettingReason),
        new("server/BeeMemoryBank.Api/Endpoints/KeyEndpoints.cs", "INodeIdentityRepository", "ClearMasterPasswordNoticeAsync", NodeLocalSettingReason),
        new("server/BeeMemoryBank.Api/Endpoints/KeyEndpoints.cs", "INodeIdentityRepository", "SetMasterPasswordChangedLocallyAtAsync", NodeLocalSettingReason),
        new("server/BeeMemoryBank.Api/Endpoints/SearchMetricsEndpoints.cs", "INodeIdentityRepository", "SetCanGenerateEmbeddingsAsync", NodeLocalSettingReason),
        new("server/BeeMemoryBank.Api/Endpoints/SessionEndpoints.cs", "INodeIdentityRepository", "SetSessionSettingsAsync", NodeLocalSettingReason),
        // The recovery-key password reset (POST /api/session/recover-access and `bmb user reset-password`) does the same node-local
        // bookkeeping as the Admin -> Master Password page in KeyEndpoints above: this node's own "password changed" notice and timestamp.
        // The mesh is told separately, by the master_password_changed event (EventLogger, in the endpoint; deferred while locked).
        new("server/BeeMemoryBank.Api/Endpoints/SessionEndpoints.cs", "INodeIdentityRepository", "ClearMasterPasswordNoticeAsync", NodeLocalSettingReason),
        new("server/BeeMemoryBank.Api/Endpoints/SessionEndpoints.cs", "INodeIdentityRepository", "SetMasterPasswordChangedLocallyAtAsync", NodeLocalSettingReason),
        new("server/BeeMemoryBank.Cli/Commands/UserCommand.cs", "INodeIdentityRepository", "ClearMasterPasswordNoticeAsync", NodeLocalSettingReason),
        new("server/BeeMemoryBank.Cli/Commands/UserCommand.cs", "INodeIdentityRepository", "SetMasterPasswordChangedLocallyAtAsync", NodeLocalSettingReason),

        // ── Protocol a peer last declared (plan 3.1, migration 028): this node's own observation of
        // who it talked to, written after the peer authenticated. Never replicated, no event.
        new("server/BeeMemoryBank.Api/Endpoints/SyncEndpoints.cs", "IWhitelistRepository", "RecordProtocolVersionAsync",
            "Records the protocol an authenticated peer declared; a local observation, never replicated."),
        // Step A (docs/design/step-a-spec.md 5.2): the same kind of observation, the capabilities and version a peer showed
        // at authenticate and report-position; the readiness report reads them. Never replicated, no event.
        new("server/BeeMemoryBank.Api/Endpoints/SyncEndpoints.cs", "IWhitelistRepository", "RecordCapabilitiesAsync",
            "Records the capabilities and version an authenticated peer showed; a local observation, never replicated."),

        // ── Agents: node-local identity, "created, authenticated, and revoked per-node. They are
        // never synchronized to other nodes." (file header of AgentEndpoints.cs). No AgentService
        // exists — the endpoint IS the only writer, by design.
        new("server/BeeMemoryBank.Api/Endpoints/AgentEndpoints.cs", "IAgentRepository", "CreateAsync",
            "Agents are a node-local identity, never synchronized (file header) — no AgentService exists."),
        new("server/BeeMemoryBank.Api/Endpoints/AgentEndpoints.cs", "IAgentRepository", "DeleteAsync",
            "Agents are a node-local identity, never synchronized (file header) — no AgentService exists."),
        new("server/BeeMemoryBank.Api/Middleware/AgentAuthMiddleware.cs", "IAgentRepository", "UpdateAccessAsync",
            "Bumps last-accessed/request-count on every authenticated request; explicitly non-critical (wrapped in a try/catch that swallows failure) local telemetry, not vault content."),

        // ── Remote API tokens: a node-local credential record for cross-instance polling
        // (RemoteAuthEndpoints.cs doc comment). The token itself never leaves this node's database;
        // what leaves is the opaque bearer value handed to the caller once.
        new("server/BeeMemoryBank.Api/Endpoints/RemoteAuthEndpoints.cs", "IRemoteApiTokenRepository", "CreateAsync",
            "Issues a node-local credential record for cross-instance polling; not synced vault content."),
        new("server/BeeMemoryBank.Api/Middleware/AgentAuthMiddleware.cs", "IRemoteApiTokenRepository", "TouchAsync",
            "Sliding-expiry bump on successful auth; explicitly non-critical (wrapped in a try/catch that swallows failure) local telemetry."),

        // ── Favorites: "Node-local, like the users they belong to — nothing here is synced to other
        // nodes." (file header of FavoriteEndpoints.cs).
        new("server/BeeMemoryBank.Api/Endpoints/FavoriteEndpoints.cs", "IFavoriteRepository", "AddAsync", "Favorites are node-local (file header) — never synced."),
        new("server/BeeMemoryBank.Api/Endpoints/FavoriteEndpoints.cs", "IFavoriteRepository", "RemoveAsync", "Favorites are node-local (file header) — never synced."),
        new("server/BeeMemoryBank.Api/Endpoints/FavoriteEndpoints.cs", "IFavoriteRepository", "SetSortOrdersAsync", "Favorites are node-local (file header) — never synced."),
        new("server/BeeMemoryBank.Api/Endpoints/FavoriteEndpoints.cs", "IFavoriteRepository", "ClearSortOrdersAsync", "Favorites are node-local (file header) — never synced."),

        // ── Folder ACL: "ACL entries are node-local: they live only on this node and are not
        // propagated via sync." (file header of RestrictionEndpoints.cs, docs/architecture.md → Node
        // Topology). Role-scoped ACL rules on the same page go through RoleService instead — only
        // the per-USER rules are written directly here.
        new("server/BeeMemoryBank.Api/Endpoints/RestrictionEndpoints.cs", "IFolderAclRepository", "AddAsync", "Folder ACL rows are node-local, not propagated via sync (file header)."),
        new("server/BeeMemoryBank.Api/Endpoints/RestrictionEndpoints.cs", "IFolderAclRepository", "SetReadOnlyAsync", "Folder ACL rows are node-local, not propagated via sync (file header)."),
        new("server/BeeMemoryBank.Api/Endpoints/RestrictionEndpoints.cs", "IFolderAclRepository", "RemoveByUserAndFolderAsync", "Folder ACL rows are node-local, not propagated via sync (file header)."),

        // ── DEK rotation and restore: both are LOCAL progress trackers for an operation whose actual
        // commit/checkpoint event is logged elsewhere (DekRotationService / RestoreService). Neither
        // row carries a LamportTs/SourceNodeId — they record what THIS node has seen and done so far,
        // not synced content.
        new("server/BeeMemoryBank.Api/Endpoints/DekRotationEndpoints.cs", "IDekRotationStateRepository", "UpdateStateAsync",
            "tbl_dek_rotation_state is this node's local progress tracker for an in-flight rotation, not synced content — the rotation commit itself is a separate, already-logged sync event."),
        new("server/BeeMemoryBank.Api/Services/RestoreInitiatorService.cs", "IRestoreEventStateRepository", "UpdateStateAsync",
            "RestoreEventStateRow carries no LamportTs/SourceNodeId — it is this node's own progress tracker for an already-logged restore_network event, not synced content."),
        new("server/BeeMemoryBank.Api/Services/RestoreInitiatorService.cs", "IRestoreEventStateRepository", "UpsertAsync",
            "The same local progress row, made for the node that started the restore (a peer's row is made when its event is applied): not synced content."),

        // ── Concept-tag graph maintenance: a superadmin-only rebuild of a DERIVED cache (edges
        // computed from existing tag co-occurrence), not a content write — there is nothing for a
        // service to log because nothing new is being told to peers.
        new("server/BeeMemoryBank.Api/Endpoints/AdminEndpoints.cs", "IConceptTagRepository", "CheckAndRebuildEdgesAsync",
            "Rebuilds a derived cache (concept-tag graph edges) from data already present; not a content write with anything new to tell peers."),

        // ── The sync wire protocol's OWN endpoints, hosted under /api/sync/* in the Api project.
        // These calls ARE the mechanism the rest of this guardrail exists to protect — bookkeeping
        // for the protocol itself, not application content.
        new("server/BeeMemoryBank.Api/Endpoints/SyncEndpoints.cs", "ISyncPushPositionRepository", "UpdatePositionAsync",
            "Records how far a peer has pulled from this node — sync protocol bookkeeping, not content."),
        new("server/BeeMemoryBank.Api/Endpoints/SyncEndpoints.cs", "ISyncPushPositionRepository", "RecordReportedPositionAsync",
            "Records how far a peer SAYS it has applied our log (POST /api/sync/report-position) — the same protocol bookkeeping the entry above covers, in the column the blind node's log trimmer cuts at rather than the delivery watermark."),
        new("server/BeeMemoryBank.Api/Endpoints/SyncEndpoints.cs", "IBlobRepository", "StoreAsync",
            "Stores content-addressed blob bytes pushed by a peer during sync — this endpoint is the receiving side of the sync protocol itself."),
        new("server/BeeMemoryBank.Api/Services/Lan/NodeEndpointsAnnouncer.cs", "IEventLogRepository", "AppendAsync",
            "Publishes this node's own node_endpoints event (LAN sync): it ticks the clock, signs, writes the row through the applier and appends the event, the sequence RecoveryEventPublisher uses for the recovery events. This IS the event-logging path for this event type, not a bypass of one."),
        new("server/BeeMemoryBank.Api/Endpoints/PeerChannelEndpoints.cs", "IAuditLogRepository", "LogAsync",
            "Audits an address a person typed for a peer on THIS node only (tbl_peer_channel, LAN sync): local, never replicated, so there is no sync event to log; the line names the address by its fingerprint."),
        new("mobile/BeeMemoryBank.Mobile/Services/PeerChannelService.cs", "IAuditLogRepository", "LogAsync",
            "The Android app's \"Add an address\" and its removal: the same local, never replicated row of tbl_peer_channel as the Api's PeerChannelEndpoints, audited the same way."),
        new("server/BeeMemoryBank.Api/Endpoints/SnapshotEndpoints.cs", "IEventLogRepository", "AppendAsync",
            "Publishes a restore_network broadcast event: there is no LogRestoreNetworkAsync wrapper on IEventLogger for this rare event type, so the endpoint ticks the Lamport clock, signs and appends the SyncEvent itself — the same sequence IEventLogger's other Log*Async methods perform internally. This IS the event-logging path for this event type, not a bypass of one."),

        // ── Whitelist: WhitelistEndpoints owns whitelist mutations directly (no WhitelistService
        // exists); the expected discipline is that each handler publishes the corresponding mesh
        // event itself via IEventLogger before writing the row (see /superadmin and /address below,
        new("server/BeeMemoryBank.Api/Endpoints/WhitelistEndpoints.cs", "IWhitelistRepository", "UpdateAsync",
            "WhitelistEndpoints owns whitelist mutations directly and is expected to publish the mesh event itself first (see the /superadmin and /address handlers, which do). " +
            "Every handler in this file now publishes its whitelist_update before writing and stamps the row with the returned version; the direct write is what applies it locally."),
        new("server/BeeMemoryBank.Api/Endpoints/WhitelistEndpoints.cs", "IWhitelistRepository", "SetAutoAcceptRestoreAsync",
            "Per-peer local preference (whether THIS node auto-accepts restores from that peer) — not mesh state, so there is nothing to publish."),
        new("server/BeeMemoryBank.Api/Endpoints/WhitelistEndpoints.cs", "IWhitelistRepository", "SetAutoAcceptDekRotationAsync",
            "Per-peer local preference (whether THIS node auto-accepts DEK rotations from that peer) — not mesh state, so there is nothing to publish."),
        new("server/BeeMemoryBank.Api/Endpoints/WhitelistEndpoints.cs", "IWhitelistRepository", "RevokeAsync",
            "Publishes eventLogger.LogWhitelistRevokeAsync FIRST and stamps the returned version before revoking, exactly the discipline this guardrail wants."),

        // ── Local admin-activity audit trail. Same reason everywhere it appears; see AuditLogReason.
        new("server/BeeMemoryBank.Api/Endpoints/AgentEndpoints.cs", "IAuditLogRepository", "LogAsync", AuditLogReason),
        new("server/BeeMemoryBank.Api/Endpoints/BrandingEndpoints.cs", "IAuditLogRepository", "LogAsync", AuditLogReason),
        new("server/BeeMemoryBank.Api/Endpoints/DekRotationEndpoints.cs", "IAuditLogRepository", "LogAsync", AuditLogReason),
        new("server/BeeMemoryBank.Api/Endpoints/KeyEndpoints.cs", "IAuditLogRepository", "LogAsync", AuditLogReason),
        // The acknowledgement of a retired-key attention mark: a node-local marker, no event to log.
        new("server/BeeMemoryBank.Api/Endpoints/NodeIdentityEndpoints.cs", "IAuditLogRepository", "LogAsync", AuditLogReason),
        new("server/BeeMemoryBank.Api/Endpoints/RemoteAuthEndpoints.cs", "IAuditLogRepository", "LogAsync", AuditLogReason),
        new("server/BeeMemoryBank.Api/Endpoints/RestrictionEndpoints.cs", "IAuditLogRepository", "LogAsync", AuditLogReason),
        new("server/BeeMemoryBank.Api/Endpoints/RoleEndpoints.cs", "IAuditLogRepository", "LogAsync", AuditLogReason),
        new("server/BeeMemoryBank.Api/Endpoints/SnapshotEndpoints.cs", "IAuditLogRepository", "LogAsync", AuditLogReason),
        new("server/BeeMemoryBank.Api/Endpoints/UserEndpoints.cs", "IAuditLogRepository", "LogAsync", AuditLogReason),
        new("server/BeeMemoryBank.Api/Endpoints/SessionEndpoints.cs", "IAuditLogRepository", "LogAsync", AuditLogReason),
        new("server/BeeMemoryBank.Cli/Commands/UserCommand.cs", "IAuditLogRepository", "LogAsync", AuditLogReason),
        new("server/BeeMemoryBank.Api/Endpoints/WhitelistEndpoints.cs", "IAuditLogRepository", "LogAsync", AuditLogReason),
        new("server/BeeMemoryBank.Api/Endpoints/BlindRestoreEndpoints.cs", "IAuditLogRepository", "LogAsync", AuditLogReason),
        new("server/BeeMemoryBank.Api/Services/Recovery/BlindRestoreCodeService.cs", "IAuditLogRepository", "LogAsync", AuditLogReason),
        new("server/BeeMemoryBank.Api/Endpoints/ChatEndpoints.Providers.cs", "IAuditLogRepository", "LogAsync", AuditLogReason),

        // ── Blind node claim (BMB-43, plan 6.7): the restored device becomes this blind node's
        // superadmin LOCALLY. A blind node authors no events at all (its events are refused by every
        // receiver), and the new root of trust is meant to exist only here — no restore_network.
        new("server/BeeMemoryBank.Api/Endpoints/BlindRestoreEndpoints.cs", "IWhitelistRepository", "CreateAsync",
            "Blind node trusting a restored device locally: a blind node cannot publish whitelist_add, by design."),
        new("server/BeeMemoryBank.Api/Endpoints/BlindRestoreEndpoints.cs", "IWhitelistRepository", "UpdateAsync",
            "Blind node trusting a restored device locally: a blind node cannot publish whitelist_update, by design."),

        // ── Invitations to a blind copy (release 2.7, migration 041): tbl_blind_invite is this node's own ledger of the invitations it made and the redemptions it
        // received. It is local by construction (not in SnapshotTables.Replicated, so no snapshot, package or baseline carries a row) and its rows have no
        // LamportTs/SourceNodeId: there is no event to log. The device a confirmation enrols goes through IEventLogger (whitelist_add) and the sealed-secret service;
        // each change of the ledger writes its own audit line.
        new("server/BeeMemoryBank.Api/Services/Blind/BlindInviteService.cs", "IBlindInviteRepository", "TryInsertAsync", InviteLedgerReason),
        new("server/BeeMemoryBank.Api/Services/Blind/BlindInviteService.cs", "IBlindInviteRepository", "TryRedeemAsync", InviteLedgerReason),
        new("server/BeeMemoryBank.Api/Services/Blind/BlindInviteService.cs", "IBlindInviteRepository", "TryReplacePairCodeAsync", InviteLedgerReason),
        new("server/BeeMemoryBank.Api/Services/Blind/BlindInviteService.cs", "IBlindInviteRepository", "TryBeginConfirmAsync", InviteLedgerReason),
        new("server/BeeMemoryBank.Api/Services/Blind/BlindInviteService.cs", "IBlindInviteRepository", "TryConfirmAsync", InviteLedgerReason),
        new("server/BeeMemoryBank.Api/Services/Blind/BlindInviteService.cs", "IBlindInviteRepository", "TryExpireAsync", InviteLedgerReason),
        new("server/BeeMemoryBank.Api/Services/Blind/BlindInviteService.cs", "IBlindInviteRepository", "DeleteFinalBeforeAsync", InviteLedgerReason),

        // ── Blind node format-2 seed (step-a-spec 8.6, 9.2): the peers a package's signed blind manifest names are taken into
        // this node's whitelist locally, as the format-1 seed does (BlindSeedService.cs builds them through the concrete
        // repository). A blind node authors no event, so there is none to log.
        new("server/BeeMemoryBank.Api/Services/Blind/BlindSeedService.Format2.cs", "IWhitelistRepository", "CreateAsync",
            "Blind node taking the peers of a verified format-2 seed package locally: a blind node cannot publish whitelist_add, by design."),
    ];

    /// <summary>
    /// The allow-list must not rot: an entry that names an interface or a write method the discovery no longer finds protects nothing and hides
    /// that the discovery lost sight of something (this is how five interfaces fell out of the scan when they moved to the Vault assembly).
    /// </summary>
    [Fact]
    public void EveryAllowListEntry_NamesAnInterfaceAndAWriteMethodTheDiscoveryFinds()
    {
        var discovered = DiscoverWriteMethodsByInterface();
        discovered.Keys.Should().Contain(["IArticleRepository", "IAgentRepository", "IFavoriteRepository", "IArticleVersionRepository", "IProjectionMatrixRepository"],
            "the discovery must see the interfaces of both assemblies");
        var stale = AllowList
            .Where(a => !discovered.TryGetValue(a.Interface, out var methods) || !methods.Contains(a.Method))
            .Select(a => $"{a.File}: {a.Interface}.{a.Method}")
            .ToList();
        stale.Should().BeEmpty("every allow-list entry must match an interface and write method that exist");
    }

    [Fact]
    public void RepositoryWriteMethods_AreOnlyCalledFromCoreOrTheAllowList()
    {
        var repoRoot = FindRepoRoot();
        var writeMethodsByInterface = DiscoverWriteMethodsByInterface();

        writeMethodsByInterface.Should().NotBeEmpty(
            "reflection must actually find I*Repository interfaces on the Core assembly — an empty " +
            "result would make every call site below look clean by accident");

        var allowedLookup = AllowList.ToLookup(a => (a.File, a.Interface, a.Method));

        // Longest-first purely defensively: none of today's interface names is a prefix of another,
        // but nothing guarantees that stays true forever, and alternation order would matter if it stopped.
        var declRegex = new Regex(
            @"\b(" + string.Join("|", writeMethodsByInterface.Keys.OrderByDescending(n => n.Length).Select(Regex.Escape)) + @")\??\s+([A-Za-z_][A-Za-z0-9_]*)\b");

        var failures = new List<string>();
        var filesScanned = 0;
        var declarationsFound = 0;

        foreach (var root in ScanRoots)
        {
            var dir = Path.Combine(repoRoot, root);
            if (!Directory.Exists(dir)) continue;

            foreach (var file in Directory.EnumerateFiles(dir, "*.cs", SearchOption.AllDirectories))
            {
                var normalized = file.Replace('\\', '/');
                if (normalized.Contains("/bin/") || normalized.Contains("/obj/")) continue;

                var relative = Path.GetRelativePath(repoRoot, file).Replace('\\', '/');

                filesScanned++;
                var text = File.ReadAllText(file);

                // Every repository-typed field/parameter/local declared in this file, by variable
                // name — covers constructor injection (fields and primary-constructor parameters)
                // and minimal-API handler parameters alike, since both are "Type name" text.
                var varToInterfaces = new Dictionary<string, HashSet<string>>();
                foreach (Match m in declRegex.Matches(text))
                {
                    var set = varToInterfaces.TryGetValue(m.Groups[2].Value, out var existing)
                        ? existing
                        : varToInterfaces[m.Groups[2].Value] = [];
                    set.Add(m.Groups[1].Value);
                }
                if (varToInterfaces.Count == 0) continue;
                declarationsFound += varToInterfaces.Count;

                foreach (var (varName, ifaces) in varToInterfaces)
                {
                    var methodToIfaces = new Dictionary<string, HashSet<string>>();
                    foreach (var iface in ifaces)
                    {
                        if (!writeMethodsByInterface.TryGetValue(iface, out var writeMethods)) continue;
                        foreach (var method in writeMethods)
                        {
                            var set = methodToIfaces.TryGetValue(method, out var existing) ? existing : methodToIfaces[method] = [];
                            set.Add(iface);
                        }
                    }
                    if (methodToIfaces.Count == 0) continue;

                    var callRegex = new Regex(
                        @"\b" + Regex.Escape(varName) + @"\s*\.\s*(" +
                        string.Join("|", methodToIfaces.Keys.Select(Regex.Escape)) + @")\s*\(");

                    foreach (Match cm in callRegex.Matches(text))
                    {
                        var method = cm.Groups[1].Value;
                        var candidateIfaces = methodToIfaces[method];
                        if (candidateIfaces.Any(iface => allowedLookup[(relative, iface, method)].Any()))
                            continue;

                        var lineNo = CountLines(text, cm.Index);
                        var snippet = LineAt(text, lineNo).Trim();
                        var ifaceLabel = string.Join(" or ", candidateIfaces.OrderBy(x => x, StringComparer.Ordinal));

                        failures.Add(
                            $"{relative}:{lineNo}: `{snippet}` — {ifaceLabel}.{method}(...) is a repository " +
                            "write called directly from outside BeeMemoryBank.Core. Route it through the " +
                            "service that logs the sync event, or — if this call site genuinely has no event " +
                            $"to log — add (\"{relative}\", \"{ifaceLabel}\", \"{method}\") to AllowList in " +
                            "RepositoryWriteGuardrailTests.cs with a one-line reason.");
                    }
                }
            }
        }

        filesScanned.Should().BeGreaterThan(50,
            "the scanner must actually be reading source files under server/desktop/mobile — an " +
            "empty result would look like a pass forever");
        declarationsFound.Should().BeGreaterThan(10,
            "the scanner must actually be finding repository-typed declarations in those files");

        failures.Should().BeEmpty(
            $"every direct repository write from outside BeeMemoryBank.Core must be justified in " +
            $"AllowList (see RepositoryWriteGuardrailTests.cs). All {failures.Count} finding(s):" +
            Environment.NewLine + string.Join(Environment.NewLine, failures.Select(f => "  - " + f)));
    }

    // ── The hole the scan above cannot see: a bare write that hides INSIDE a service ───────────────────────────────
    //
    // `bee_add_tags` / `bee_remove_tag` called `ConceptTagService.AddToArticleAsync` / `RemoveFromArticleAsync`: a
    // service-looking name over a bare tag-table write. The scan above only looks at variables typed as a repository
    // interface and only outside Core, so a service in Core that forwards a write without logging an event is invisible
    // to it. The tag set is part of the state a peer rebuilds from events (StateDigest), so such a write exists on one
    // node only and the next article_update from another node erases it. The two tests below close that door for tags;
    // McpWriteToolEventContractTests (Integration.Tests) closes it for every MCP tool by looking at the log itself.

    /// <summary>
    /// The only per-article tag writer the repository interface and the tag service may expose. It replaces the whole
    /// set and logs nothing, so it is meant to run INSIDE a transaction that also writes the article's event
    /// (<see cref="BareTagWriteCallers"/>). A second writer next to it — an "add one", a "remove one" — is the shape that
    /// was the bug: it appears here as a failure, and the way out is <c>ArticleService.AddTagsAsync/RemoveTagAsync</c>
    /// (read-modify-write under the article's lock, as an event), not a new entry.
    /// </summary>
    [Fact]
    public void TagTypes_ExposeNoPerArticleWriteBesidesTheTransactionalSetter()
    {
        var offenders = new List<string>();
        foreach (var type in new[] { typeof(IConceptTagRepository), typeof(BeeMemoryBank.Core.Services.ConceptTagService) })
        {
            foreach (var method in type.GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly))
            {
                var perArticle = method.GetParameters().Any(p => p.ParameterType == typeof(Guid)
                    && p.Name!.Contains("article", StringComparison.OrdinalIgnoreCase));
                if (!perArticle) continue;
                if (ReadPrefixes.Any(prefix => method.Name.StartsWith(prefix, StringComparison.Ordinal))) continue;
                if (method.Name == "SetForArticleAsync") continue;
                offenders.Add($"{type.Name}.{method.Name}");
            }
        }

        offenders.Should().BeEmpty(
            "a tag write that takes an article id and is not SetForArticleAsync is a write with no event of its own: " +
            "route it through ArticleService (CreateAsync/UpdateAsync/AddTagsAsync/RemoveTagAsync), which stores the tags and " +
            "the article_update event in one transaction");
    }

    /// <summary>
    /// Where <c>SetForArticleAsync</c> — the one tag write that logs nothing itself — may be called from: the two places
    /// that write the event in the same transaction. Anywhere else it is a tag change no peer hears about.
    /// </summary>
    private static readonly (string File, string Reason)[] BareTagWriteCallers =
    [
        ("libs/BeeMemoryBank.Vault/Core/Services/ArticleService.cs",
            "CreateAsync and UpdateAsync (and through it AddTagsAsync/RemoveTagAsync): the tags, the article row and the article event are one transaction."),
        ("libs/BeeMemoryBank.Sync/EventApplier.Article.cs",
            "Applies a peer's article_create/article_update, whose payload carries the tag set: the event already exists, it is the thing being applied."),
        ("libs/BeeMemoryBank.Core/Services/ConceptTagService.cs",
            "The service's own forward to the repository (it precomputes the embeddings outside the caller's transaction first)."),
    ];

    [Fact]
    public void SetForArticleAsync_IsOnlyCalledWhereTheArticleEventIsWrittenInTheSameTransaction()
    {
        var repoRoot = FindRepoRoot();
        var allowed = BareTagWriteCallers.Select(a => a.File).ToHashSet(StringComparer.Ordinal);
        var call = new Regex(@"\.\s*SetForArticleAsync\s*\(");
        var failures = new List<string>();
        var filesScanned = 0;

        foreach (var root in new[] { "libs", "server", "desktop", "mobile" })
        {
            var dir = Path.Combine(repoRoot, root);
            if (!Directory.Exists(dir)) continue;
            foreach (var file in Directory.EnumerateFiles(dir, "*.cs", SearchOption.AllDirectories))
            {
                var normalized = file.Replace('\\', '/');
                if (normalized.Contains("/bin/") || normalized.Contains("/obj/")) continue;
                filesScanned++;

                var relative = Path.GetRelativePath(repoRoot, file).Replace('\\', '/');
                if (allowed.Contains(relative)) continue;
                // The repository implementation defines the method; it is not a call site.
                if (relative == "libs/BeeMemoryBank.Storage/Sqlite/ConceptTagRepository.cs") continue;

                var text = File.ReadAllText(file);
                foreach (Match m in call.Matches(text))
                {
                    var lineNo = CountLines(text, m.Index);
                    failures.Add($"{relative}:{lineNo}: `{LineAt(text, lineNo).Trim()}`");
                }
            }
        }

        filesScanned.Should().BeGreaterThan(200, "the scan must actually be reading the source tree");
        failures.Should().BeEmpty(
            "SetForArticleAsync replaces an article's tag set and writes no event, so a peer never hears of the change and " +
            "its next article_update erases it. Go through ArticleService (CreateAsync/UpdateAsync/AddTagsAsync/RemoveTagAsync). " +
            "Call sites found:" + Environment.NewLine + string.Join(Environment.NewLine, failures.Select(f => "  - " + f)));
    }

    /// <summary>
    /// Reflects over every <c>I*Repository</c> interface declared in
    /// <c>BeeMemoryBank.Core.Interfaces</c> and classifies each PUBLIC method as a write unless its
    /// name starts with one of <see cref="ReadPrefixes"/>. Runs against whatever the interfaces
    /// currently look like, so a repository method renamed or added after this test was written is
    /// picked up automatically — nothing here hardcodes a method name.
    /// </summary>
    private static Dictionary<string, HashSet<string>> DiscoverWriteMethodsByInterface()
    {
        // The repository interfaces live in two assemblies since the vault split (BMB-99), under the same namespace: the shared Core
        // and the full-node layer (agents, favourites, article versions, the projection matrix, chunk embeddings).
        var repositoryInterfaces = typeof(IArticleRepository).Assembly.GetTypes()
            .Concat(typeof(BeeMemoryBank.Core.Services.SessionService).Assembly.GetTypes())
            .Where(t => t.IsInterface
                     && t.Namespace == "BeeMemoryBank.Core.Interfaces"
                     && t.Name.StartsWith('I')
                     && t.Name.EndsWith("Repository", StringComparison.Ordinal));

        var result = new Dictionary<string, HashSet<string>>();
        foreach (var iface in repositoryInterfaces)
        {
            var writeMethods = new HashSet<string>();
            foreach (var method in iface.GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly))
            {
                if (ReadPrefixes.Any(prefix => method.Name.StartsWith(prefix, StringComparison.Ordinal)))
                    continue;
                writeMethods.Add(method.Name);
            }
            result[iface.Name] = writeMethods;
        }
        return result;
    }

    private static int CountLines(string text, int uptoIndex)
    {
        var line = 1;
        for (var i = 0; i < uptoIndex && i < text.Length; i++)
            if (text[i] == '\n') line++;
        return line;
    }

    private static string LineAt(string text, int lineNo)
    {
        var lines = text.Replace("\r\n", "\n").Split('\n');
        return lineNo - 1 < lines.Length ? lines[lineNo - 1] : "";
    }

    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "BeeMemoryBank.slnx")) ||
                File.Exists(Path.Combine(dir.FullName, "BeeMemoryBank.sln")))
                return dir.FullName;
            dir = dir.Parent;
        }

        throw new InvalidOperationException($"Could not locate the repo root from {AppContext.BaseDirectory}");
    }
}
