using BeeMemoryBank.Core.Interfaces;
using BeeMemoryBank.Core.Models;
using BeeMemoryBank.Sync.Recovery;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;

namespace BeeMemoryBank.Sync;

/// <summary>
/// The full node's sync registrations: everything every node needs (<see cref="NodeDependencyInjection.AddNodeSync"/>, in the shared
/// Sync) plus the event logger that signs with the master key, the session-backed node-auth signer, the search-index lifecycle, the
/// master-DEK sentinel check, lazy slot re-wrap, the DEK rotation applier and the recovery services that create and open boxes.
/// </summary>
public static class DependencyInjection
{
    public static IServiceCollection AddSync(this IServiceCollection services)
    {
        services.AddNodeSync();

        services.AddScoped<IEventLogger, EventLogger>();
        services.AddScoped<INodeStateContributor, DekFingerprintNodeStateContributor>();
        // The bridge from an old master key (v1 door count, chain material) in node_state: a removal reads it from every full node (2.12, plan E6).
        services.AddScoped<INodeStateContributor, DekBridgeNodeStateContributor>();
        // Why this node cannot give itself a new identity key when a removal asks (2.12, step S1): an external key store, or the last refusal.
        services.AddScoped<INodeStateContributor, IdentityRekeyNodeStateContributor>();
        services.AddScoped<INodeStateContributor, BeeMemoryBank.Vault.SharedDoors.SharedDoorsNodeStateContributor>();
        services.TryAddSingleton<BeeMemoryBank.Vault.SharedDoors.SuperadminDoorsPublisher>();
        services.TryAddSingleton<ISuperadminDoorsNotifier>(
            sp => sp.GetRequiredService<BeeMemoryBank.Vault.SharedDoors.SuperadminDoorsPublisher>());
        services.AddScoped<BeeMemoryBank.Vault.SharedDoors.AccountsHomeService>();
        services.AddScoped<ISharedDoorsApplier, BeeMemoryBank.Vault.SharedDoors.SharedDoorsApplier>();
        // The one writer of a peer's address: the node's "Change node address" and the phone's "Edit URL" both call it (BMB-307).
        services.AddScoped<PeerAddressService>();
        // The master-DEK sentinel check of SyncClient (a blind node registers none and skips the check).
        services.TryAddScoped<IRemoteSentinelVerifier, RemoteSentinelVerifier>();

        // The search index lifecycle. IndexBuilder and SearchIndexRuntimeState are process-
        // lifetime singletons (the in-memory index itself, and the internal-segment-id -> persisted
        // Guid map / rebuild coordination lock must survive across PendingIndexProcessor's per-cycle
        // scopes); SearchIndexLifecycleService is scoped like its repository/store dependencies.
        services.AddSingleton<BeeMemoryBank.Search.Indexing.IndexBuilder>();
        services.AddSingleton<Search.SearchIndexRuntimeState>();
        services.AddScoped<Search.SearchIndexLifecycleService>();
        // A host that has a search index says what a replaced database means for it.
        services.AddScoped<IDatabaseReplacedHook, Search.SearchDatabaseReplacedHook>();

        // Default sync-auth signer derives the node key via the master DEK. Mobile overrides
        // this with a Keystore-backed signer so background backup-sync works while locked.
        services.TryAddScoped<INodeAuthSigner, SessionNodeAuthSigner>();

        // ILazySlotRewrapService is needed by SessionService.UnlockAsync to handle
        // post-DEK-rotation slot rewrap (when a node didn't auto-accept eagerly).
        // Registering here means CLI/mobile/server all share the same impl — without
        // this, CLI's bmb commands fail with "invalid password" after a network DEK
        // rotation since slot can't be rewrapped against the new DEK.
        services.AddSingleton<ILazySlotRewrapService, LazySlotRewrapService>();

        // Restore stays a no-op off-server: initiating a network restore is a server-side flow.
        // EventApplier takes it as a constructor dependency, so something must be registered.
        services.TryAddSingleton<IRestoreInitiator, NoOpRestoreInitiator>();
        // The REAL peer applier, not a no-op. A mobile or CLI node must rewrap its own vault when
        // a peer rotates the master DEK; with a no-op it would stay on the retired key forever and
        // everything synced afterwards would be silently unreadable. The server registers its own
        // DekRotationService over this (AddSingleton beats TryAddSingleton) because it also
        // proposes, accepts and reports progress — but both run the identical rewrap.
        services.TryAddSingleton<IDekRotationApplier, DekRotation.PeerDekRotationApplier>();
        // The bridge from an old master DEK (2.12): its report, its removal, and the small status a node's state report reads.
        services.TryAddScoped<DekRotation.DekBridgeService>();
        // The node identity re-key (release 2.12, plan WS-D): the page, the API, the CLI and the removal process call the same service.
        services.TryAddScoped<NodeIdentityRekeyService>();
        services.TryAddScoped<IDekBridgeStatus>(sp => sp.GetRequiredService<DekRotation.DekBridgeService>());

        services.AddRecovery();

        // Step A (docs/design/step-a-spec.md 4.5): the open metadata keys of this unlocked node, in memory only.
        services.TryAddSingleton<BeeMemoryBank.Vault.Metadata.IMetadataKeyRing, BeeMemoryBank.Vault.Metadata.MetadataKeyRing>();
        // The next key of a DEK rotation is logged by this service (retried every minute and at every unlock); until it is, nothing
        // is sealed (spec 4.4). The gate is the same singleton, so its timer runs as soon as anything writes.
        services.TryAddSingleton<BeeMemoryBank.Vault.Metadata.MetadataKeyPublishService>();
        services.TryAddSingleton<BeeMemoryBank.Vault.Metadata.IMetadataKeyPublishGate>(
            sp => sp.GetRequiredService<BeeMemoryBank.Vault.Metadata.MetadataKeyPublishService>());
        // One barrier per process between the operations that author sealed content and the DEK commit of a rotation (spec 4.4).
        services.TryAddSingleton<BeeMemoryBank.Vault.Metadata.AuthoringBarrier>();
        // A full node opens sealed events (spec 3.8). TryAdd: the Api started as a blind node calls AddSync too and
        // replaces it with the relay opener (BlindRoleServices).
        services.TryAddSingleton<Metadata.IEnvelopeOpener, BeeMemoryBank.Vault.Metadata.VaultEnvelopeOpener>();
        // The owner's switch and what it checks first (spec 5.3, 5.4), and the author of this node's own key records.
        services.AddScoped<BeeMemoryBank.Vault.Metadata.MetadataEventPublisher>();
        services.AddScoped<BeeMemoryBank.Vault.Metadata.MetadataReadinessService>();
        services.AddScoped<BeeMemoryBank.Vault.Metadata.MetadataActivationService>();
        // A full node applies what it holds once it can (spec 6.7). Replace: AddNodeSync registered the no-op every host
        // starts from; a blind composition puts the no-op back (AddBlindMetadataHost).
        services.TryAddSingleton<BeeMemoryBank.Vault.Metadata.HeldEventDrainService>();
        services.Replace(ServiceDescriptor.Singleton<Metadata.IHeldEventDrain>(
            sp => sp.GetRequiredService<BeeMemoryBank.Vault.Metadata.HeldEventDrainService>()));

        return services;
    }

