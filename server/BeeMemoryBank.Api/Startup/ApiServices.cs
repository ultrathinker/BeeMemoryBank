using System.Text.Encodings.Web;
using Microsoft.Extensions.DependencyInjection.Extensions;
using BeeMemoryBank.Api.Endpoints;
using BeeMemoryBank.Api.McpTools;
using BeeMemoryBank.Api.Models;
using BeeMemoryBank.Api.Services;
using BeeMemoryBank.Api.Services.BlindBackup;
using BeeMemoryBank.Api.Services.Recovery;
using BeeMemoryBank.Core;
using BeeMemoryBank.Core.Interfaces;
using BeeMemoryBank.Core.Services;
using BeeMemoryBank.Embeddings;
using BeeMemoryBank.Hosting.AspNetCore;
using BeeMemoryBank.Infrastructure;
using BeeMemoryBank.Infrastructure.Secrets;
using BeeMemoryBank.Media;
using BeeMemoryBank.Storage;
using BeeMemoryBank.Storage.Sqlite;
using BeeMemoryBank.Sync;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection.Extensions;
using BeeMemoryBank.Mdns;

namespace BeeMemoryBank.Api.Startup;

/// <summary>
/// Everything registered in the container, lifted out of Program.cs verbatim.
///
/// <para>Program.cs had grown to ~600 lines mixing four unrelated concerns — container setup,
/// one-shot startup work, the middleware chain and endpoint mapping — in one flat script where
/// the only thing separating them was a blank line. Ordering matters in all four, and differently
/// in each: registration order rarely matters, startup-task order almost always does, middleware
/// order is the pipeline. Splitting them makes each file a list of one kind of decision.</para>
///
/// <para>This is a move, not a rewrite: the statements are in their original order.</para>
/// </summary>
public static partial class ApiServices
{
    public static void AddBeeApiServices(this WebApplicationBuilder builder, string dataPath)
    {
// BMB_ROLE=blind (plan 3.4): a node that stores and relays the mesh's ciphertext but never holds
// the master DEK. Read from configuration (environment included) so a test host can set it per
// instance. Everything below that needs the DEK, a model or a human is left out in that role.
var role = new EnvironmentNodeRole(builder.Configuration["BMB_ROLE"]);
builder.Services.AddSingleton<INodeRole>(role);

// A background service letting an exception escape logs and stops only that loop rather than
// bringing down the whole API process (GenericWebHostService is an IHostedService, not a
// BackgroundService, so Kestrel startup/bind failures still stop the host).
builder.Services.Configure<HostOptions>(options =>
    options.BackgroundServiceExceptionBehavior = BackgroundServiceExceptionBehavior.Ignore);

builder.Services.AddStorage(dataPath);
builder.Services.AddCore();
builder.Services.AddMemoryCache();
builder.Services.AddSingleton<ScopedMemoryCache>();
// Order matters: AddOnnxEmbeddings must run BEFORE AddSync (AddSync calls AddEmbeddingServices
// internally, which registers HybridSearchService / EmbeddingProjectionService that depend on
// IEmbeddingGenerator being present). AddImageTranscoder must run before any scope resolves
// MediaService.
if (role.IsBlind)
    builder.Services.AddSingleton<IEmbeddingGenerator, BeeMemoryBank.Sync.Blind.BlindEmbeddingGenerator>();
else
    builder.Services.AddOnnxEmbeddings(dataPath);
builder.Services.AddImageTranscoder();
builder.Services.AddSync();
// Step A composition hooks (docs/design/step-a-spec.md 15.2): the format-2 writer a full hub serves with (H3, track 2),
// then baselines, join and restore (H4, track 3). Each is implemented in a file of its own track.
AddFormat2ApiServices(builder.Services, role, dataPath);
AddBaselineServices(builder.Services, role, dataPath);
builder.Services.AddRecoveryApi();
builder.Services.AddSingleton<SyncTokenStore>();
builder.Services.AddSingleton<BeeMemoryBank.Sync.IPeerRevocationCleanup>(sp => sp.GetRequiredService<SyncTokenStore>());
builder.Services.AddSingleton(sp => new BeeMemoryBank.Sync.NodeStateAnnouncer(
    sp.GetRequiredService<IServiceScopeFactory>(),
    sp.GetRequiredService<ILogger<BeeMemoryBank.Sync.NodeStateAnnouncer>>(),
    sp.GetService<BeeMemoryBank.Core.Interfaces.IVaultGate>(),
    sp.GetService<IHostEnvironment>()));
builder.Services.AddHostedService(sp => sp.GetRequiredService<BeeMemoryBank.Sync.NodeStateAnnouncer>());
// Per-node, not per-process: see SyncChallengeRateLimiter.
builder.Services.AddSingleton<BeeMemoryBank.Api.Endpoints.SyncEndpoints.SyncChallengeRateLimiter>();
// The leases of the long operations (BMB-311): per node as well, so two nodes hosted by one process never refuse each other.
builder.Services.AddSingleton<BeeMemoryBank.Api.Helpers.LongOperationGate>();
// The "forgot your password" endpoint's attempt buckets and pending announcement. A blind node has no
// users, no session endpoints and nobody to reset, so it does not carry it.
if (!role.IsBlind)
    builder.Services.AddSingleton<BeeMemoryBank.Api.Services.RecoveryAccessState>();
    builder.Services.AddSingleton<BeeMemoryBank.Api.Services.PasswordHintState>();
builder.Services.AddSingleton<BeeMemoryBank.Api.Services.IPublicHostValidator, BeeMemoryBank.Api.Services.DnsPublicHostValidator>();
// BMB_SYNC_INTERVAL_SECONDS: override scheduler tick (default 60s). Useful for tests with
// fast iteration; set to e.g. 5 to push/pull every 5s. Production should leave it unset.
TimeSpan? syncInterval = int.TryParse(Environment.GetEnvironmentVariable("BMB_SYNC_INTERVAL_SECONDS"), out var s) && s >= 1
    ? TimeSpan.FromSeconds(s) : null;
builder.Services.AddSyncScheduler(interval: syncInterval, periodicCleanupFactory: sp =>
    sp.GetRequiredService<SyncTokenStore>().CleanupExpired);
builder.Services.AddCleanupService();

// BMB_EMBEDDING_INTERVAL_SECONDS / BMB_EMBEDDING_BATCH_SIZE, BMB_INDEX_INTERVAL_SECONDS /
// BMB_INDEX_BATCH_SIZE: override the pending-embedding / pending-index processors' tick interval
// (default 5 min) and per-cycle batch size (default 50). Unset in production; useful for a
// one-time mass-import catch-up on an existing deployment where waiting out the default drip-feed
// schedule would take hours. See also POST /api/admin/search/embeddings/backfill for an
// on-demand full drain that doesn't require restarting the process at all.
TimeSpan? embeddingInterval = int.TryParse(Environment.GetEnvironmentVariable("BMB_EMBEDDING_INTERVAL_SECONDS"), out var eis) && eis >= 1
    ? TimeSpan.FromSeconds(eis) : null;
int? embeddingBatchSize = int.TryParse(Environment.GetEnvironmentVariable("BMB_EMBEDDING_BATCH_SIZE"), out var ebs) && ebs >= 1
    ? ebs : null;
if (!role.IsBlind)
    builder.Services.AddPendingEmbeddingProcessor(interval: embeddingInterval, batchSize: embeddingBatchSize);

TimeSpan? indexInterval = int.TryParse(Environment.GetEnvironmentVariable("BMB_INDEX_INTERVAL_SECONDS"), out var iis) && iis >= 1
    ? TimeSpan.FromSeconds(iis) : null;
int? indexBatchSize = int.TryParse(Environment.GetEnvironmentVariable("BMB_INDEX_BATCH_SIZE"), out var ibs) && ibs >= 1
    ? ibs : null;
if (!role.IsBlind)
    builder.Services.AddIndexProcessor(interval: indexInterval, batchSize: indexBatchSize);

// ── mDNS announce: advertise this node on the LAN (_beememorybank._tcp.local) ──
// Runs in the API because that is where the authoritative InvisibleModeService (registered by
// AddCore) and the node identity (INodeIdentityRepository) live — the announcer checks both on its
// refresh cycle and withdraws its announcement when invisible mode is on.
// BMB_MDNS_PORT / BMB_MDNS_HTTPS let the deployment supply the reachable port/HTTPS flag; the HTTPS
// flag's real wiring (a local CA) is a later task.
// BMB_MDNS_ENABLED=false turns the announcer off. bmbd sets it when nothing it serves is reachable
// from the network (the default desktop install listens on loopback only): announcing a port no
// peer can connect to is useless, and the multicast socket is what makes Windows Firewall ask the
// user to allow BeeMemoryBank.Api on public and private networks right after installation.
// A blind node is paired by code and dialled at the address in it; it never advertises itself.
if (!role.IsBlind && !string.Equals(builder.Configuration["BMB_MDNS_ENABLED"], "false", StringComparison.OrdinalIgnoreCase))
{
    builder.Services.AddMdnsAnnouncer(o =>
    {
        if (int.TryParse(Environment.GetEnvironmentVariable("BMB_MDNS_PORT"), out var port) && port > 0)
            o.Port = port;
        if (bool.TryParse(Environment.GetEnvironmentVariable("BMB_MDNS_HTTPS"), out var https))
            o.Https = https;
        // The desktop node (bmbd) hands the decision to the profile's "Devices on my network" setting: the announcer is
        // registered, but announces (and opens its multicast socket) only while the setting, or BMB_HTTPS_ENABLED=1, is on, and
        // withdraws when it goes off. The file is the one the node itself reads and writes, in the data folder.
        if (string.Equals(builder.Configuration["BMB_MDNS_FOLLOWS_NETWORK_SETTING"], "1", StringComparison.Ordinal))
        {
            // What the node's LAN listener really serves (network.listening.json, written by the Node): the sync surface on trusted networks and/or
            // the web surface, on the port it really holds. A port that could not be bound is not announced, a changed port is announced at the next
            // refresh, and the record is withdrawn when the listener stops. The name is in it only with the web surface (decision D5).
            var listenerState = new BeeMemoryBank.Infrastructure.Network.LanListenerState(dataPath);
            o.Announcement = () => listenerState.Read() is { Announceable: true } state
                ? new BeeMemoryBank.Infrastructure.Mdns.MdnsAnnouncement(state.Port, state.Sync && state.SyncAddresses.Count > 0, state.Web)
                : null;
            o.RefreshInterval = TimeSpan.FromSeconds(10);
        }
    });
}

// ── LAN sync of a desktop node (docs/design/lan-peer-sync.md): its mDNS browse for paired peers, and the announcement of its own endpoints ──
// bmbd says it is the desktop node (BMB_MDNS_FOLLOWS_NETWORK_SETTING=1): it runs the LAN listener whose state these follow. A server or Docker node has
// no LAN listener (its reverse proxy is its door) and announces nothing of it; a blind node authors nothing.
if (!role.IsBlind && string.Equals(builder.Configuration["BMB_MDNS_FOLLOWS_NETWORK_SETTING"], "1", StringComparison.Ordinal))
{
    var lanSettings = new BeeMemoryBank.Infrastructure.Network.NodeNetworkSettingsStore(dataPath);
    builder.Services.AddSingleton<BeeMemoryBank.Sync.Channels.PeerDiscoveryCache>();
    builder.Services.AddSingleton<BeeMemoryBank.Sync.Channels.IPeerDiscovery>(sp => sp.GetRequiredService<BeeMemoryBank.Sync.Channels.PeerDiscoveryCache>());
    builder.Services.AddMdnsBrowser();
    builder.Services.AddHostedService(sp => new BeeMemoryBank.Infrastructure.Mdns.MdnsPeerBrowser(
        sp.GetRequiredService<BeeMemoryBank.Mdns.MdnsBrowser>(),
        sp.GetRequiredService<BeeMemoryBank.Sync.Channels.PeerDiscoveryCache>(),
        () => lanSettings.Load().LanSync && !sp.GetRequiredService<BeeMemoryBank.Core.Services.InvisibleModeService>().IsInvisible,
        async ct =>
        {
            // The paired peers: only their records are noted (a flood of strangers' records fills nothing). A vault that cannot be read now notes none.
            try
            {
                using var scope = sp.GetRequiredService<IServiceScopeFactory>().CreateScope();
                var active = await scope.ServiceProvider.GetRequiredService<IWhitelistRepository>().GetAllActiveAsync();
                return active.Select(n => n.NodeId).ToHashSet();
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                return null;
            }
        },
        sp.GetRequiredService<ILogger<BeeMemoryBank.Infrastructure.Mdns.MdnsPeerBrowser>>()));
    builder.Services.AddScoped<BeeMemoryBank.Api.Services.Lan.NodeEndpointsPublisher>();
    builder.Services.AddHostedService(sp => new BeeMemoryBank.Api.Services.Lan.NodeEndpointsAnnouncer(
        sp.GetRequiredService<IServiceScopeFactory>(),
        sp.GetRequiredService<BeeMemoryBank.Core.Services.InvisibleModeService>(),
        sp.GetRequiredService<BeeMemoryBank.Core.Services.SessionService>(),
        dataPath,
        sp.GetRequiredService<ILogger<BeeMemoryBank.Api.Services.Lan.NodeEndpointsAnnouncer>>()));
}
builder.Services.AddHttpClient();
builder.Services.AddTransient<HttpClient>(sp =>
    sp.GetRequiredService<IHttpClientFactory>().CreateClient());

// Named client for a join by a typed address: no redirects, no system proxy, and the checked connect
// (a NAME that resolves to a link-local or cloud-metadata address is never dialled; LAN and Tailscale
// remain allowed for peer joins).
builder.Services.AddHttpClient(BeeMemoryBank.Api.Endpoints.SyncEndpoints.NoRedirectClientName)
    .ConfigurePrimaryHttpMessageHandler(() => BeeMemoryBank.Crypto.PeerHttp.NoRedirectHandler());
// Named client for /api/sync/probe-relay, whose target URL comes from a peer: same connector with
// HostAddressPolicy.IsPublic so a DNS rebind between the pre-check and connect cannot hit loopback,
// a private network, 100.64.0.0/10, or cloud metadata.
builder.Services.AddHttpClient(BeeMemoryBank.Api.Endpoints.SyncEndpoints.ProbeRelayClientName)
    .ConfigurePrimaryHttpMessageHandler(() => BeeMemoryBank.Crypto.PeerHttp.NoRedirectHandler(BeeMemoryBank.Api.Services.HostAddressPolicy.PublicNetwork));
builder.Services.AddHttpContextAccessor();

// Route CallerScope through HttpContext.Items so it survives child DI scopes.
// The MCP SDK (ModelContextProtocol) creates a fresh IServiceScope per tool invocation;
// a plain scoped CallerScopeHolder would be a brand-new instance there — defaulting to
// SystemCallerScope — which would silently bypass every folder ACL check. See
// HttpContextCallerScopeStore for details.
builder.Services.Replace(ServiceDescriptor.Scoped<ICallerScopeStore, HttpContextCallerScopeStore>());

builder.Services.AddScoped<IActorProvider, BeeMemoryBank.Api.Services.HttpActorProvider>();
BlindRoleServices.AddSnapshotService(builder.Services, dataPath, sp =>
    // GetRequiredService, not GetService: a SnapshotService without a session has no way to
    // encrypt, and CreateAsync then writes the vault out in the clear. That must not be
    // reachable by silently resolving null at the composition root.
    new SessionSnapshotKeyOperations(sp.GetRequiredService<BeeMemoryBank.Core.Services.SessionService>(),
        // Only in the blind role: the key a blind node signs its packages with.
        sp.GetService<IExternalNodeKey>(),
        reloadIdentity: () =>
        {
            using var scope = sp.GetRequiredService<IServiceScopeFactory>().CreateScope();
            return scope.ServiceProvider.GetRequiredService<INodeIdentityRepository>().GetAsync().GetAwaiter().GetResult();
        }));
// Singleton: RestoreInitiatorService holds in-memory progress state for /restore/progress polling.
// Task.Run flows in EventApplier and SnapshotEndpoints fire-and-forget, so the service must outlive
// the request scope. Scoped dependencies (repositories) are resolved via IServiceScopeFactory per
// operation to avoid capturing a single scope at construction time.
builder.Services.AddSingleton(sp => ActivatorUtilities.CreateInstance<RestoreInitiatorService>(sp, dataPath));
builder.Services.AddSingleton(sp => ActivatorUtilities.CreateInstance<DekRotationService>(sp, dataPath));
// The identity re-key gets the data folder too, so the offline re-key's lock refuses it (plan WS-A6): it replaces the
// vault's own registration (AddSync, which has no data folder).
builder.Services.Replace(ServiceDescriptor.Scoped(sp => ActivatorUtilities.CreateInstance<BeeMemoryBank.Sync.NodeIdentityRekeyService>(sp, dataPath)));
if (!role.IsBlind)
    builder.Services.AddSingleton<IDekRotationApplier>(sp => sp.GetRequiredService<DekRotationService>());
if (!role.IsBlind)
{
    // The removal of a superadmin (release 2.12.0, plan WS-E). S1 runs with the identity re-key and a signed request to the shared nodes, S2 with
    // the doors list (TryAdd: a test host may put its own steps in first).
    builder.Services.TryAddScoped<BeeMemoryBank.Core.Interfaces.IIdentityRekeyStep, BeeMemoryBank.Api.Services.Offboarding.IdentityRekeyStep>();
    builder.Services.TryAddScoped<BeeMemoryBank.Core.Interfaces.ISharedDoorsStep, BeeMemoryBank.Api.Services.Offboarding.SharedDoorsStep>();
    builder.Services.TryAddScoped<BeeMemoryBank.Sync.NodeStateStore>();
    builder.Services.AddSingleton(sp => ActivatorUtilities.CreateInstance<BeeMemoryBank.Api.Services.Offboarding.OffboardingService>(sp, dataPath));
    builder.Services.AddSingleton<BeeMemoryBank.Api.Services.Offboarding.OffboardingDriver>();
    builder.Services.AddHostedService(sp => sp.GetRequiredService<BeeMemoryBank.Api.Services.Offboarding.OffboardingDriver>());
}
// The copy of the database before a newer version migrates it (ApiStartWork); a blind node takes none.
builder.Services.AddSingleton<BeeMemoryBank.Vault.Upgrade.PreUpdateCopy>();
// LazySlotRewrapService is registered by AddSync() in Sync DI now (so CLI/mobile get it too).
if (!role.IsBlind)
{
    builder.Services.AddSingleton<BeeMemoryBank.Sync.IRestoreInitiator>(sp => sp.GetRequiredService<RestoreInitiatorService>());
    // Core-side retry contract: SessionService.UnlockCoreAsync resolves IRestoreRetrier to sweep
    // stuck restore events on every unlock (mirrors the DEK-rotation retry pattern).
    builder.Services.AddSingleton<IRestoreRetrier>(sp => sp.GetRequiredService<RestoreInitiatorService>());
}
builder.Services.AddSingleton(sp => ActivatorUtilities.CreateInstance<McpResponseManager>(sp, dataPath));
builder.Services.AddSingleton<DownloadTokenService>();
builder.Services.AddSingleton<BeeMemoryBank.Api.Services.ProtectedUnlockCache>();
// OsAutoUnlockService needs an OS-backed secret store (Windows DPAPI, macOS Keychain); registered as
// a conditional singleton so other code can resolve it as OsAutoUnlockService? (nullable) and safely
// get null on a platform without one (Linux/Docker).
// Both put the master DEK back into the session without anyone typing a password — which is why
// a blind node (plan 3.4) must not have them at all.
var platformSecretStore = UserSecretStores.CreateDefault(dataPath);
if (platformSecretStore.IsSupported && !role.IsBlind)
{
    builder.Services.AddSingleton<IUserSecretStore>(_ => platformSecretStore);
    builder.Services.AddSingleton(sp =>
        new BeeMemoryBank.Infrastructure.OsAutoUnlock.OsAutoUnlockService(
            sp.GetRequiredService<BeeMemoryBank.Core.Interfaces.IKeySlotRepository>(),
            sp.GetRequiredService<BeeMemoryBank.Core.Services.SessionService>(),
            dataPath,
            sp.GetRequiredService<IUserSecretStore>(),
            sp.GetService<ILogger<BeeMemoryBank.Infrastructure.OsAutoUnlock.OsAutoUnlockService>>(),
            sp.GetRequiredService<BeeMemoryBank.Core.Interfaces.IDbConnectionFactory>()));
    // ADR 0012: a v1 OS auto-unlock slot is sealed again as a v2 door after an unlock.
    builder.Services.AddSingleton<BeeMemoryBank.Core.Interfaces.IUnlockedDoorUpgrade>(sp =>
        sp.GetRequiredService<BeeMemoryBank.Infrastructure.OsAutoUnlock.OsAutoUnlockService>());
    // Keeps the vault open across the restart of a desktop app update (see the class).
    builder.Services.AddSingleton(sp =>
        new BeeMemoryBank.Infrastructure.OsAutoUnlock.UpdateUnlockHandoff(
            sp.GetRequiredService<BeeMemoryBank.Core.Services.SessionService>(),
            dataPath,
            secretStore: sp.GetRequiredService<IUserSecretStore>()));
}
builder.Services.AddHostedService<DownloadCleanupHostedService>();
builder.Services.AddHostedService<AuditLogPruningHostedService>();
if (!role.IsBlind)
{
    builder.Services.AddHostedService<BeeMemoryBank.Api.Services.RemoteAccountSyncScheduler>();
    // Moves legacy chat rows onto the node chat key: plaintext from before chat.db was encrypted at
    // rest, and ciphertext sealed directly under the master DEK from before the chat key
    // existed. Needs an unlocked vault — it polls and no-ops when locked rather than hooking unlock,
    // matching PendingEmbeddingProcessor. On a node with nothing legacy left (and on every fresh node)
    // a tick is one empty partial-index lookup per table.
    builder.Services.AddHostedService<BeeMemoryBank.Api.Services.ChatHistoryBackfillProcessor>();
    // Dream's nightly run and its sweep (plan 3.5): same condition and same polling shape as the backfill above - it
    // waits for a usable vault and does nothing while locked. Its other services are registered with the chat's below.
    builder.Services.AddHostedService<BeeMemoryBank.Api.Dream.DreamScheduler>();
}
// Same migration, run to completion right before every DEK rotation (initiator and peer), so no
// chat row is left sealed under a DEK the node is about to retire. See IDekRotationHook.
builder.Services.AddScoped<BeeMemoryBank.Core.Services.IDekRotationHook, ChatDekRotationHook>();
builder.Services.AddScoped(sp => ActivatorUtilities.CreateInstance<ZipExportService>(sp, dataPath));
builder.Services.AddScoped<CompactionService>();
// Blind node (BMB-54): /api/blind/status base fields, backups, jobs/CPU modes, console login, wipe.
builder.Services.AddBlindNodeServices(dataPath);
// Node reset lives in Core so the API endpoint and `bmb init reset` share one definition of
// "wipe"; the Api contributes chat.db cleanup through the hook interface.
builder.Services.AddScoped(sp => ActivatorUtilities.CreateInstance<BeeMemoryBank.Core.Services.NodeResetService>(sp, dataPath));
builder.Services.AddScoped<BeeMemoryBank.Core.Services.INodeResetHook, ApiStateResetHook>();
builder.Services.AddSingleton<SnapshotJoinCache>();
BlindRoleServices.AddMediaStorage(builder.Services, dataPath);

// ── AI chat ─────────────────────────────────────────────────────────────────────
// chat.db is a SEPARATE SQLite DB from beememorybank.db, owned entirely by the Api. Its
// ChatDbConnectionFactory is a distinct DI type (does NOT implement Core's IDbConnectionFactory)
// so it can never collide with BeeMemoryBank.Storage.DbConnectionFactory. NOT registered via
// AddStorage; schema created by ChatDbInitializer (not MigrationRunner / Storage/Migrations).
// See docs/ai-chat-implementation-plan.md §1 ("Chat DB").
// Built on first use, never at registration: its constructor opens a keep-alive connection to chat.db, and AddSealedVault replaces this registration with
// a keyed factory. An instance made here would be left behind by that, still holding the file open - on Windows no rename of chat.db (the swap of
// "Encrypt this node", the setup that ends with it) can pass until a garbage collection happens to finalize that orphan.
builder.Services.AddSingleton(_ => new ChatDbConnectionFactory(dataPath));
// The node chat key every chat.db ciphertext is sealed under (itself wrapped under the master DEK
// in tbl_node_data_key, which DEK rotation carries forward). Singleton: it caches the unwrapped key while
// the vault is unlocked and wipes it on SessionService.Locked.
builder.Services.AddSingleton<ChatDataProtector>();
builder.Services.AddScoped<ChatDbInitializer>();
// Whose a row of chat.db is, and what a restored vault database means for it.
builder.Services.AddScoped<ChatOwnership>();
builder.Services.AddScoped<BeeMemoryBank.Core.Interfaces.IDatabaseReplacedHook>(sp => sp.GetRequiredService<ChatOwnership>());
builder.Services.AddScoped<BeeMemoryBank.Core.Interfaces.IPersonRemovedHook>(sp => sp.GetRequiredService<ChatOwnership>());
builder.Services.AddScoped<ChatConversationRepository>();
builder.Services.AddScoped<ChatMessageRepository>();
builder.Services.AddScoped<ChatSettingsRepository>();
// chat_attachment CRUD (vision uploads + generated images) — chat.db only, never synced.
builder.Services.AddScoped<ChatAttachmentRepository>();
// Model providers (docs/ai-providers.md). Every request to a provider leaves through ProviderEgress, whatever protocol its client
// speaks: only to an approved provider's host, HTTPS (plain HTTP only for a provider marked local), no redirect followed (a 307/308
// would re-POST the whole conversation, decrypted article bodies included, wherever it pointed), no system proxy, and - for a
// provider on the open internet - sockets opened only to public addresses, judged on what the name resolved to (DNS rebinding).
// Two named clients, so a local provider's permission to use loopback and LAN addresses never applies to a public one's connection.
// The handlers are built in ProviderEgress.cs, with the checked connect (PeerSocketConnector).
builder.Services.AddHttpClient(BeeMemoryBank.Api.Services.Providers.ProviderEgress.PublicClientName)
    .ConfigurePrimaryHttpMessageHandler(() => BeeMemoryBank.Api.Services.Providers.ProviderEgress.PublicHandler());
builder.Services.AddHttpClient(BeeMemoryBank.Api.Services.Providers.ProviderEgress.LocalClientName)
    .ConfigurePrimaryHttpMessageHandler(() => BeeMemoryBank.Api.Services.Providers.ProviderEgress.LocalHandler());
builder.Services.AddSingleton<BeeMemoryBank.Api.Services.Providers.ProviderEgress>();
// One client per wire format (OpenAI chat format, Anthropic Messages, Gemini); the registry picks a provider's client by its protocol,
// and a protocol nobody registered stays refused. Each builds its requests by hand and sends only through ProviderEgress.
builder.Services.AddSingleton<BeeMemoryBank.Api.Services.Providers.IModelProtocolClient, BeeMemoryBank.Api.Services.Providers.OpenAiChatClient>();
builder.Services.AddSingleton<BeeMemoryBank.Api.Services.Providers.IModelProtocolClient, BeeMemoryBank.Api.Services.Providers.AnthropicMessagesClient>();
builder.Services.AddSingleton<BeeMemoryBank.Api.Services.Providers.IModelProtocolClient, BeeMemoryBank.Api.Services.Providers.GeminiClient>();
builder.Services.AddSingleton<BeeMemoryBank.Api.Services.Providers.ModelClientRegistry>();
builder.Services.AddScoped<BeeMemoryBank.Api.Services.Providers.ChatProviderRepository>();
builder.Services.AddScoped<BeeMemoryBank.Api.Services.Providers.ModelRouter>();
// Per-conversation destructive-op cap (in-memory singleton — see ChatDestructiveOpCounter).
builder.Services.AddSingleton<ChatDestructiveOpCounter>();
// Curated read-only tool surface for the native AI chat. Scoped (depends on the
// ambient CallerScope + SessionService, both request-scoped). See ChatToolDispatcher.
builder.Services.AddScoped<ChatToolDispatcher>();

// ── Dream ───────────────────────────────────────────────────────────────────────
// The sleep-time housekeeping of the notes (docs/dream.md): its tables live in chat.db (DreamSchema, created by
// ChatDbInitializer), its routes are /api/dream (superadmin, never an agent). Full node only: a blind node holds no
// plaintext to look at. Every class is registered here once, so the packages that fill them never edit this file; a
// run resolves the detectors and model tasks as IEnumerable in its own scope.
if (!role.IsBlind)
{
    builder.Services.AddScoped<BeeMemoryBank.Api.Dream.DreamStore>();
    builder.Services.AddSingleton<BeeMemoryBank.Api.Dream.DreamCoordinator>();
    builder.Services.AddScoped<BeeMemoryBank.Api.Dream.DreamRunner>();
    builder.Services.AddScoped<BeeMemoryBank.Api.Dream.DreamCorpusBuilder>();
    builder.Services.AddScoped<BeeMemoryBank.Api.Dream.IDreamDetector, BeeMemoryBank.Api.Dream.TagVariantsDetector>();
    builder.Services.AddScoped<BeeMemoryBank.Api.Dream.IDreamDetector, BeeMemoryBank.Api.Dream.UnusedTagsDetector>();
    builder.Services.AddScoped<BeeMemoryBank.Api.Dream.IDreamDetector, BeeMemoryBank.Api.Dream.EmptyFolderDetector>();
    builder.Services.AddScoped<BeeMemoryBank.Api.Dream.IDreamDetector, BeeMemoryBank.Api.Dream.TestLeftoversDetector>();
    builder.Services.AddScoped<BeeMemoryBank.Api.Dream.IDreamDetector, BeeMemoryBank.Api.Dream.ExactDuplicateDetector>();
    builder.Services.AddScoped<BeeMemoryBank.Api.Dream.IDreamDetector, BeeMemoryBank.Api.Dream.NearDuplicateDetector>();
    builder.Services.AddScoped<BeeMemoryBank.Api.Dream.IDreamDetector, BeeMemoryBank.Api.Dream.MisplacedArticleDetector>();
    builder.Services.AddScoped<BeeMemoryBank.Api.Dream.PairCandidateSource>();
    builder.Services.AddScoped<BeeMemoryBank.Api.Dream.IDreamModelClient, BeeMemoryBank.Api.Dream.ProviderDreamModelClient>();
    builder.Services.AddScoped<BeeMemoryBank.Api.Dream.IDreamModelTask, BeeMemoryBank.Api.Dream.PairVerdictTask>();
    builder.Services.AddScoped<BeeMemoryBank.Api.Dream.IDreamModelTask, BeeMemoryBank.Api.Dream.FolderReviewTask>();
    builder.Services.AddScoped<BeeMemoryBank.Api.Dream.IDreamModelTask, BeeMemoryBank.Api.Dream.TreeReviewTask>();
    builder.Services.AddScoped<BeeMemoryBank.Api.Dream.DreamAdviceValidator>();
    builder.Services.AddScoped<BeeMemoryBank.Api.Dream.DreamApplyService>();
    builder.Services.AddScoped<BeeMemoryBank.Api.Dream.DreamReferenceChecker>();
    builder.Services.AddScoped<BeeMemoryBank.Api.Dream.DreamPromptBuilder>();
}
BlindRoleServices.AddLargeBodyLimits(builder.Services);
builder.Services.AddOpenApi();

// The blind package (CONTRACTS §2): a full node builds it to seed, reseed and hand out replicas; a
// blind node builds it for an Android blind node.
BlindRoleServices.AddBlindPackageServices(builder.Services);
if (role.IsBlind)
{
    BlindRoleServices.AddBlindRoleServices(builder.Services, dataPath);
    BlindRoleServices.UseBlindHttps(builder);
}
else
{
    // The PC's side of blind nodes (plan 4.2, 5.2): pairing, pre-flight, reseed — and reseeding a
    // blind peer from the sync scheduler when it needs it.
    builder.Services.AddScoped<BlindPreflight>();
    // GET /api/blind/replica asks this when it builds a package: is this node a superadmin in the network?
    builder.Services.AddScoped<IReplicaProducerAuthority, BlindPreflightReplicaAuthority>();
    // The local flags table exists on every node; here it only holds the note of an adopted blind checkpoint (the
    // Blind nodes page, SyncClient.SyncWithPeerAsync). A blind node registers it with its own services.
    builder.Services.AddSingleton<BeeMemoryBank.Sync.Blind.BlindState>();
    // Which blind nodes need attention (BMB-77): judged on the sync loop's own clock of completed cycles and failure streaks.
    builder.Services.AddSingleton(sp => new BlindAlarmService(
        sp.GetRequiredService<TimeProvider>(),
        sp.GetRequiredService<BeeMemoryBank.Core.Services.InvisibleModeService>(),
        sp.GetRequiredService<BeeMemoryBank.Core.Services.SessionService>(),
        sp.GetService<BeeMemoryBank.Sync.SyncScheduler>()));
    // Built when the host starts (the sync loop's first cycle is seconds later), not at the first look at the Blind nodes page: it only
    // learns of the cycles it was there for, and until one completes after it exists the page and the alarms say "warming up".
    builder.Services.AddHostedService<BlindAlarmStarter>();
    builder.Services.AddSingleton<BlindNodeManager>();
    // The reachability of full peers on the status pages (docs/design/lan-peer-sync.md 10): a full node has LAN channels, a blind host has none.
    builder.Services.AddScoped<BeeMemoryBank.Api.Models.PeerContactView.ILanFactsSource, BeeMemoryBank.Api.Services.Lan.LanStatusFactsSource>();
    builder.Services.AddSingleton<BeeMemoryBank.Sync.Blind.IBlindPeerReseeder>(sp => sp.GetRequiredService<BlindNodeManager>());
    // Pairing an Android blind node, which calls one of the nodes above (plan section 10).
    builder.Services.AddSingleton<BeeMemoryBank.Api.Services.BlindPhone.BlindPhonePairingService>();
    // "Let blind copies call this node" (ADR 0007): the check of the address and the certificate before the row is saved.
    // No extra trust roots in production; a test registers its own after this (the same abstraction the blind apps use).
    builder.Services.AddSingleton(BeeMemoryBank.Crypto.TlsTrustAnchors.None);
    builder.Services.AddSingleton<HubTrustProbe>();
    // Invitations to a blind copy (release 2.7): made here, redeemed at /api/sync/invite/redeem, confirmed by the owner. Full node only: the table is local
    // to the node, the service needs the master key, and none of it is linked into the blind host (tools/blind-link/exclude.txt).
    builder.Services.AddScoped<BeeMemoryBank.Core.Interfaces.IBlindInviteRepository, BeeMemoryBank.Storage.Sqlite.BlindInviteRepository>();
    builder.Services.AddSingleton<BlindInviteRateLimits>();
    builder.Services.AddSingleton<BlindInviteService>();
    builder.Services.AddHostedService<BlindInviteSweeper>();
    AddMcp(builder.Services);
}

builder.Services.ConfigureHttpJsonOptions(options =>
{
    options.SerializerOptions.Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping;
    // Serialize enums as strings ("Idle", "Downloading", ...) instead of numeric. The Web proxy
    // deserializes RestoreProgressDto.CurrentStep as a string — a numeric default would 500 the
    // login page during any restore. Applies to all endpoints that return enum-typed properties.
    options.SerializerOptions.Converters.Add(new System.Text.Json.Serialization.JsonStringEnumConverter());
});

    }

