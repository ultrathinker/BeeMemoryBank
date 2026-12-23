using BeeMemoryBank.Core.Exceptions;
using BeeMemoryBank.Core.Models;
using BeeMemoryBank.Core.Services;
using BeeMemoryBank.Storage.Sqlite;
using BeeMemoryBank.Sync;
using BeeMemoryBank.Sync.DekRotation;

namespace BeeMemoryBank.Api.Services;

public partial class DekRotationService
{
    /// <summary>
    /// Shared destructive core for both initiator Accept and peer AutoAccept paths.
    ///
    /// <para>
    /// The rewrap itself lives in <see cref="DekRewrapper"/> under BeeMemoryBank.Sync. Every host
    /// must run exactly this code: a host that skips the rewrap stays on the retired DEK forever
    /// and cannot read anything that arrives after a peer rotates. Keeping a second copy of a
    /// routine that re-wraps every key in the vault was not an acceptable alternative, so the
    /// server delegates to exactly the same code every other host runs.
    /// </para>
    /// </summary>
    private async Task<(int agentsDeleted, int slotsDeleted, RewrapTally tally)> RewrapDestructiveCoreAsync(
        byte[] oldDek, byte[] newDek, int newEpoch, string commitEventId,
        bool isInitiator,
        int? initiatorSlotId = null,
        byte[]? newWrappedSlotDek = null,
        byte[]? newWrappedSlotIv = null,
        string? chainEncryptedNewDekB64 = null,
        string? chainIvB64 = null,
        bool createNextMetadataKey = false,
        DekRotationCompletionRecord? completionRecord = null,
        byte[]? newSlotDoorPublicKey = null)
    {
        // Whatever could write while the key changes is held off, in the one order of ExclusiveVault: heavy operations, sync, then local
        // writes (so that none reads the old key and lands after the rewrap, nor is sealed under a metadata key generation this rotation
        // replaces, docs/design/step-a-spec.md 4.4) and event writes. What is in flight finishes first. Nothing has been changed while
        // this waits.
        using var exclusive = await HoldVaultAsync();

        // chat.db lives outside the rewrap transaction. Its remaining legacy rows (sealed directly
        // under the master DEK) are moved onto the node chat key now, while the session still holds
        // the outgoing DEK; the chat key itself is then carried forward inside the transaction.
        // Mandatory: if anything is left unmoved this throws DekRotationPreconditionException and
        // the rotation stops here, before the transaction, with nothing changed.
        _progress.Update(DekRotationFlowStep.ReWrappingPerItem, 18,
            isInitiator ? "Moving chat history onto the node chat key..." : "Auto-accept: moving chat history onto the node chat key...");
        using (var hookScope = _scopeFactory.CreateScope())
            await DekRewrapper.RunPreRewrapHooksAsync(hookScope.ServiceProvider, _logger);

        return await DekRewrapper.RewrapAllAsync(
            _connFactory, _sessionService,
            oldDek, newDek, newEpoch, commitEventId,
            isInitiator, initiatorSlotId, newWrappedSlotDek, newWrappedSlotIv,
            chainEncryptedNewDekB64, chainIvB64,
            createNextMetadataKey: createNextMetadataKey,
            completionRecord: completionRecord,
            newSlotDoorPublicKey: newSlotDoorPublicKey,
            progress: (step, pct, msg) =>
            {
                if (step == DekRotationFlowStep.Completed)
                {
                    // Not yet: the node is still in maintenance mode here and answers 503 to every
                    // request. A caller that acts on "Completed" must be able to use the node, so
                    // the terminal step is published by PublishCompleted once the outer accept path
                    // has left maintenance mode, cleaned up and released its locks.
                    _pendingCompletedMessage = msg;
                    _progress.Update(DekRotationFlowStep.Finalizing, 95, "Rotation committed; leaving maintenance mode...");
                    return;
                }
                _progress.Update(step, pct, msg);
            });
    }

    /// <summary>
    /// The heavy-operation lock, taken before the rotation reads or checks anything and held until its rewrap is done: a restore or a
    /// compaction does not run between the two. A wait that runs out leaves the commit pending.
    /// </summary>
    private async Task<IDisposable> HoldHeavyAsync()
    {
        try
        {
            return await ExclusiveVault.HoldHeavyAsync();
        }
        catch (ExclusiveVaultBusyException ex)
        {
            const string busy = "DEK rotation was not started: another long operation of this node did not finish in time. Nothing was changed; accept the rotation again in a moment.";
            _progress.Update(DekRotationFlowStep.Failed, err: busy, msg: busy);
            throw new DekRotationPreconditionException(busy, ex);
        }
    }

    /// <summary>
    /// The vault for the rewrap alone. A wait that runs out is a precondition failure, which leaves the commit pending for a retried
    /// accept.
    /// </summary>
    private async Task<ExclusiveVaultHold> HoldVaultAsync()
    {
        using var scope = _scopeFactory.CreateScope();
        _progress.Update(DekRotationFlowStep.ReWrappingPerItem, 18, "Waiting for the writes in flight to finish...");
        try
        {
            return await ExclusiveVault.EnterAsync(
                BeeMemoryBank.Vault.Metadata.VaultExclusion.Options(scope.ServiceProvider, _authoringDrainTimeout)
                    with { HeavyOperationHeld = true });
        }
        catch (ExclusiveVaultBusyException ex)
        {
            throw new DekRotationPreconditionException(
                "DEK rotation was not started: writes that were in progress did not finish in time. Nothing was changed; accept the rotation again in a moment.", ex);
        }
    }

    // Completion message held back by RewrapDestructiveCoreAsync until maintenance mode is off.
    private volatile string? _pendingCompletedMessage;

    // Guards the step Completed against a rotation that started after the one publishing it.
    private readonly object _publishLock = new();
    private long _rotation;

    /// <summary>Numbers the rotation flow that now holds <c>_executeLock</c>.</summary>
    private long NextRotation()
    {
        lock (_publishLock) return ++_rotation;
    }

    /// <summary>
    /// Publishes the terminal Completed step of flow <paramref name="rotation"/>. Called by the accept paths only once the node is
    /// usable again: maintenance mode is off, the clean-up after the rotation has run and its locks are free, so that whoever acts on
    /// "Completed" is not refused. Nothing when another rotation has started meanwhile.
    /// </summary>
    private void PublishCompleted(long rotation)
    {
        lock (_publishLock)
        {
            if (rotation != _rotation) return;
            Publish();
        }
    }

    private void Publish()
    {
        var msg = _pendingCompletedMessage ?? "DEK rotation completed.";
        _pendingCompletedMessage = null;
        _progress.Update(DekRotationFlowStep.Completed, 100, msg);
        _progress.ClearError();
    }
}
