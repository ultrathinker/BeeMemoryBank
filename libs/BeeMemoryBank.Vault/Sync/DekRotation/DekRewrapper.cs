using System;
using System.Linq;
using BeeMemoryBank.Core.Interfaces;
using BeeMemoryBank.Core.Models;
using BeeMemoryBank.Core.Services;
using BeeMemoryBank.Crypto;
using BeeMemoryBank.Storage.Boot;
using BeeMemoryBank.Storage.Sqlite;
using BeeMemoryBank.Vault.Sealed;
using Dapper;
using Microsoft.Extensions.Logging;

namespace BeeMemoryBank.Sync.DekRotation;

/// <summary>
/// The destructive half of a DEK rotation: re-wrap every key-bearing row under the new master DEK,
/// remove agent keys that carry the old master DEK and stale key slots, bump the sentinel and epoch,
/// commit, then swap the in-memory DEK.
///
/// <para>
/// Lives in Sync, not the API project, because it is not server-only work. Every node in a cluster
/// has to perform this same rewrap when a peer rotates — including mobile and CLI nodes, which have
/// no API layer; a node that skips it stays on the retired DEK and cannot open anything wrapped
/// afterwards. Keep one copy of a routine this dangerous: the server calls exactly this one.
/// </para>
/// </summary>
public static class DekRewrapper
{
    private static void Report(Action<DekRotationFlowStep, int, string>? progress,
        DekRotationFlowStep step, int pct, string message) => progress?.Invoke(step, pct, message);

    /// <summary>
    /// Runs every registered <see cref="IDekRotationHook"/> while the session still holds the
    /// outgoing DEK. Call before <see cref="RewrapAllAsync"/> on every apply path (and before a
    /// proposal is published). Mandatory per the hook contract: the first failure is logged and
    /// rethrown as <see cref="Core.Exceptions.DekRotationPreconditionException"/>, so the rotation
    /// stops before its transaction opens and can be retried — committing with a hook's data still
    /// under the retiring DEK would make that data unreadable after the next restart.
    /// </summary>
    public static Task RunPreRewrapHooksAsync(
        IServiceProvider services, Microsoft.Extensions.Logging.ILogger? logger, CancellationToken ct = default)
    {
        // Step B (docs/design/step-b-spec.md 3.5): the rewrap below keeps the boot store of a sealed node in step. Its callers have only
        // this call and RewrapAllAsync in common, in the same logical flow, so the mirror is picked out of the services here - synchronously,
        // so that it reaches the caller's flow - and used by RewrapAllAsync. Nothing is registered on a plain node: both are null.
        SealedRotationHooks.Capture(services);
        return RunPreRewrapHooksCoreAsync(services, logger, ct);
    }

    private static async Task RunPreRewrapHooksCoreAsync(
        IServiceProvider services, Microsoft.Extensions.Logging.ILogger? logger, CancellationToken ct)
    {
        // 2.12: a v1 door whose secret this node can read (the OS and the server auto-unlock) is sealed as a v2 door first, while the session
        // still holds the outgoing DEK, so that the rotation re-seals it instead of deleting it. Best effort, like every door upgrade.
        foreach (var upgrade in (IEnumerable<IUnlockedDoorUpgrade>?)services.GetService(typeof(IEnumerable<IUnlockedDoorUpgrade>)) ?? [])
        {
            try { await upgrade.UpgradeAsync(ct); }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger?.LogWarning("A door upgrade before the rotation failed ({Type}); a v1 door it could not seal is handled by the rotation.",
                    ex.GetType().Name);
            }
        }