    // The NoOp logs a loud warning when invoked. EventApplier requires the handler to be
    // activate-able; on the server the real implementation is registered in Program.cs via
    // AddSingleton (which wins over TryAddSingleton). If a future refactor accidentally drops
    // that override, restore events would be silently swallowed without this warning — a
    // security-relevant regression
    // (peers think DEK rotated; this node still uses old DEK). The warning forces
    // the misconfiguration into operator logs immediately.
    private sealed class NoOpRestoreInitiator(ILogger<NoOpRestoreInitiator> logger) : IRestoreInitiator
    {
        public Task AcceptRestoreAsync(string eventId, RestoreNetworkEventPayload payload, SyncEvent restoreEvent, CancellationToken ct = default)
        {
            logger.LogWarning(
                "NoOpRestoreInitiator invoked for event {EventId} — server's real IRestoreInitiator is NOT registered. " +
                "RESTORE_NETWORK event will be persisted in event log but NOT applied. This is a server config bug.",
                eventId);
            return Task.CompletedTask;
        }
        public Task RetryPendingRestoresAsync() => Task.CompletedTask;
    }

    /// <summary>
    /// Adds the background sync scheduler.
    /// Called from API/CLI where IHostedService is available.
    /// </summary>
    public static IServiceCollection AddSyncScheduler(this IServiceCollection services, TimeSpan? interval = null, Func<IServiceProvider, Action?>? periodicCleanupFactory = null)
        => services.AddNodeSyncScheduler(interval, periodicCleanupFactory);

    /// <summary>
    /// Adds the background periodic cleanup service.
    /// </summary>
    public static IServiceCollection AddCleanupService(this IServiceCollection services, TimeSpan? interval = null)
        => services.AddNodeCleanupService(interval);

    /// <summary>
    /// Adds the background pending search-index processor. Requires AddStorage() (for
    /// EncryptedSegmentStore/SegmentManifestRepository/SegmentTombstoneRepository) and AddSync()
    /// (for the IndexBuilder/SearchIndexLifecycleService registrations above) to have already run.
    /// </summary>
    public static IServiceCollection AddIndexProcessor(this IServiceCollection services, TimeSpan? interval = null, int? batchSize = null)
    {
        services.AddSingleton(sp =>
            new PendingIndexProcessor(
                sp.GetRequiredService<IServiceScopeFactory>(),
                sp.GetRequiredService<ILogger<PendingIndexProcessor>>(),
                interval,
                batchSize));
        services.AddHostedService(sp => sp.GetRequiredService<PendingIndexProcessor>());
        return services;
    }
}
