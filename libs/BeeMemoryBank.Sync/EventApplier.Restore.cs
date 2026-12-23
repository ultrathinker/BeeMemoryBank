using System.Text.Json;
using BeeMemoryBank.Core.Exceptions;
using BeeMemoryBank.Core.Interfaces;
using BeeMemoryBank.Core.Models;
using BeeMemoryBank.Core.Services;
using BeeMemoryBank.Crypto;
using Microsoft.Extensions.Logging;

namespace BeeMemoryBank.Sync;

public partial class EventApplier
{
    private async Task ApplyRestoreNetworkAsync(SyncEvent evt)
    {
        var payload = Deserialize<RestoreNetworkEventPayload>(evt.Payload);
        if (payload == null)
        {
            logger.LogWarning("RESTORE_NETWORK event {EventId} has invalid payload, skipping", evt.EventId);
            return;
        }

        var existing = await restoreEventStateRepo.GetAsync(evt.EventId.ToString());
        if (existing != null && existing.State != RestoreEventState.Pending)
        {
            return;
        }

        var nowIso = DateTime.UtcNow.ToString("O");
        await restoreEventStateRepo.UpsertAsync(new RestoreEventStateRow(
            evt.EventId.ToString(),
            RestoreEventState.Pending,
            null, false, null, null,
            nowIso, nowIso));

        // An initiator that needs no approval (a blind node's, which only flags itself for a
        // reseed) runs inline: before this event is recorded, so a failure redelivers the event
        // instead of leaving it applied and the flag unwritten.
        if (!restoreInitiator.RequiresApproval)
        {
            await restoreInitiator.AcceptRestoreAsync(evt.EventId.ToString(), payload, evt);
            return;
        }

        var autoAccept = await whitelistRepo.GetAutoAcceptRestoreAsync(evt.NodeId.ToString());

        if (autoAccept)
        {
            logger.LogInformation("Auto-accepting RESTORE_NETWORK event {EventId} from {NodeId}",
                evt.EventId, evt.NodeId);
            // Detached from this apply's flow on purpose (EventWriteGate): the accept outlives the
            // apply and must not inherit its owner mark, or the writes it makes would skip the gate
            // and could land in the database file a reseed is replacing. It waits at the gate like
            // any other write when one is being held.
            using (ExecutionContext.SuppressFlow())
            {
                _ = Task.Run(async () =>
                {
                    try
                    {
                        await restoreInitiator.AcceptRestoreAsync(evt.EventId.ToString(), payload, evt);
                    }
                    catch (Exception ex)
                    {
                        logger.LogError(ex, "Auto-accept restore failed for event {EventId}", evt.EventId);
                    }
                });
            }
        }
        else
        {
            logger.LogInformation("RESTORE_NETWORK event {EventId} from {NodeId} pending manual approval",
                evt.EventId, evt.NodeId);
        }
    }

    private async Task ApplyDekRotationProposedAsync(SyncEvent evt)
    {
        var payload = Deserialize<DekRotationProposedPayload>(evt.Payload);
        if (payload == null)
        {
            logger.LogWarning("DEK_ROTATION_PROPOSED event {EventId} has invalid payload, skipping", evt.EventId);
            return;
        }

        var existing = await dekRotationStateRepo.GetAsync(evt.EventId.ToString());
        if (existing != null) return;

        var nowIso = DateTime.UtcNow.ToString("O");
        await dekRotationStateRepo.UpsertAsync(new DekRotationStateRow(
            EventId: evt.EventId.ToString(),
            State: DekRotationState.Proposed,
            ProposedEventId: null,
            RotationTs: payload.RotationTs,
            AppliedAt: null,
            ErrorMessage: null,
            LastProcessedIdArticle: null,
            LastProcessedIdArticleVersion: null,
            LastProcessedIdMedia: null,
            LastProcessedIdConflictVersion: null,
            LastProcessedIdComment: null,
            CreatedAt: nowIso,
            UpdatedAt: nowIso));

        logger.LogInformation(
            "DEK_ROTATION_PROPOSED received from {NodeId} (event_id {EventId}); waiting for COMMIT",
            evt.NodeId, evt.EventId);
    }