    private static void AddMcp(IServiceCollection services)
    {
services.AddMcpServer()
    .WithHttpTransport()
    .WithRequestFilters(filters => filters.AddCallToolFilter(McpErrorFilter.Mark))
    .WithTools<BeeSearchTools>()
    .WithTools<BeeReadTools>()
    .WithTools<BeeWriteTools>()
    .WithTools<BeeSessionTools>()
    .WithTools<BeeUploadTools>()
    .WithTools<BeeAuditTools>()
    .WithTools<BeeConceptTools>();

services.AddSingleton(new BeeMemoryBank.Api.Helpers.McpToolRegistry(new[]
{
    typeof(BeeSearchTools),
    typeof(BeeReadTools),
    typeof(BeeWriteTools),
    typeof(BeeSessionTools),
    typeof(BeeUploadTools),
    typeof(BeeAuditTools),
    typeof(BeeConceptTools)
}));
    }

    /// <summary>Hook H3 (spec 15.2), track 2: <c>Startup/ApiServices.Format2.cs</c>.</summary>
    static partial void AddFormat2ApiServices(IServiceCollection services, INodeRole role, string dataPath);

    /// <summary>Hook H4 (spec 15.2), track 3: <c>Startup/ApiServices.Baselines.cs</c>.</summary>
    static partial void AddBaselineServices(IServiceCollection services, INodeRole role, string dataPath);
}