        var hooks = (IEnumerable<IDekRotationHook>?)services.GetService(typeof(IEnumerable<IDekRotationHook>)) ?? [];
        foreach (var hook in hooks)
        {
            try
            {
                await hook.BeforeRewrapAsync(ct);
            }
            catch (Exception ex)
            {
                logger?.LogError(ex,
                    "DEK rotation pre-rewrap hook {Hook} failed; the rotation is not applied and can be retried",
                    hook.GetType().Name);
                if (ex is Core.Exceptions.DekRotationPreconditionException) throw;
                throw new Core.Exceptions.DekRotationPreconditionException(
                    $"DEK rotation was not started: preparing host data outside the vault database failed ({ex.Message}). "
                    + "Nothing was changed; retry once the cause is fixed.", ex);
            }
        }
    }

    /// <param name="createNextMetadataKey">
    /// Step A (docs/design/step-a-spec.md 4.4, owner decision 5): on the initiator of an activated network, the next metadata key
    /// generation is created INSIDE this transaction, wrapped under the new DEK, together with the durable marker
    /// (<see cref="BeeMemoryBank.Vault.Metadata.MetadataKeyPublishMarker"/>). There is then no committed state with a new DEK and no new key row, and a
    /// failure to create it rolls the rotation back. Logging its <c>metadata_key_set</c> event is the next step
    /// (<see cref="BeeMemoryBank.Vault.Metadata.MetadataKeyPublishService"/>). Honoured on the initiator only: a peer creates nothing, whatever the caller passes.
    /// </param>
    /// <param name="completionRecord">
    /// What the initiator still has to finish after this transaction (the completion audit, the <c>Completed</c> step, the
    /// post-rotation compaction). Written INSIDE this transaction, with the number of agent keys it removed filled in, so a committed
    /// rotation always has its unfinished work on record: a crash or a restart after the commit loses nothing, whatever the memory
    /// of the process held (see <see cref="DekRotationCompletionRecord"/>). Null for a peer, which has nothing to finish.
    /// </param>
    /// <returns>
    /// <c>agentsDeleted</c> counts only agents that carried a wrapped master DEK (auto-unlock
    /// agents); agents without key material survive a rotation untouched.
    /// </returns>
    public static async Task<(int agentsDeleted, int slotsDeleted, RewrapTally tally)> RewrapAllAsync(
        DbConnectionFactory connFactory,
        SessionService sessionService,
        byte[] oldDek, byte[] newDek, int newEpoch, string commitEventId,
        bool isInitiator,
        int? initiatorSlotId = null,
        byte[]? newWrappedSlotDek = null,
        byte[]? newWrappedSlotIv = null,
        string? chainEncryptedNewDekB64 = null,
        string? chainIvB64 = null,
        Action<DekRotationFlowStep, int, string>? progress = null,
        Microsoft.Extensions.Logging.ILogger? logger = null,
        bool createNextMetadataKey = false,
        DekRotationCompletionRecord? completionRecord = null,
        SealedRotationHooks? sealedHooks = null,
        byte[]? newSlotDoorPublicKey = null)
    {
        // Step B: the mirror of a sealed node (null elsewhere; both members do nothing on a plain node). Explicit argument first, else what
        // RunPreRewrapHooksAsync captured for this flow.
        sealedHooks ??= SealedRotationHooks.Current;
        var mirror = sealedHooks.Mirror;
        int agentsDeleted = 0;
        int slotsDeleted = 0;
        var tally = new RewrapTally();
        var doors = ResealedDoors.None;
        var serverPrepared = false;
        var serverUnprepared = new List<ServerRotationDoor>();

        Report(progress, DekRotationFlowStep.ReWrappingPerItem, 20,
            isInitiator ? "Re-wrapping article bodies..." : "Auto-accept: re-wrapping article bodies...");

        // The keys this node has left behind. A row can still be under one of them: it arrived late, from a node that had not
        // rotated yet. Its readers open it with them, so the rotation moves it to the new key rather than leave it on an old one.
        using var conn = connFactory.CreateConnection();
        using var tx = conn.BeginWriteTransaction();
        // Copied once the transaction is open: opening it is what can fail here, and it must leave no copy of a key behind.
        var retired = sessionService.GetCandidateDeks()
            .Where(k => !k.AsSpan().SequenceEqual(oldDek) && !k.AsSpan().SequenceEqual(newDek)).ToList();
        try
        {
            tally.Add(ReWrapTableAsync(conn, tx, "tbl_article_body", "article_id", "encrypted_dek", "dek_iv", oldDek, newDek, logger: logger, retiredDeks: retired));
            Report(progress, DekRotationFlowStep.ReWrappingPerItem, 35,
                isInitiator ? "Re-wrapping article versions..." : "Auto-accept: re-wrapping article versions...");

            // aadIdColumn = "article_id": version/conflict rows are keyed by their own GUID but
            // carry a copy of the ARTICLE's wrapped DEK, so the AAD is the article's.
            tally.Add(ReWrapTableAsync(conn, tx, "tbl_article_version", "id", "encrypted_dek", "dek_iv", oldDek, newDek,
                aadIdColumn: "article_id", logger: logger, retiredDeks: retired));
            Report(progress, DekRotationFlowStep.ReWrappingPerItem, 50,
                isInitiator ? "Re-wrapping conflict versions..." : "Auto-accept: re-wrapping conflict versions...");

            tally.Add(ReWrapTableAsync(conn, tx, "tbl_conflict_version", "id", "encrypted_dek", "dek_iv", oldDek, newDek,
                aadIdColumn: "article_id", logger: logger, retiredDeks: retired));
            Report(progress, DekRotationFlowStep.ReWrappingPerItem, 65,
                isInitiator ? "Re-wrapping media..." : "Auto-accept: re-wrapping media...");

            tally.Add(ReWrapTableAsync(conn, tx, "tbl_media", "id", "encrypted_dek", "dek_iv", oldDek, newDek, logger: logger, retiredDeks: retired));

            Report(progress, DekRotationFlowStep.ReWrappingPerItem, 70,
                isInitiator ? "Re-wrapping projection matrix..." : "Auto-accept: re-wrapping projection matrix...");

            ReWrapProjectionMatrix(conn, tx, oldDek, newDek, tally, logger, retired);

            Report(progress, DekRotationFlowStep.ReWrappingPerItem, 72,
                isInitiator ? "Re-wrapping node data keys..." : "Auto-accept: re-wrapping node data keys...");

            ReWrapNodeDataKeys(conn, tx, oldDek, newDek, tally, logger, retired);

            // Keep the key being retired, sealed under the new one (after the pass above, so it is
            // not re-wrapped twice): a body that arrives under it later, from a peer that was
            // offline or had not applied this rotation yet, must still open here after a restart,
            // when the in-memory retired cache is gone. Later rotations carry it forward with the
            // other node data keys. INSERT OR IGNORE: the name is this rotation's, a retry is a no-op.
            var retiredName = IRetiredMasterDekStore.KeyNamePrefix + commitEventId;
            var (retiredWrapped, retiredIv) = NodeDataKeyEnvelope.Wrap(retiredName, oldDek, newDek);
            conn.Execute(
                $"INSERT OR IGNORE INTO {NodeDataKeyEnvelope.TableName} (key_name, wrapped_key, iv, created_at) VALUES (@name, @wrapped, @iv, @now)",
                new { name = retiredName, wrapped = retiredWrapped, iv = retiredIv, now = DateTime.UtcNow.ToString("O") }, tx);

            Report(progress, DekRotationFlowStep.ReWrappingPerItem, 74,
                isInitiator ? "Re-encrypting remote-account tokens..." : "Auto-accept: re-encrypting remote-account tokens...");

            ReEncryptRemoteAccountTokens(conn, tx, oldDek, newDek, tally, logger, retired);

            Report(progress, DekRotationFlowStep.InvalidatingAgents, 75,
                isInitiator ? "Sealing the doors of those who stay to the new master key..." : "Auto-accept: sealing the doors of those who stay to the new master key...");

            // The quiet rotation (2.12, ADR 0012): every v2 door of somebody who stays is sealed to the new DEK from its public key, here, in
            // the rotation transaction - the superadmins' doors, recovery keys, the OS and server auto-unlock, quick unlock and the v2
            // auto-unlock agents. A v1 door cannot be re-sealed (only its secret can write it): a password or recovery door is kept and the
            // chain below lets it reach the new DEK at its next use; a v1 secret-keyed door and a v1 agent hold the old DEK under a secret this
            // node may not have, and are deleted as before (agents without key material are never touched).
            doors = ResealDoors(conn, tx, newDek, isInitiator ? initiatorSlotId : null);
            agentsDeleted = doors.AgentsDeleted;
            slotsDeleted = doors.SlotsDeleted;

            if (isInitiator)
            {
                Report(progress, DekRotationFlowStep.InvalidatingSlots, 80, "Re-sealing the initiator's door...");

                // With a door public key the new content is a sealed (v2) box (ADR 0012), else a v1 wrap; either way the door names its DEK.
                await conn.ExecuteAsync(
                    @"UPDATE tbl_key_slot SET encrypted_master_dek = @encDek, iv = @iv, door_version = @version, door_public_key = @pk, dek_fp = @fp
                      WHERE slot_id = @slotId",
                    new
                    {
                        encDek = newWrappedSlotDek, iv = newWrappedSlotIv, slotId = initiatorSlotId!.Value,
                        version = newSlotDoorPublicKey is null ? 1 : 2, pk = newSlotDoorPublicKey, fp = DekFingerprint.Of(newDek),
                    }, tx);

                // Nobody else's door is deleted any more and nobody's tbl_user.key_slot_id is cleared (2.12): the doors were re-sealed above.
            }

            // The bridge (DekBridge): the chain (NEW under OLD) is kept only while a v1 door is left that may need it; without one every
            // chain row goes, this rotation's included, so that the OLD DEK and a later copy of this database do not yield the NEW one (H10).
            if (!DekBridge.HasV1Doors(conn, tx))
            {
                chainEncryptedNewDekB64 = null;
                chainIvB64 = null;
                conn.Execute(DekBridge.ClearAllSql, transaction: tx);
            }

            // This rotation's own retired link (OLD under NEW), published after the commit (RotationLinks).
            if (conn.ExecuteScalar<string?>("SELECT node_id FROM tbl_node_identity LIMIT 1", transaction: tx) is { } linkAuthor)
                RotationLinks.Write(conn, tx, commitEventId, linkAuthor, oldDek, newDek);

            Report(progress, DekRotationFlowStep.Finalizing, 85,
                isInitiator ? "Updating sentinel and epoch..." : "Auto-accept: updating sentinel and epoch...");

            var newSentinel = MasterKeyManager.ComputeSentinel(newDek);
            await conn.ExecuteAsync(
                "UPDATE tbl_node_identity SET sentinel_value = @sentinel, dek_epoch = @epoch",
                new { sentinel = newSentinel, epoch = newEpoch }, tx);

            // Re-wrap this node's OWN Ed25519 identity seed to the new DEK, in the same
            // transaction. Without this the seed stays sealed under the pre-rotation DEK forever:
            // the FIRST rotation still opens it (oldDek is the key it was sealed under), but every
            // subsequent rotation — and every event signature after this one, which decrypts the
            // seed under the now-current new DEK — then fails. v=0 rows hold a plaintext seed that
            // does not depend on the DEK, so they are left untouched. Same never-roll-back rule as
            // the per-row rewrap: a seed that opens under neither key cannot be fixed here, and
            // aborting would only make the node unrecoverable.
            ReWrapNodeIdentitySeed(conn, tx, oldDek, newDek, tally, logger, retired);

            // The next metadata key, in this very transaction (see createNextMetadataKey): a rotation that commits has its key.
            if (isInitiator && createNextMetadataKey)
            {
                var nodeId = conn.ExecuteScalar<string?>("SELECT node_id FROM tbl_node_identity LIMIT 1", transaction: tx)
                    ?? throw new InvalidOperationException("Node is not initialized.");
                BeeMemoryBank.Vault.Metadata.MetadataKeyPublishMarker.CreateNextGeneration(conn, tx, newDek, newEpoch, nodeId);
            }

            // The work that is left once this transaction has committed, on record in the same commit (see completionRecord).
            if (completionRecord is not null)
                DekRotationCompletionRecord.Write(conn, tx, completionRecord with { AgentsDeleted = agentsDeleted });

            // Mark Applied INSIDE the rotation tx. If the process crashes between
            // tx.Commit() and the swap, the DB+state agree (Applied + new sentinel);
            // the startup sweep won't mark this as Failed.
            //
            // The chain material rides along in the SAME statement, and that is the point of
            // writing it here rather than anywhere else: LazySlotRewrapService walks the Applied
            // rotations to re-wrap a user's slot at their next login, and a row that says Applied
            // without the material to walk past it is the state that locks that user out. One
            // statement, so the two facts cannot disagree.
            //
            // Do not read these values back from the dek_rotation_commit event in tbl_event
            // instead: compaction deletes those (the initiator compacts right after rotating), and
            // once the row is gone the walk cannot start and the user can never unlock this node
            // again. tbl_dek_rotation_state is local, never synced, and nothing compacts it.
            // See migration 020, including why copying this material here adds no exposure that
            // tbl_event did not already have.
            await conn.ExecuteAsync(
                @"UPDATE tbl_dek_rotation_state
                     SET state = @state, applied_at = @now, updated_at = @now,
                         chain_encrypted_new_dek = COALESCE(@chainDek, chain_encrypted_new_dek),
                         chain_iv                = COALESCE(@chainIv,  chain_iv)
                   WHERE event_id = @eventId",
                new
                {
                    state = DekRotationState.Applied.ToString().ToUpperInvariant(),
                    now = DateTime.UtcNow.ToString("O"),
                    eventId = commitEventId,
                    chainDek = chainEncryptedNewDekB64,
                    chainIv = chainIvB64
                },
                tx);

            // Rule 1 of the write protocol (docs/design/step-b-spec.md 3.5, 4.3), before the sealed transaction commits: the database key
            // wrapped under the new DEK, and on the initiator its slot rewrapped under it. A failure here rolls the rotation back: a rotation
            // that commits without its wrapper would leave a sealed node nobody can open after a restart.
            if (mirror != null)
            {
                await mirror.AddDbKeyWrapperAsync(newDek);
                if (isInitiator)
                {
                    var slot = await conn.QuerySingleAsync<(string SlotType, byte[]? Salt, long? Memory, long? Iterations, long? Parallelism)>(
                        "SELECT slot_type, salt, argon_memory, argon_iterations, argon_parallelism FROM tbl_key_slot WHERE slot_id = @slotId",
                        new { slotId = initiatorSlotId!.Value }, tx);
                    await mirror.AddPendingDoorAsync(new PendingDoor(BootDoorKinds.Slot, initiatorSlotId.Value, slot.SlotType, newWrappedSlotDek!,
                        newWrappedSlotIv!, slot.Salt, (int?)slot.Memory, (int?)slot.Iterations, (int?)slot.Parallelism, null, null,
                        DekFingerprint.Of(newDek), newSlotDoorPublicKey is null ? 1 : 2, newSlotDoorPublicKey));
                }
                // Every re-sealed door, as pending with the new fingerprint, before the commit.
                foreach (var pending in doors.Pending)
                    await mirror.AddPendingDoorAsync(pending);
            }

            // The server checkbox: the enable record names the re-sealed door too before the commit, so the server stays armed whatever
            // happens next. Best effort: a record that could not be written here is written once more right after the commit (below); only a
            // crash before that switches the checkbox off at the next start.
            if (sealedHooks.ServerAutoUnlock is { } preparing)
                foreach (var change in doors.Server)
                {
                    try
                    {
                        await preparing.PrepareRotationAsync(change);
                        serverPrepared = true;
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        serverUnprepared.Add(change);
                        logger?.LogWarning("The enable record of the server checkbox could not name the re-sealed door ({Type}); it is written again after the commit.",
                            ex.GetType().Name);
                    }
                }

            tx.Commit();
        }
        catch
        {
            foreach (var key in retired) Array.Clear(key);
            tx.Rollback();
            // Rule 3 on failure: the rewrite drops the pending rows of a rotation that did not happen.
            await SlotDoors.RewriteAsync(mirror, logger);
            if (serverPrepared && sealedHooks.ServerAutoUnlock is { } undo)
            {
                try { await undo.OnDekRotatedAsync(committed: false); }
                catch (Exception ex) when (ex is not OperationCanceledException) { logger?.LogWarning("The enable record could not be settled after a failed rotation ({Type}).", ex.GetType().Name); }
            }
            throw;
        }

        foreach (var key in retired) Array.Clear(key);
        sessionService.SwapMasterDek(newDek);
        // Do NOT clear newDek — ownership transferred to SessionService.
        Array.Clear(oldDek, 0, oldDek.Length);

        // Rule 3 after the commit: doors, wrappers (the old one goes when nothing needs it any more, spec 3.4) and the mirrors. The session
        // holds the new DEK now, so it is the current one. Then the server checkbox: a re-sealed door settles the enable record on the new
        // door and DEK; a v1 door the commit deleted takes its enable record and a node-created key file with it. A failure is logged: the
        // record names both doors meanwhile, and the stale rule of 11.2 removes what is left of a deleted one at the next start.
        await SlotDoors.RewriteAsync(mirror, logger);
        if (sealedHooks.ServerAutoUnlock is { } serverAutoUnlock)
        {
            if (doors.Server.Count > 0)
            {
                // A record the rotation could not write before its commit (P11 O4) is written now, by the same step and the same rule (the
                // record still names the old door): then the settle below moves it to the re-sealed door and the new key.
                foreach (var late in serverUnprepared)
                {
                    try { await serverAutoUnlock.PrepareRotationAsync(late); }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        logger?.LogWarning("The enable record of the server checkbox could not name the re-sealed door after the rotation either ({Type}); " +
                            "\"Start unlocked after a restart\" is off at the next start until it is switched on again.", ex.GetType().Name);
                    }
                }
                try { await serverAutoUnlock.OnDekRotatedAsync(committed: true); }
                catch (Exception ex) { logger?.LogWarning(ex, "The enable record of the server checkbox could not be settled after the rotation; the next unlock settles it."); }
            }
            if (doors.ServerSlotDeleted)
            {
                try { await serverAutoUnlock.DisableLocalAsync(); }
                catch (Exception ex) { logger?.LogWarning(ex, "The local state of the server checkbox could not be removed after the rotation; the next start removes it."); }
            }
        }

        var completedMsg = isInitiator
            ? $"DEK rotation completed. Epoch {newEpoch - 1}\u2192{newEpoch}. Auto-unlock agent keys removed: {agentsDeleted}."
            : $"DEK rotation auto-accept completed. Epoch {newEpoch - 1}\u2192{newEpoch}. Auto-unlock agent keys removed: {agentsDeleted}. Old-format auto-unlock doors removed: {slotsDeleted}.";
        // Rows that survived the rotation without being rotated are said out loud, in the same
        // message the operator already reads, rather than left in a log they have no reason to
        // open. "AlreadyOnNewKey" is routine and healthy — it is the peer race, correctly handled.
        // "Unreadable" is not: each one is an article or media item that no longer opens.
        if (tally.AlreadyOnNewKey > 0)
            completedMsg += $" Rows already on the new key: {tally.AlreadyOnNewKey}.";
        if (tally.Unreadable > 0)
            completedMsg += $" UNREADABLE ROWS: {tally.Unreadable} ({string.Join(", ", tally.UnreadableExamples)})"
                          + " — these need manual recovery.";

        Report(progress, DekRotationFlowStep.Completed, 100, completedMsg);

        if (tally.Unreadable > 0)
        {
            logger?.LogError(
                "DEK rotation to epoch {Epoch} finished with {Count} unreadable row(s): {Examples}. "
                + "The rotation itself succeeded — these rows opened under neither the old nor the new master key.",
                newEpoch, tally.Unreadable, string.Join(", ", tally.UnreadableExamples));
        }

        return (agentsDeleted, slotsDeleted, tally);
    }

    /// <summary>What <see cref="ResealDoors"/> did: the counts for the messages, the boot doors to add as pending, the server doors re-sealed.</summary>
    internal sealed record ResealedDoors(int AgentsDeleted, int SlotsDeleted, List<PendingDoor> Pending, List<ServerRotationDoor> Server, bool ServerSlotDeleted)
    {
        public static ResealedDoors None => new(0, 0, [], [], false);
    }

    private static bool IsSecretKeyed(string slotType) =>
        slotType is KeySlotTypes.OsAutoUnlock or KeySlotTypes.ServerAutoUnlock or KeySlotTypes.QuickUnlock;

    /// <summary>
    /// The door pass of the quiet rotation, inside the rotation transaction. Key slots (the initiator's own, <paramref name="skipSlotId"/>, is
    /// written by the caller with its password): a v2 door is sealed to <paramref name="newDek"/> from its public key and names it; a v1
    /// secret-keyed door is deleted; a v1 password or recovery door is kept. Agents with a wrapped DEK: a v2 door (kdf 2) is sealed again, a
    /// v0/v1 one is deleted, whatever its status (a soft-deleted row that still holds an old DEK is a leftover that must not survive). Agents
    /// without key material are not touched: they authenticate as their owner and hold nothing a rotation could take.
    /// </summary>
    internal static ResealedDoors ResealDoors(System.Data.IDbConnection conn, System.Data.IDbTransaction tx, byte[] newDek, int? skipSlotId)
    {
        var pending = new List<PendingDoor>();
        var server = new List<ServerRotationDoor>();
        var serverDeleted = false;
        var slotsDeleted = 0;
        var agentsDeleted = 0;
        var newFp = DekFingerprint.Of(newDek);

        // Only the columns a door is made of (not created_at: a row with an odd timestamp must not stop a rotation).
        var slots = conn.Query<MasterKeyStore>(
            @"SELECT slot_id AS SlotId, slot_type AS SlotType, encrypted_master_dek AS EncryptedMasterDek, iv AS IV, salt AS Salt,
                     argon_memory AS ArgonMemory, argon_iterations AS ArgonIterations, argon_parallelism AS ArgonParallelism,
                     door_version AS DoorVersion, door_public_key AS DoorPublicKey, dek_fp AS DekFingerprint
                FROM tbl_key_slot ORDER BY slot_id", transaction: tx).ToList();
        foreach (var slot in slots)
        {
            if (slot.SlotId == skipSlotId) continue;
            if (slot.DoorVersion == Doors.V2 && slot.DoorPublicKey is { Length: DoorBox.PublicKeySize } publicKey)
            {
                var resealed = Doors.WithDoor(slot, Doors.SealTo(slot.SlotType, publicKey, newDek));
                conn.Execute("UPDATE tbl_key_slot SET encrypted_master_dek = @box, iv = @iv, dek_fp = @fp WHERE slot_id = @id",
                    new { box = resealed.EncryptedMasterDek, iv = resealed.IV, fp = newFp, id = slot.SlotId }, tx);
                pending.Add(SlotDoors.PendingFor(resealed, null));
                if (slot.SlotType == KeySlotTypes.ServerAutoUnlock)
                    server.Add(new ServerRotationDoor(SlotHash(slot), SlotHash(resealed), newFp));
            }
            else if (IsSecretKeyed(slot.SlotType))
            {
                conn.Execute("DELETE FROM tbl_key_slot WHERE slot_id = @id", new { id = slot.SlotId }, tx);
                slotsDeleted++;
                serverDeleted |= slot.SlotType == KeySlotTypes.ServerAutoUnlock;
            }
        }

        var agents = conn.Query<Agent>(
            @"SELECT id AS Id, key_hash AS KeyHash, encrypted_dek AS EncryptedDek, dek_iv AS DekIV, salt AS Salt, COALESCE(kdf_version, 0) AS KdfVersion,
                     door_public_key AS DoorPublicKey, dek_fp AS DekFingerprint, status AS Status
                FROM tbl_agent WHERE encrypted_dek IS NOT NULL", transaction: tx).ToList();
        foreach (var agent in agents)
        {
            if (agent.KdfVersion == Agent.SealedDoorKdfVersion && agent.DoorPublicKey is { Length: DoorBox.PublicKeySize } publicKey)
            {
                var door = Doors.SealTo(Doors.AgentKind, publicKey, newDek);
                conn.Execute("UPDATE tbl_agent SET encrypted_dek = @box, dek_iv = @iv, dek_fp = @fp WHERE id = @id",
                    new { box = door.Box, iv = door.Iv, fp = newFp, id = agent.Id }, tx);
                agent.EncryptedDek = door.Box;
                agent.DekIV = door.Iv;
                agent.DekFingerprint = newFp;
                if (agent.Status == "A") pending.Add(AgentDoors.PendingFor(agent));
            }
            else
            {
                conn.Execute("DELETE FROM tbl_agent WHERE id = @id", new { id = agent.Id }, tx);
                agentsDeleted++;
            }
        }

        return new ResealedDoors(agentsDeleted, slotsDeleted, pending, server, serverDeleted);
    }

    private static string SlotHash(MasterKeyStore s) =>
        BootDoorHash.OfSlot(s.SlotId, s.SlotType, s.EncryptedMasterDek, s.IV, s.Salt, s.ArgonMemory, s.ArgonIterations, s.ArgonParallelism, s.DoorVersion,
            s.DoorPublicKey);

    /// <summary>
    /// Re-wraps the semantic-search projection matrix, which is sealed directly under the master
    /// DEK (ProjectionMatrix.Wrap, no AAD) rather than under a per-row DEK — so it is invisible to
    /// ReWrapTableAsync's encrypted_dek/dek_iv shape and needs its own pass.
    /// <para>
    /// Without it the matrix stays sealed under the RETIRED DEK after a successful rotation:
    /// EmbeddingProjectionService.LoadMatrixAsync unwraps with the current master DEK, so every
    /// semantic query and every background re-embed would throw CryptographicException from then
    /// on, permanently and with no recovery path.
    /// </para>
    /// Runs inside the rotation transaction, so a failure here rolls the whole rotation back
    /// rather than leaving a half-rotated vault.
    /// </summary>
    internal static void ReWrapProjectionMatrix(
        System.Data.IDbConnection conn, System.Data.IDbTransaction tx, byte[] oldDek, byte[] newDek,
        RewrapTally tally, Microsoft.Extensions.Logging.ILogger? logger = null, IReadOnlyList<byte[]>? retiredDeks = null)
    {
        // Nodes that have never run semantic search have no row at all — nothing to do.
        var rows = conn.Query<dynamic>(
            "SELECT id AS id, encrypted_matrix AS enc, iv AS iv FROM tbl_projection_matrix", transaction: tx).ToList();

        foreach (var row in rows)
        {
            var enc = (byte[])row.enc;
            var iv = (byte[])row.iv;
            var id = (long)row.id;

            // UnwrapVersioned, not UnwrapDek: the payload is the serialized matrix (hundreds of
            // KB), not a 32-byte DEK, so UnwrapDek's exact-length dispatch would reject it.
            //
            // Same old-key/new-key question as the per-row DEKs above, and for the same reason:
            // tbl_projection_matrix is a replicated table, so a peer that rotated first can ship a
            // matrix already sealed under the new key. Unwrapping that with the old one throws, and
            // because this pass runs INSIDE the rotation transaction the throw takes the whole
            // rotation with it — permanently, on every retry. A matrix already where it needs to be
            // is simply left alone.
            byte[]? plainMatrix = TryUnwrapVersioned(enc, iv, oldDek);
            if (plainMatrix == null)
            {
                if (TryUnwrapVersioned(enc, iv, newDek) is { } already)
                {
                    Array.Clear(already, 0, already.Length);
                    continue;
                }

                plainMatrix = FirstOpened(retiredDeks, key => TryUnwrapVersioned(enc, iv, key));
            }
            if (plainMatrix == null)
            {

                // Readable under neither key. Do not throw: a throw here propagates out of the
                // rotation transaction and rolls the whole thing back on every retry — the
                // permanent lockout this class exists to avoid.
                //
                // So: count it, say so, and carry on. Leaving the row alone is deliberate rather
                // than deleting it — EmbeddingProjectionService.EnsureProjectionMatrixAsync already
                // handles a matrix that will not open, and regenerating one means every article's
                // stored projection has to be recomputed against the new matrix. That re-flagging is
                // its job and it knows how; a rewrap pass quietly deleting the row would start the
                // same recovery without the half that makes it correct.
                tally.Unreadable++;
                tally.UnreadableExamples.Add($"tbl_projection_matrix:{id}");
                logger?.LogError(
                    "DEK rotation: the projection matrix (row {Id}) opened under neither the old nor the new master key. "
                    + "The rotation continues; semantic search will regenerate the matrix and re-embed on its next pass.",
                    id);
                continue;
            }
            try
            {
                var (newEnc, newIv) = DekManager.WrapDek(plainMatrix, newDek);
                conn.Execute(
                    "UPDATE tbl_projection_matrix SET encrypted_matrix = @enc, iv = @iv WHERE id = @id",
                    new { enc = newEnc, iv = newIv, id }, tx);
            }
            finally
            {
                Array.Clear(plainMatrix, 0, plainMatrix.Length);
            }
        }
    }

    /// <summary>
    /// Re-wraps every node data key (<c>tbl_node_data_key</c>, migration 026) from the old master
    /// DEK to the new one. A node data key encrypts data a host keeps OUTSIDE this database — a
    /// separate file this transaction cannot reach — so the host seals that data under the data key
    /// instead of under the master DEK, and this pass is all a rotation has to do to carry it
    /// forward. Generic on purpose: each row is re-wrapped by its name without this code knowing
    /// what it protects.
    /// <para>
    /// Same three outcomes as the other passes: opened under the old key → re-sealed; already under
    /// the new key (a create that committed after the sentinel moved) → left alone; neither →
    /// counted unreadable and left in place rather than thrown, because a throw here would roll back
    /// the entire rotation on every retry. The host-side provider treats a row that opens under no
    /// key while the current DEK matches the sentinel as broken and replaces it. Hosts that never
    /// created a data key (mobile, CLI) simply have no rows.
    /// </para>
    /// </summary>
    internal static void ReWrapNodeDataKeys(
        System.Data.IDbConnection conn, System.Data.IDbTransaction tx, byte[] oldDek, byte[] newDek,
        RewrapTally tally, Microsoft.Extensions.Logging.ILogger? logger = null, IReadOnlyList<byte[]>? retiredDeks = null)
    {
        var rows = conn.Query<NodeDataKeyRow>(
            $"SELECT key_name AS Name, wrapped_key AS Wrapped, iv AS Iv FROM {NodeDataKeyEnvelope.TableName}",
            transaction: tx).ToList();

        foreach (var row in rows)
        {
            var dataKey = NodeDataKeyEnvelope.TryUnwrap(row.Name, row.Wrapped, row.Iv, oldDek);
            if (dataKey is null)
            {
                if (NodeDataKeyEnvelope.TryUnwrap(row.Name, row.Wrapped, row.Iv, newDek) is { } already)
                {
                    Array.Clear(already);
                    tally.AlreadyOnNewKey++;
                    continue;
                }

                dataKey = FirstOpened(retiredDeks, key => NodeDataKeyEnvelope.TryUnwrap(row.Name, row.Wrapped, row.Iv, key));
            }
            if (dataKey is null)
            {
                tally.Unreadable++;
                tally.UnreadableExamples.Add($"{NodeDataKeyEnvelope.TableName}:{row.Name}");
                logger?.LogError(
                    "DEK rotation: node data key {Name} opened under neither the old nor the new master key. "
                    + "The rotation continues; the data it protects stays unreadable on this node, and its "
                    + "owner creates a new key on next use.", row.Name);
                continue;
            }

            try
            {
                var (wrapped, iv) = NodeDataKeyEnvelope.Wrap(row.Name, dataKey, newDek);
                conn.Execute(
                    $"UPDATE {NodeDataKeyEnvelope.TableName} SET wrapped_key = @wrapped, iv = @iv WHERE key_name = @name",
                    new { wrapped, iv, name = row.Name }, tx);
                tally.Rewrapped++;
            }
            finally
            {
                Array.Clear(dataKey);
            }
        }
    }

    /// <summary>
    /// Re-encrypts every remote-account bearer token (<c>tbl_remote_account.encrypted_token</c>),
    /// which <c>RemoteAccountService</c> seals directly under the master DEK. The table lives in this
    /// database, so the tokens are simply carried forward inside the rotation transaction; without
    /// this pass every rotation would leave every remote account unable to authenticate.
    /// Same three outcomes as the other passes — re-sealed, already on the new key (a token written
    /// by a request that raced the rotation), or counted unreadable and left alone, never thrown.
    /// </summary>
    internal static void ReEncryptRemoteAccountTokens(
        System.Data.IDbConnection conn, System.Data.IDbTransaction tx, byte[] oldDek, byte[] newDek,
        RewrapTally tally, Microsoft.Extensions.Logging.ILogger? logger = null, IReadOnlyList<byte[]>? retiredDeks = null)
    {
        var rows = conn.Query<RemoteTokenRow>(
            "SELECT id AS Id, encrypted_token AS Token, token_iv AS Iv FROM tbl_remote_account",
            transaction: tx).ToList();

        foreach (var row in rows)
        {
            var token = RemoteAccountService.TryOpenToken(row.Token, row.Iv, oldDek);
            if (token is null)
            {
                if (RemoteAccountService.TryOpenToken(row.Token, row.Iv, newDek) is not null)
                {
                    tally.AlreadyOnNewKey++;
                    continue;
                }

                token = FirstOpened(retiredDeks, key => RemoteAccountService.TryOpenToken(row.Token, row.Iv, key));
            }
            if (token is null)
            {
                tally.Unreadable++;
                tally.UnreadableExamples.Add($"tbl_remote_account:{row.Id}");
                logger?.LogError(
                    "DEK rotation: remote account {Id} has a token that opened under neither the old nor the new master key. "
                    + "The rotation continues; re-enter that account's credentials.", row.Id);
                continue;
            }

            var (cipher, iv) = RemoteAccountService.SealToken(token, newDek);
            conn.Execute(
                "UPDATE tbl_remote_account SET encrypted_token = @cipher, token_iv = @iv WHERE id = @id",
                new { cipher, iv, id = row.Id }, tx);
            tally.Rewrapped++;
        }
    }

    private sealed class RemoteTokenRow
    {
        public string Id { get; set; } = "";
        public byte[]? Token { get; set; }
        public byte[]? Iv { get; set; }
    }

    private sealed class NodeDataKeyRow
    {
        public string Name { get; set; } = "";
        public byte[]? Wrapped { get; set; }
        public byte[]? Iv { get; set; }
    }

    /// <summary>
    /// Re-wraps the node's own Ed25519 identity seed (tbl_node_identity.ed25519_private_key) from
    /// the old master DEK to the new one, so the rotation is self-perpetuating: after it, the seed
    /// opens under the current DEK, which is what the next rotation's <c>ResolveNewDek</c> and every
    /// post-rotation event signature both require. Only v=1 (DEK-wrapped) rows are touched; v=0
    /// (legacy plaintext seed) rows do not depend on the DEK.
    /// <para>
    /// Runs inside the rotation transaction. A seed that opens under neither key is counted as
    /// unreadable and logged rather than thrown — a throw here would roll the whole rotation back on
    /// every retry, the permanent lockout this class exists to avoid.
    /// </para>
    /// </summary>
    internal static void ReWrapNodeIdentitySeed(
        System.Data.IDbConnection conn, System.Data.IDbTransaction tx,
        byte[] oldDek, byte[] newDek, RewrapTally tally, Microsoft.Extensions.Logging.ILogger? logger = null,
        IReadOnlyList<byte[]>? retiredDeks = null)
    {
        var row = conn.QuerySingleOrDefault(
            @"SELECT node_id AS NodeId, ed25519_private_key AS Pk,
                     ed25519_private_key_iv AS Iv, ed25519_private_key_v AS V
                FROM tbl_node_identity LIMIT 1", transaction: tx);
        if (row is null) return;

        int version = (int)(long)row.V;
        if (version == 0) return; // plaintext seed, DEK-independent — nothing to re-wrap.
        // v=2: the seed is not in the database at all (blind node, Android blind copy) — the row
        // carries the public key and empty private columns, and the key file or the Keystore holds
        // the seed. There is nothing here to re-wrap, and reading it as a v1 row is not a harmless
        // miss: ed25519_private_key_iv is NULL, so the row fell into MarkUnreadable and every
        // rotation reported "UNREADABLE ROWS: 1 (tbl_node_identity:…) — manual recovery required"
        // for a node whose identity was never in any danger.
        if (version == NodeIdentityCrypto.ExternalKeyVersion) return;

        var nodeIdStr = (string)row.NodeId;
        var nodeId = Guid.Parse(nodeIdStr);
        var storedPk = (byte[])row.Pk;
        var storedIv = row.Iv as byte[];

        void MarkUnreadable(string reason)
        {
            tally.Unreadable++;
            tally.UnreadableExamples.Add("tbl_node_identity:ed25519_private_key");
            logger?.LogError(
                "DEK rotation: the node's own Ed25519 identity seed could not be re-wrapped ({Reason}). "
                + "The rotation continues, but this node cannot sign events or rotate again until its "
                + "identity seed is restored.", reason);
        }

        if (storedIv is null)
        {
            MarkUnreadable("v1 row missing ed25519_private_key_iv");
            return;
        }

        byte[]? seed = null;
        try
        {
            seed = NodeIdentityVault.GetDecryptedPrivateKey(storedPk, storedIv, 1, nodeId, oldDek);
        }
        catch (System.Security.Cryptography.CryptographicException)
        {
            // Not under the old key. Either a racing path already re-wrapped it to the new key
            // (idempotent, fine), or it opens under neither (genuinely unrecoverable).
            try
            {
                Array.Clear(NodeIdentityVault.GetDecryptedPrivateKey(storedPk, storedIv, 1, nodeId, newDek));
                return; // already on the new key.
            }
            catch (System.Security.Cryptography.CryptographicException)
            {
                seed = FirstOpened(retiredDeks, key =>
                {
                    try { return NodeIdentityVault.GetDecryptedPrivateKey(storedPk, storedIv, 1, nodeId, key); }
                    catch (System.Security.Cryptography.CryptographicException) { return null; }
                });
                if (seed is null)
                {
                    MarkUnreadable("opened under no master key this node knows");
                    return;
                }
            }
        }

        try
        {
            var (rewrapped, iv) = NodeIdentityVault.EncryptPrivateKey(seed, newDek, nodeId);
            conn.Execute(
                @"UPDATE tbl_node_identity
                     SET ed25519_private_key = @pk, ed25519_private_key_iv = @iv, ed25519_private_key_v = 1
                   WHERE node_id = @nodeId",
                new { pk = rewrapped, iv, nodeId = nodeIdStr }, tx);
        }
        finally
        {
            Array.Clear(seed, 0, seed.Length);
        }
    }

    /// <summary>
    /// Builds AAD for a per-row DEK wrap. Format must match the encrypt-side AAD used
    /// when the row was created. For v=1 rows, AAD includes a table-specific
    /// prefix and the OWNING ENTITY's id bytes — the article_id for every article-scoped
    /// DEK, the media_id for media. For v=0 rows (legacy plaintext wrap) returns null —
    /// DekManager.UnwrapDek handles that path.
    /// </summary>
    /// <param name="aadId">
    /// The owning entity's id, NOT necessarily the row's primary key. For tbl_article_body
    /// and tbl_media the two coincide; for tbl_article_version / tbl_conflict_version the PK
    /// is a per-row GUID while the AAD is built from the parent article_id — those rows carry
    /// a byte-for-byte copy of the article body's wrapped DEK (ArticleService.UpdateAsync,
    /// EventApplier.Article's conflict paths), so they must be unwrapped with the article's
    /// AAD, exactly as every reader does (BeeReadTools.GetArticleVersion, VersionEndpoints).
    /// Deriving it from the row PK instead makes rotation throw AuthenticationTagMismatch on
    /// any vault whose articles have ever been edited.
    /// </param>
    internal static byte[]? BuildPerRowAadForTable(string tableName, string aadId, byte[] wrapped)
    {
        // v=0 legacy (no version prefix) → no AAD. The v0/v1 rule itself lives in EnvelopeFraming;
        // any malformed length is rejected by DekManager.UnwrapDek whatever AAD is passed here.
        if (!EnvelopeFraming.IsVersioned(wrapped)) return null;
        var framing = tableName switch
        {
            "tbl_article_body" => EnvelopeFraming.Article,
            "tbl_article_version" => EnvelopeFraming.Article,
            "tbl_conflict_version" => EnvelopeFraming.Article,
            "tbl_media" => EnvelopeFraming.Media,
            _ => null
        };
        if (framing == null) return null;
        // aadId is the article_id / media_id GUID (string form). Convert back to bytes via Guid.
        if (!Guid.TryParse(aadId, out var pkGuid))
        {
            // Not a GUID at all — no AAD scheme applies. A v1 row then fails to unwrap, which is
            // the correct signal that the row's format is not what this table's scheme expects.
            return null;
        }
        return framing.DekAad(pkGuid);
    }

    /// <param name="aadIdColumn">
    /// Column holding the id the per-row AAD is built from. Defaults to <paramref name="pkColumn"/>,
    /// which is correct only where the row IS the entity (tbl_article_body, tbl_media). Version and
    /// conflict rows must pass "article_id" — see <see cref="BuildPerRowAadForTable"/>.
    /// </param>
    internal static RewrapTally ReWrapTableAsync(
        System.Data.IDbConnection conn,
        System.Data.IDbTransaction tx,
        string tableName,
        string pkColumn,
        string dekColumn,
        string dekIvColumn,
        byte[] oldDek,
        byte[] newDek,
        string? aadIdColumn = null,
        Microsoft.Extensions.Logging.ILogger? logger = null,
        IReadOnlyList<byte[]>? retiredDeks = null)
    {
        var tally = new RewrapTally();
        aadIdColumn ??= pkColumn;
        // Keyset pagination instead of OFFSET. SQLite scans+discards rows on
        // OFFSET, making each batch progressively slower (O(n²) for the whole rewrap). Keyset
        // (WHERE pk > @lastPk ORDER BY pk LIMIT N) is O(n) total. PK columns here are TEXT
        // (article_id, id) — no special collation needed since rows we just UPDATE'd retain
        // their PK values, ORDER BY pk is stable across the batch.
        const int batchSize = 500;
        string? lastPk = null;
        while (true)
        {
            var sql = lastPk == null
                ? $"SELECT [{pkColumn}] AS pk, [{aadIdColumn}] AS aad_id, [{dekColumn}] AS enc_dek, [{dekIvColumn}] AS dek_iv FROM [{tableName}] ORDER BY [{pkColumn}] LIMIT @limit"
                : $"SELECT [{pkColumn}] AS pk, [{aadIdColumn}] AS aad_id, [{dekColumn}] AS enc_dek, [{dekIvColumn}] AS dek_iv FROM [{tableName}] WHERE [{pkColumn}] > @lastPk ORDER BY [{pkColumn}] LIMIT @limit";

            var rows = conn.Query<dynamic>(sql, new { limit = batchSize, lastPk }, tx).ToList();
            if (rows.Count == 0) break;


            foreach (var row in rows)
            {
                var encDek = (byte[])row.enc_dek;
                var dekIv = (byte[])row.dek_iv;
                var pk = (string)row.pk;
                var aadId = (string)row.aad_id;

                // Hold plainDek in try/finally so an exception from Wrap or Execute can't leak
                // the per-item DEK on the heap. Use DekManager (per-row AAD) — these are
                // article/media DEKs, not master DEKs. AAD format depends on the table.
                // Framing must survive the rewrap. Every reader decides "is this row v1?" from the
                // DEK blob itself (length > 48 && blob[0] == 0x01) and then applies the v1 AAD to
                // BOTH the DEK unwrap and the BODY decrypt. WrapDek always emits v1, so re-wrapping
                // a legacy v0 row with it silently relabels the row: readers switch to v1 AAD while
                // the body ciphertext is still v0 and was sealed with none, and the row is lost for
                // good. Rotation is the one place that must preserve v0.
                var aad = BuildPerRowAadForTable(tableName, aadId, encDek);

                // A row that does not unwrap under the OLD DEK must not throw out of this loop: that
                // rolls the whole rotation back on every retry and leaves the node permanently unable
                // to finish it. It is the expected case whenever a peer ships an article written
                // AFTER the rotation but BEFORE this node applied it — its DEK is already wrapped
                // under the NEW master key.
                //
                // So the failure of one row must not be able to destroy the node. Try the old key
                // (the normal case), then the new one (the row raced ahead of us and is already
                // where it needs to be — leave it alone), and only if NEITHER opens it treat the row
                // as unreadable: record it, and carry on. Rolling back forever protects nothing —
                // the rows that could be rotated stay unrotated too, and the operator gets a node
                // that cannot be recovered rather than one article that cannot be read.
                byte[]? plainDek = TryUnwrap(encDek, dekIv, oldDek, aad);
                if (plainDek == null)
                {
                    if (TryUnwrap(encDek, dekIv, newDek, aad) is { } already)
                    {
                        Array.Clear(already, 0, already.Length);
                        tally.AlreadyOnNewKey++;
                        lastPk = pk;
                        continue;
                    }

                    plainDek = FirstOpened(retiredDeks, key => TryUnwrap(encDek, dekIv, key, aad));
                }
                if (plainDek == null)
                {
                    // Readable under no key this node knows. Nothing this routine can do will help, and it is
                    // the operator who has to know: name the row so it can be found.
                    tally.Unreadable++;
                    tally.UnreadableExamples.Add($"{tableName}:{pk}");
                    logger?.LogError(
                        "DEK rotation: {Table} row {Pk} could not be unwrapped with either the old or the new master key. "
                        + "The rotation continues; this row stays unreadable and needs manual recovery.",
                        tableName, pk);
                    lastPk = pk;
                    continue;
                }

                try
                {
                    // v0 stays v0, v1 stays v1 under the same AAD it was just unwrapped with.
                    var (newEnc, newIv) = EnvelopeFraming.RewrapDek(plainDek, encDek, newDek, aad);
                    conn.Execute(
                        $"UPDATE [{tableName}] SET [{dekColumn}] = @enc, [{dekIvColumn}] = @iv WHERE [{pkColumn}] = @pk",
                        new { enc = newEnc, iv = newIv, pk },
                        tx);
                    tally.Rewrapped++;
                }
                finally
                {
                    Array.Clear(plainDek, 0, plainDek.Length);
                }

                lastPk = pk;
            }
        }

        return tally;
    }

    /// <summary>
    /// Unwraps with <paramref name="candidateDek"/>, or returns null if that key is not the one this
    /// row was sealed under.
    ///
    /// <para>
    /// A failed unwrap is an authentication-tag mismatch, which is AES-GCM working correctly, not an
    /// error condition — so it is caught rather than propagated. Only the cryptographic failures are
    /// swallowed: anything else (a malformed row, a disposed key) still throws, because those mean
    /// the caller's assumptions are broken rather than "wrong key".
    /// </para>
    /// </summary>
    /// <summary>
    /// <see cref="TryUnwrap"/> for the versioned (non-fixed-length) payloads — see its doc for why a
    /// failed unwrap is a normal answer here rather than an error.
    /// </summary>
    private static byte[]? TryUnwrapVersioned(byte[] enc, byte[] iv, byte[] candidateDek)
    {
        try
        {
            return DekManager.UnwrapVersioned(enc, iv, candidateDek);
        }
        catch (System.Security.Cryptography.CryptographicException)
        {
            return null;
        }
    }

    private static T? FirstOpened<T>(IReadOnlyList<byte[]>? keys, Func<byte[], T?> open) where T : class
    {
        foreach (var key in keys ?? [])
            if (open(key) is { } opened) return opened;
        return null;
    }

    private static byte[]? TryUnwrap(byte[] encDek, byte[] dekIv, byte[] candidateDek, byte[]? aad)
    {
        try
        {
            return DekManager.UnwrapDek(encDek, dekIv, candidateDek, aad);
        }
        catch (System.Security.Cryptography.AuthenticationTagMismatchException)
        {
            return null;
        }
        catch (System.Security.Cryptography.CryptographicException)
        {
            // Some platforms surface a tag mismatch as the base type rather than the specific one.
            return null;
        }
    }
}

/// <summary>
/// What one table's rewrap actually did. Counted rather than inferred, because "the rotation
/// finished" and "every row came with it" are different statements and an operator needs the second
/// one: a row left behind is an article that no longer opens, and it must not be discoverable only
/// by a user hitting it months later.
/// </summary>
public sealed class RewrapTally
{
    /// <summary>Rows opened with the old key and re-sealed under the new one — the normal path.</summary>
    public int Rewrapped { get; set; }

    /// <summary>
    /// Rows already sealed under the new key. These arrived from a peer that had applied the
    /// rotation before this node did; they are already where they need to be and were left alone.
    /// </summary>
    public int AlreadyOnNewKey { get; set; }

    /// <summary>Rows that opened under neither key. Each one is an article or media item that stays unreadable.</summary>
    public int Unreadable { get; set; }

    /// <summary>Identifiers of unreadable rows, for the operator to chase. Capped by what is worth logging.</summary>
    public List<string> UnreadableExamples { get; } = [];

    public void Add(RewrapTally other)
    {
        Rewrapped += other.Rewrapped;
        AlreadyOnNewKey += other.AlreadyOnNewKey;
        Unreadable += other.Unreadable;
        foreach (var e in other.UnreadableExamples)
            if (UnreadableExamples.Count < 20) UnreadableExamples.Add(e);
    }
}