    private async Task ApplyDekRotationCommitAsync(SyncEvent evt)
    {
        var payload = Deserialize<DekRotationCommitPayload>(evt.Payload);
        if (payload == null)
        {
            logger.LogWarning("DEK_ROTATION_COMMIT event {EventId} has invalid payload, skipping", evt.EventId);
            return;
        }

        var existing = await dekRotationStateRepo.GetAsync(evt.EventId.ToString());
        if (existing != null)
        {
            // A commit that needs no approval and is still open was cut off between recording its
            // state and closing it (the failure left the event unrecorded, so it came again): close
            // it now rather than leave it in Committing for good.
            if (existing.State == DekRotationState.Committing && !dekRotationApplier.RequiresApproval)
                await dekRotationApplier.AutoAcceptCommitAsync(evt);
            return;
        }

        // Validate that the matching PROPOSED event exists locally before accepting the COMMIT.
        // Without this, a malicious peer with a still-trusted Ed25519 key could craft a
        // dek_rotation_commit referencing an arbitrary ProposedEventId that was never proposed,
        // bypassing the propose-then-commit protocol.
        //
        // CRITICAL: throw (don't return) so ApplyAsync's outer pattern doesn't record the event
        // into tbl_event via AppendIfNotExistsAsync. If we returned, the COMMIT would be marked
        // processed and never retried even when PROPOSED later arrives — peer would be stuck
        // permanently out of sync. Throw → sync caller retries → eventually PROPOSED arrives
        // first and COMMIT gets accepted on the next delivery.
        var proposedRow = await dekRotationStateRepo.GetAsync(payload.ProposedEventId);
        if (proposedRow == null)
        {
            logger.LogWarning(
                "DEK_ROTATION_COMMIT {CommitId} from {NodeId} references unknown ProposedEventId {ProposedId}; deferring (will retry on next sync pull when PROPOSED arrives, or fail permanently if it never does).",
                evt.EventId, evt.NodeId, payload.ProposedEventId);
            throw new DekRotationPredecessorMissingException(payload.ProposedEventId);
        }

        var nowIso = DateTime.UtcNow.ToString("O");
        await dekRotationStateRepo.UpsertAsync(new DekRotationStateRow(
            EventId: evt.EventId.ToString(),
            State: DekRotationState.Committing,
            ProposedEventId: payload.ProposedEventId,
            RotationTs: payload.RotationTs,
            AppliedAt: null,
            ErrorMessage: null,
            LastProcessedIdArticle: null,
            LastProcessedIdArticleVersion: null,
            LastProcessedIdMedia: null,
            LastProcessedIdConflictVersion: null,
            LastProcessedIdComment: null,
            CreatedAt: nowIso,
            UpdatedAt: nowIso));

        // No approval to wait for (a blind node): close it inline. A failure then propagates, the
        // event is not recorded and is delivered again, instead of a background task that a crash
        // can lose after the event is already in the log.
        if (!dekRotationApplier.RequiresApproval)
        {
            await dekRotationApplier.AutoAcceptCommitAsync(evt);
            return;
        }

        // A removal rotation (reason offboarding:<id>) from a superadmin node is applied whatever auto_accept_dek_rotation says (2.12).
        var (autoAccept, removal) = await DekRotationReasons.DecideAutoApplyAsync(evt, whitelistRepo, connFactory);
        if (removal)
            logger.LogWarning(
                "DEK_ROTATION_COMMIT {EventId} from {NodeId} ends the removal of a person ({Reason}); it is applied here regardless of the auto-accept setting",
                evt.EventId, evt.NodeId, payload.Reason);

        if (autoAccept)
        {
            logger.LogInformation("Auto-accepting DEK_ROTATION_COMMIT event {EventId} from {NodeId}",
                evt.EventId, evt.NodeId);
            // Same detachment as the restore accept above, for the same reason: this task outlives
            // the apply and must wait at the gate rather than inherit the apply's owner mark.
            using (ExecutionContext.SuppressFlow())
            {
                _ = Task.Run(async () =>
                {
                    try
                    {
                        await dekRotationApplier.AutoAcceptCommitAsync(evt);
                    }
                    catch (SessionLockedException)
                    {
                        logger.LogInformation(
                            "DEK rotation auto-accept skipped for event {EventId}: session is locked, waiting for manual accept",
                            evt.EventId);
                    }
                    catch (Exception ex)
                    {
                        logger.LogError(ex, "Auto-accept DEK rotation failed for event {EventId}", evt.EventId);
                    }
                });
            }
        }
        else
        {
            logger.LogInformation(
                "DEK_ROTATION_COMMIT received from {NodeId} (event_id {EventId}, proposed_event_id {Proposed}); awaiting admin accept",
                evt.NodeId, evt.EventId, payload.ProposedEventId);
        }
    }
}
