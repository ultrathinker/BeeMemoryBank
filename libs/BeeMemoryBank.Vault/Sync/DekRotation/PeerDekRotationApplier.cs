using BeeMemoryBank.Core.Exceptions;
using BeeMemoryBank.Core.Interfaces;
using BeeMemoryBank.Core.Models;
using BeeMemoryBank.Core.Services;
using BeeMemoryBank.Crypto;
using BeeMemoryBank.Storage.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using System.Text.Json;

namespace BeeMemoryBank.Sync.DekRotation;

/// <summary>
/// Applies a DEK rotation committed by another node, for hosts that have no API layer of their own
/// — mobile and CLI.
///
/// <para>
/// Do not replace it with a no-op: a node that skips a rotation keeps its retired master DEK while
/// the rest of the cluster moves on. Every article arriving afterwards carries a DEK wrapped under
/// a key it does not have, and <c>EventApplier</c> stores those rows verbatim — so the content
/// syncs fine and is simply unreadable, with no error at the point of failure.
/// </para>
///
/// <para>
/// The server keeps its own <c>DekRotationService</c> because it also proposes and accepts
/// rotations, tracks progress for the admin UI and runs post-rotation compaction. Both paths run
/// the identical rewrap (<see cref="DekRewrapper"/>) — the difference here is only what surrounds
/// it.
/// </para>
/// </summary>
public sealed class PeerDekRotationApplier(
    IServiceScopeFactory scopeFactory,
    SessionService sessionService,
    DbConnectionFactory connFactory,
    MaintenanceModeService maintenance,
    ILogger<PeerDekRotationApplier> logger) : IDekRotationApplier
{
    private static readonly JsonSerializerOptions JsonOpts = new(JsonSerializerDefaults.Web);
    private readonly SemaphoreSlim _executeLock = new(1, 1);

    // Retries a deferred auto-accept while the node stays unlocked; see DeferredRotationRetry.
    private readonly DeferredRotationRetry _deferredRetry = new();

    public async Task AutoAcceptCommitAsync(SyncEvent commitEvent)
    {
        if (!await _executeLock.WaitAsync(TimeSpan.Zero))
            throw new InvalidOperationException("Another rotation is in progress.");

        var deferred = false;
        var settled = false;      // the row is no longer pending: applied, failed or dropped
        try
        {
            // A locked node cannot rewrap: it has no master DEK to unwrap the new one with. This
            // is the ordinary case for a phone syncing in the background, not an error — the row
            // stays Committing and SessionService replays it through RetryPendingAutoAcceptsAsync
            // on the next unlock.
            if (!sessionService.IsUnlocked)
                throw new SessionLockedException("Session is locked; auto-accept requires unlocked session.");

            var payload = JsonSerializer.Deserialize<DekRotationCommitPayload>(commitEvent.Payload, JsonOpts)
                ?? throw new InvalidOperationException("Failed to deserialize commit payload.");

            using var verifyScope = scopeFactory.CreateScope();
            var whitelistRepo = verifyScope.ServiceProvider.GetRequiredService<IWhitelistRepository>();
            var originator = await whitelistRepo.GetByNodeIdAsync(commitEvent.NodeId)
                ?? throw new InvalidOperationException($"Originator node {commitEvent.NodeId} not in whitelist.");

            // Signature check before anything destructive: this event destroys every wrapped key in
            // the vault, so it must provably come from the pinned key of a whitelisted peer.
            // The initiator's current key, or the key it retired for a commit it signed before its re-key (plan WS-D D3): the live rule at first
            // delivery, the package rule for the commit this node already holds (it passed the receipt check).
            var mode = await NodeEventVerifier.ReceiptModeAsync(verifyScope.ServiceProvider.GetRequiredService<IEventLogRepository>(), commitEvent);
            if (!await NodeEventVerifier.VerifyAsync(connFactory, commitEvent, originator.Ed25519PublicKey, mode))
                throw new InvalidOperationException("Commit event signature verification failed (originator key).");

            // The node-local key-operation lock (2.12): while another key operation runs, the commit stays pending and is retried.
            using (var keyOperation = KeyOperationLock.TryEnter(connFactory.DatabaseId, "a key rotation"))
            {
                if (keyOperation is null)
                    throw new DekRotationPreconditionException(KeyOperationLock.Busy(connFactory.DatabaseId, "A key rotation"));
                maintenance.Enter("DEK rotation auto-accept in progress…");
                try
                {
                    if (await ApplyCoreAsync(commitEvent, payload))
                        _deferredRetry.Reset();
                    settled = true;
                }
                catch (Exception ex) when (ex is not DekRotationPreconditionException && !RotationFailures.IsTemporary(ex))
                {
                    settled = true;   // recorded as failed
                    throw;
                }
                finally
                {
                    maintenance.Exit();
                }
            }

            if (sessionService.IsUnlocked)
            {
                _ = Task.Run(async () =>
                {
                    try
                    {
                        using var scope = scopeFactory.CreateScope();
                        if (scope.ServiceProvider.GetService<ISharedDoorsApplier>() is { } doorsApplier)
                            await doorsApplier.ApplyPendingAsync();
                    }
                    catch (Exception ex) { logger.LogWarning(ex, "Post-rotation shared-doors apply failed"); }
                });
            }
        }
        catch (Exception ex) when (ex is DekRotationPreconditionException
                                   || (sessionService.IsUnlocked && RotationFailures.IsTemporary(ex)))
        {
            deferred = true;
            throw;
        }
        finally
        {
            _executeLock.Release();

            // Two COMMITs delivered in one sync batch: the second would hit "another rotation in
            // progress" and never retry, because its event is already in tbl_event and sync will
            // not redeliver it. Sweep once the lock is free. Bounded by the lock plus the number
            // of Committing rows. Only after a row was settled: one that is still pending would be
            // picked straight back up, fail the same way and sweep again, forever.
            // A deferral schedules one bounded, backed-off retry instead; the next unlock retries too.
            if (deferred)
            {
                _deferredRetry.Schedule(RetryPendingAutoAcceptsAsync, logger);
            }
            else if (settled)
            {
                _ = Task.Run(async () =>
                {
                    try { await RetryPendingAutoAcceptsAsync(); }
                    catch (Exception ex) { logger.LogWarning(ex, "Post-auto-accept retry sweep failed"); }
                });
            }
        }
    }

    /// <summary>Once at each unlock: the rotations recorded as failed are tried again (see <see cref="FailedRotationRetry"/>).</summary>
    public async Task RetryFailedAutoAcceptsAsync()
    {
        if (!sessionService.IsUnlocked) return;
        using var scope = scopeFactory.CreateScope();
        await FailedRotationRetry.RunAsync(scope.ServiceProvider, connFactory, AutoAcceptCommitAsync, logger);
    }

    /// <returns>True when the rotation was applied; false when it was skipped as already settled.</returns>
    private async Task<bool> ApplyCoreAsync(SyncEvent commitEvent, DekRotationCommitPayload payload)
    {
        using var heavy = await HoldHeavyAsync();
        using var scope = scopeFactory.CreateScope();
        var stateRepo = scope.ServiceProvider.GetRequiredService<IDekRotationStateRepository>();

        // A commit this node has already applied (or cancelled, or rejected) is a no-op. Sync
        // re-delivers events, and re-running an applied rotation would treat the CURRENT DEK as the
        // old one. Checked here — under _executeLock and the heavy-operation lock, which the rewrap
        // also runs under — so the check and the rewrap cannot interleave with another apply.
        var existing = await stateRepo.GetAsync(commitEvent.EventId.ToString());
        if (existing?.State is DekRotationState.Applied or DekRotationState.Cancelled or DekRotationState.Rejected)
        {
            logger.LogInformation(
                "DEK rotation commit {CommitEventId} is already {State}; auto-accept skipped (no-op)",
                commitEvent.EventId, existing.State);
            return false;
        }

        var nodeRepo = scope.ServiceProvider.GetRequiredService<INodeIdentityRepository>();
        var identity = await nodeRepo.GetAsync()
            ?? throw new InvalidOperationException("Node is not initialized.");

        // A commit left behind by a later rotation: opening its envelope would move the vault back to a key it has left.
        if (payload.NewDekEpoch < identity.DekEpoch)
        {
            logger.LogWarning("DEK rotation commit {CommitEventId} was overtaken by a later key change; it is dropped", commitEvent.EventId);
            await stateRepo.UpdateStateAsync(commitEvent.EventId.ToString(), DekRotationState.Cancelled, "Overtaken by a later key change.");
            return false;
        }

        byte[]? oldDek = null;
        byte[]? newDek = null;
        bool completed = false;

        try
        {
            // The sync loop and sessions, local writes and event writes held off for the rewrap, in the one order (ExclusiveVault); the
            // heavy-operation lock is held already.
            using var exclusive = await HoldVaultAsync(scope.ServiceProvider);

            // Host-side data still sealed under the outgoing DEK is moved first, while that DEK is
            // still the session's current one; a failure aborts before anything is changed. None
            // registered on mobile/CLI today; see IDekRotationHook.
            await DekRewrapper.RunPreRewrapHooksAsync(scope.ServiceProvider, logger);

            oldDek = sessionService.GetMasterDek();
            // Confidential rotation: open this node's own envelope; legacy events fall back to
            // unwrap-under-old-DEK. (ADR 0006.)
            newDek = DekRotationMaterial.ResolveNewDek(
                payload, commitEvent.EventId, identity, oldDek, out var chainEncB64, out var chainIvB64,
                await DekEnvelopeRefresh.FetchedAsync(connFactory, commitEvent.EventId));

            // chainEncB64/chainIvB64 are what LazySlotRewrapService needs to walk this rotation later.
            // Stored locally (never synced), they keep a user's key slot re-wrappable after compaction
            // removes the event they came from — for a confidential rotation they are computed from the
            // opened DEK rather than taken off the wire.
            var (agentsDeleted, recoveryDeleted, _) = await DekRewrapper.RewrapAllAsync(
                connFactory, sessionService,
                oldDek, newDek, payload.NewDekEpoch, commitEvent.EventId.ToString(),
                isInitiator: false,
                chainEncryptedNewDekB64: chainEncB64,
                chainIvB64: chainIvB64);

            completed = true;
            exclusive.Dispose();
            logger.LogInformation(
                "DEK rotation auto-accept completed. Epoch {OldEpoch}→{NewEpoch}. AutoUnlockAgentsRemoved={Agents}. OldFormatAutoUnlockDoorsRemoved={Doors}.",
                payload.NewDekEpoch - 1, payload.NewDekEpoch, agentsDeleted, recoveryDeleted);

            // The rotation is committed from here on: nothing below may record it as failed.
            try
            {
                await DekEnvelopeRefresh.ForgetAsync(connFactory, commitEvent.EventId);
                if (DekRotationReasons.IsRemoval(payload.Reason))
                    await RemovalRotationRecord.WriteAsync(scope.ServiceProvider, commitEvent, payload, logger);

                // The rotation wrote its retired link in its transaction (RotationLinks): publish it now, and the device box of the doors.
                PostRotationRecovery.Start(scopeFactory, sessionService, logger);
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "DEK rotation auto-accept: a step after the commit {CommitEventId} failed", commitEvent.EventId);
            }
            return true;
        }
        catch (Exception ex) when (ex is DekRotationPreconditionException || RotationFailures.IsTemporary(ex))
        {
            // The envelope was made for this node's previous identity key: ask the node that rotated for a fresh one (plan WS-D D4).
            if (ex is DekEnvelopeStaleException)
                await DekEnvelopeRefresh.RequestAsync(connFactory, commitEvent.EventId, commitEvent.NodeId);
            // Nothing was changed (the rewrap never started, or its transaction rolled back), so this is "not yet", not "failed":
            // the row stays Committing and is retried (bounded automatic retry, next unlock).
            // Failed is terminal — nothing retries it — which would strand this node on the
            // retired DEK for good.
            logger.LogError(ex, "DEK rotation auto-accept deferred for commit event {CommitEventId}; it stays pending and is retried automatically and on the next unlock", commitEvent.EventId);
            throw;
        }
        catch (Exception ex)
        {
            // A failure after the transaction committed (the row says so) is not a failed rotation.
            if ((await stateRepo.GetAsync(commitEvent.EventId.ToString()))?.State != DekRotationState.Applied)
                await stateRepo.UpdateStateAsync(commitEvent.EventId.ToString(), DekRotationState.Failed, ex.Message);
            logger.LogError(ex, "DEK rotation auto-accept failed for commit event {CommitEventId}", commitEvent.EventId);
            throw;
        }
        finally
        {
            // On success RewrapAllAsync already cleared oldDek and handed newDek to SessionService;
            // clearing them again here would zero the live master DEK.
            if (!completed)
            {
                if (oldDek != null) Array.Clear(oldDek);
                if (newDek != null) Array.Clear(newDek);
            }
        }
    }

    /// <summary>The heavy-operation lock, held from before the first check to the end of the rewrap.</summary>
    private static async Task<IDisposable> HoldHeavyAsync()
    {
        try
        {
            return await ExclusiveVault.HoldHeavyAsync();
        }
        catch (ExclusiveVaultBusyException ex)
        {
            throw new DekRotationPreconditionException(
                "DEK rotation was not started: another long operation of this node did not finish in time. Nothing was changed.", ex);
        }
    }

    private static async Task<ExclusiveVaultHold> HoldVaultAsync(IServiceProvider services)
    {
        try
        {
            return await ExclusiveVault.EnterAsync(
                BeeMemoryBank.Vault.Metadata.VaultExclusion.Options(services) with { HeavyOperationHeld = true });
        }
        catch (ExclusiveVaultBusyException ex)
        {
            throw new DekRotationPreconditionException(
                "DEK rotation was not started: writes that were in progress did not finish in time. Nothing was changed.", ex);
        }
    }

    /// <summary>
    /// Re-dispatches any rotation left in Committing — the state a COMMIT reaches when it arrives
    /// while the node is locked, which on a phone is most of the time. Called by
    /// <c>SessionService</c> after every successful unlock.
    /// </summary>
    public async Task RetryPendingAutoAcceptsAsync()
    {
        if (!sessionService.IsUnlocked) return;

        using var scope = scopeFactory.CreateScope();
        var stateRepo = scope.ServiceProvider.GetRequiredService<IDekRotationStateRepository>();
        var eventRepo = scope.ServiceProvider.GetRequiredService<IEventLogRepository>();
        var whitelistRepo = scope.ServiceProvider.GetRequiredService<IWhitelistRepository>();
        var nodeRepo = scope.ServiceProvider.GetRequiredService<INodeIdentityRepository>();

        var pending = await stateRepo.GetByStateAsync(DekRotationState.Committing);
        if (pending.Count == 0) return;

        var localNodeId = (await nodeRepo.GetAsync())?.NodeId.ToString();

        foreach (var row in pending)
        {
            try
            {
                var commit = Guid.TryParse(row.EventId, out var commitId) ? await eventRepo.GetByIdAsync(commitId) : null;
                if (commit == null) continue;

                // Never auto-accept our own commit — the initiating path owns that.
                if (commit.NodeId.ToString().Equals(localNodeId, StringComparison.OrdinalIgnoreCase))
                    continue;

                // Auto-accept is opt-in per peer. Without this check a node would silently apply a
                // vault-wide key rotation from any whitelisted peer the operator had not agreed to
                // follow. A removal rotation of a superadmin node is the exception (2.12, DekRotationReasons).
                if (!(await DekRotationReasons.DecideAutoApplyAsync(commit, whitelistRepo, connFactory)).Apply)
                    continue;

                logger.LogInformation(
                    "Retrying auto-accept for previously-deferred DEK rotation commit {EventId} from {NodeId}",
                    row.EventId, commit.NodeId);
                await AutoAcceptCommitAsync(commit);
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "RetryPendingAutoAcceptsAsync failed for event {EventId}", row.EventId);
            }
        }
    }
}
