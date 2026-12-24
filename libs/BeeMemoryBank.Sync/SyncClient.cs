using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using BeeMemoryBank.Core.Interfaces;
using BeeMemoryBank.Core.Models;
using BeeMemoryBank.Core.Services;
using BeeMemoryBank.Crypto;
using BeeMemoryBank.Storage.Sqlite;
using BeeMemoryBank.Sync.Blind;
using Microsoft.Extensions.Logging;

namespace BeeMemoryBank.Sync;

/// <summary>
/// Performs bidirectional synchronization with a single remote node over HTTP.
/// Pull: downloads events from the remote node and applies them.
/// Push: sends local events to the remote node.
/// </summary>
public class SyncClient(
    INodeIdentityRepository nodeRepo,
    IEventLogRepository eventLogRepo,
    ISyncPositionRepository syncPositionRepo,
    ISyncPushPositionRepository pushPositionRepo,
    EventApplier eventApplier,
    INodeAuthSigner authSigner,
    ILogger<SyncClient> logger,
    PeerNewerProtocolState peerNewerProtocolState,
    ISyncQuarantineRepository quarantineRepo,
    IBlobRepository blobRepo,
    IRestoreRetrier? restoreRetrier = null,
    BlindState? blindState = null,
    IRemoteSentinelVerifier? sentinelVerifier = null,
    // Step A (docs/design/step-a-spec.md 5.2, 5.6, 5.7): what this node declares and accepts, and where it records what a
    // peer showed. Every host registers both; a hand-built client without them behaves as 2.5.1 did.
    Metadata.ISyncProtocolPolicy? protocolPolicy = null,
    IWhitelistRepository? whitelistRepo = null,
    // What a peer says it runs on is kept here for the network map; a hand-built client without it just does not remember.
    PeerContactLog? contacts = null,
    // What other peers report about the rest (their my-standing): "not on this network, reachable through X" (docs/design/lan-peer-sync.md 10).
    Channels.PeerReachability? reachability = null,
    // The TLS key of a peer this device holds none for (a join before 2.5.1 did not store it), taken from the standing of a trusted node (BMB-337).
    PeerTlsBackfill? tlsBackfill = null,
    // Where a peer's word about this node's own standing is kept (OwnAdminRights).
    IDbConnectionFactory? connections = null)
{
    // WhenWritingNull: the push body is written through this too, and the stripped envelope
    // fields (SyncWire.Strip) must vanish from the wire, not ride along as explicit nulls.
    private static readonly JsonSerializerOptions JsonOpts = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    /// <summary>
    /// A full node's sync with one whitelisted peer (the scheduler's cycle, and the reseed's pull): <see cref="SyncWithAsync"/>,
    /// plus one rule for a BLIND peer. A blind node is seeded from this node's own package, and its log then starts at
    /// the checkpoint the seed left (its <c>last_compaction_cp</c>): everything at or below it is this node's own content.
    /// A node that has NO pull position for it (a used volume paired again after a re-key cleared the positions) would be
    /// answered 410 SEQUENCE_TOO_OLD on every cycle, the pull would throw before the push, and nothing would ever reach
    /// the blind node. So on that 410 the pull position becomes the peer's checkpoint and the sync is retried once.
    /// <para>The checkpoint is the peer's own word, so it is adopted only when ALL of these hold; otherwise the 410
    /// propagates, and the scheduler reports it as the blind node's refusal:
    /// (a) the body's code is <c>SEQUENCE_TOO_OLD</c>, not just any 410; (b) this node holds no pull position for the peer
    /// (a cursor that exists is never advanced by a 410, which is also what makes an adoption happen once per pairing: it
    /// leaves the cursor behind, so a second 410 is a refusal); (c) the peer is blind; (d) the checkpoint is above zero and
    /// not above the head the same body reports (a body without a head is refused). A blind node's log is empty right
    /// after a seed while its checkpoint is the old head, so it reports head 0: an empty log has no head to check the
    /// checkpoint against and is taken at its word (see the last paragraph).</para>
    /// <para>The position adopted is the blind node's OWN checkpoint, in its own sequence space, never the package's
    /// (which is in this node's space): using that would skip what the phones push to the blind node next. The blind
    /// side's counter is not touched: other peers hold positions in that space.</para>
    /// <para>Not for a phone: the mobile hosts call <see cref="SyncWithAsync"/>, where a peer that pulled below a blind
    /// node's checkpoint still gets its 410. A 410 from a peer that is not blind is a real wipe-and-rejoin case and stays
    /// one, except for a full peer this node has never pulled from (<see cref="AdoptFullPeerCheckpointAsync"/>, in
    /// <see cref="SyncWithAsync"/>, so the phones have it too). A <see cref="PushGapException"/> is the other direction (the peer is behind us) and is never adopted.</para>
    /// <para>The accepted limit: a blind peer can still claim a checkpoint inside its own log (or, with an empty log, any
    /// checkpoint), which equals withholding the events below it, and a peer that withholds events can do that anyway. What
    /// it withholds is not lost: the phones that pushed those events to it also sync with this node directly. Nothing here
    /// can be proven from the peer's numbers alone; what is checked is that a 410 cannot move a cursor that exists, cannot
    /// carry a claim its own body contradicts, and cannot do it more than once per pairing.</para>
    /// </summary>
    public async Task<int> SyncWithPeerAsync(
        HttpClient http, string remoteApiBase, Guid peerNodeId, CancellationToken ct = default)
    {
        try
        {
            return await SyncWithAsync(http, remoteApiBase, peerNodeId, ct);
        }
        catch (SnapshotRequiredException ex) when (ex is not PushGapException && BlindNodeId.IsBlind(peerNodeId))
        {
            if (await WhyNotToAdoptAsync(ex, peerNodeId) is { } why)
            {
                logger.LogWarning("Not taking the checkpoint of blind node {NodeId} ({Url}) as the pull position: {Why}.",
                    peerNodeId, ex.RemoteUrl, why);
                throw;
            }
            // The rules above read the position; the write must not trust that read. Two syncs with the same blind peer
            // can overlap (the scheduler's cycle and a reseed's pull from the Blind nodes page do not share a lock), and
            // with an upsert both adopted, the second moving the cursor the first had just set. TryAdoptAsync only ever
            // creates the row: one caller adopts, the other finds a cursor and simply syncs from it (where a further 410
            // is a refusal, as for any cursor that exists).
            if (!await syncPositionRepo.TryAdoptAsync(peerNodeId, ex.LastCompactionCp))
                return await SyncWithAsync(http, remoteApiBase, peerNodeId, ct);
            logger.LogWarning(
                "Blind node {NodeId} ({Url}) starts its log at checkpoint {Cp} (its head is {Head}); this node held no pull " +
                "position for it. Everything at or below the checkpoint came from this node's own seed, so the pull position " +
                "is now {Cp}.",
                peerNodeId, ex.RemoteUrl, ex.LastCompactionCp, ex.CurrentHeadSeq, ex.LastCompactionCp);
            await RecordAdoptionAsync(peerNodeId, ex.LastCompactionCp);
            return await SyncWithAsync(http, remoteApiBase, peerNodeId, ct);
        }
    }

    /// <summary>Why a blind peer's 410 must not become a pull position, or null when it may (see <see cref="SyncWithPeerAsync"/>).</summary>
    private async Task<string?> WhyNotToAdoptAsync(SnapshotRequiredException ex, Guid peerNodeId)
    {
        if (!string.Equals(ex.ErrorCode, SnapshotRequiredException.SequenceTooOldCode, StringComparison.Ordinal))
            return $"its 410 does not carry the {SnapshotRequiredException.SequenceTooOldCode} code";   // what it says instead is its own text: not quoted
        // A position a join snapshot brought is not this node's own reading of that log: the peer may have compacted past it
        // before this node's first pull.
        if (await syncPositionRepo.GetAsync(peerNodeId) is { } held && !(held.Inherited && ex.LastCompactionCp > held.LastSequenceNum))
            return $"this node already holds a pull position for it ({held.LastSequenceNum}), and a 410 never moves a cursor that exists";
        if (ex.LastCompactionCp <= 0)
            return $"its checkpoint ({ex.LastCompactionCp}) is not above zero";
        if (!ex.HeadReported || ex.CurrentHeadSeq < 0)
            return "it does not say what its head is";
        if (ex.CurrentHeadSeq > 0 && ex.LastCompactionCp > ex.CurrentHeadSeq)
            return $"its checkpoint ({ex.LastCompactionCp}) is above the head ({ex.CurrentHeadSeq}) it reports for the same log";
        return null;
    }

    /// <summary>
    /// A node that joined from a snapshot holds a pull position for its host only (SnapshotJoin): the package carries no
    /// positions, and the host's would be in other nodes' sequence spaces anyway. Every other full peer, imported from the
    /// host's whitelist, is first asked for its log from 0, and one that has compacted answers 410 SEQUENCE_TOO_OLD on
    /// every cycle: the node asked to be wiped and joined again, which made the same node again, never pushed or reported
    /// to that peer, and so held up the peer's next compaction too (as a peer that never synced).
    /// <para>What a full peer compacted, every peer it had then had received: its compaction refuses while any active
    /// peer is behind the cut or never synced (CompactionService), unless an operator forces it, which strands those
    /// peers visibly. This node holds a cursor for another full peer and pulls that peer's whole tail from it (a cursor
    /// below that peer's own checkpoint is a refusal there, never silence), so what lies at or below this checkpoint
    /// reaches it from there. So a full peer it has NEVER pulled from may be pulled from its own checkpoint, once. Adopted
    /// only when ALL of these hold, otherwise the 410 stays the refusal it was: (a) the code is SEQUENCE_TOO_OLD; (b) no
    /// pull position for the peer exists (TryAdoptAsync only ever creates the row, so a cursor that exists is never moved
    /// and a second 410 is a refusal); (c) the checkpoint is above zero and not above the head the same body reports;
    /// (d) this node holds a pull position for another full peer - a node restored from a blind node holds none, and what
    /// the peer cut may never have reached it.</para>
    /// <para>The accepted limit: a peer that compacted after the host's snapshot and before it learned of this node,
    /// while this node cannot reach the host, leaves what the host received from it in between to the relays (any peer
    /// this node syncs with that holds it). The refusal it replaces gave this node nothing of that peer at all.</para>
    /// </summary>
    /// <returns>The position to pull from now, or null when the 410 stays a refusal.</returns>
    private async Task<long?> AdoptFullPeerCheckpointAsync(SnapshotRequiredException ex, Guid peerNodeId)
    {
        var why = await WhyNotToAdoptAsync(ex, peerNodeId);
        if (why is null && (ex.CurrentHeadSeq <= 0 || ex.LastCompactionCp > ex.CurrentHeadSeq))
            why = $"its checkpoint ({ex.LastCompactionCp}) is not inside the log it reports (head {ex.CurrentHeadSeq})";
        if (why is null && !(await syncPositionRepo.GetAllAsync())
                .Any(p => p.RemoteNodeId != peerNodeId && !BlindNodeId.IsBlind(p.RemoteNodeId)))
            why = "this node holds no pull position for any other full peer, so what it compacted may never have reached this node";
        if (why is not null)
        {
            logger.LogWarning("Not taking the checkpoint of {NodeId} ({Url}) as the pull position: {Why}.", peerNodeId, ex.RemoteUrl, why);
            return null;
        }

        // Another sync with the same peer created the row between the read and here: pull from that one (where a further 410 is a refusal).
        if (!await syncPositionRepo.TryAdoptAsync(peerNodeId, ex.LastCompactionCp))
            return (await syncPositionRepo.GetAsync(peerNodeId))?.LastSequenceNum;

        logger.LogWarning(
            "{NodeId} ({Url}) has compacted its log up to checkpoint {Cp} (its head is {Head}), and this node never pulled from it " +
            "(it joined through another node). Everything at or below the checkpoint was received by that peer's peers, so the pull " +
            "position for it is now {Cp}.",
            peerNodeId, ex.RemoteUrl, ex.LastCompactionCp, ex.CurrentHeadSeq, ex.LastCompactionCp);
        return ex.LastCompactionCp;
    }

    /// <summary>What the Blind nodes page shows as "adopted checkpoint N". A failure to note it must not fail the sync.</summary>
    private async Task RecordAdoptionAsync(Guid peerNodeId, long checkpoint)
    {
        if (blindState is null) return;
        try { await blindState.SetAdoptedCheckpointAsync(peerNodeId, checkpoint); }
        catch (Exception ex) { logger.LogWarning(ex, "Could not note the adopted checkpoint of blind node {NodeId}", peerNodeId); }
    }

    /// <summary>
    /// What every session starts with: the sentinel check, who answers (the node id and the key on record), a protocol this node
    /// syncs with, and a token.
    /// </summary>
    private async Task<(NodeIdentity Identity, RemoteIdentity Remote, string Token)> OpenSessionAsync(
        HttpClient http, string remoteApiBase, Guid expectedPeerNodeId, CancellationToken ct)
    {
        var identity = await nodeRepo.GetAsync()
            ?? throw new InvalidOperationException("Local node is not initialized.");

        // 0. Verify DEK compatibility via sentinel - a check only a node that holds the master DEK can make
        //    (IRemoteSentinelVerifier is registered by such nodes; a blind node has none and skips it)
        if (sentinelVerifier is not null)
            await sentinelVerifier.VerifyAsync(http, remoteApiBase, ct);

        // 1. Get remote node identity
        var remoteIdentity = await GetRemoteIdentityAsync(http, remoteApiBase, ct);
        logger.LogDebug("Synchronizing with {NodeId} ({Base})", remoteIdentity.NodeId, remoteApiBase);

        // 2. Authentication. The audience anchor for the challenge-relay protection is
        // expectedPeerNodeId — the caller's whitelist entry — never remoteIdentity.NodeId, which
        // is self-declared by step 1's /api/sync/identity call on THIS SAME CONNECTION and so is
        // fully controlled by a malicious/compromised peer (or a LAN MITM; plain-HTTP peers are
        // realistic given mDNS discovery). Anchoring on the self-report would let such a peer
        // declare itself to be whatever third node C it likes, relay a genuine challenge fetched
        // live from C (whose ServerNodeId then "matches" what it just told us), and walk away
        // with a signature bound to C that it can redeem there — the exact relay attack the
        // binding exists to stop, moved one level up.
        if (expectedPeerNodeId != remoteIdentity.NodeId)
        {
            // Fail fast, before ever touching the network for a challenge: the peer at this
            // address claims to be someone OTHER than the whitelist entry we dialed. This alone
            // isn't what stops the relay attack (a peer could report a self-consistent identity
            // here while still relaying a mismatched challenge from elsewhere — that's what
            // PeerAuthenticator's own check, driven by the same anchor, actually stops) but it
            // gives a far clearer diagnosis for the mundane case — a stale/wrong ApiAddress in
            // our own whitelist — than a "challenge audience mismatch" thrown from deep inside
            // the auth handshake.
            // Typed, and without the address: the message reaches the status pages and logs, which keep addresses (and anything that could ride in one) out.
            throw new PeerIdentityMismatchException(expectedPeerNodeId, remoteIdentity.NodeId);
        }

        // The node id is only what the peer says about itself; the network knows a node by its key. Same id and another key is not this node (BMB-307).
        var onRecord = whitelistRepo is null ? null : await whitelistRepo.GetByNodeIdAsync(expectedPeerNodeId);
        if (onRecord is { Ed25519PublicKey.Length: 32 }
            // A peer that re-keyed answers with its new key and the chain that leads to it (release 2.12, plan WS-D D4): this node goes on and
            // learns the re-key from the pull (the whitelist row is moved by the node_key_rotated event, never by this answer).
            && !PeerKey.MatchesOrFollows(expectedPeerNodeId, onRecord.Ed25519PublicKey, remoteIdentity))
            throw new PeerKeyMismatchException(expectedPeerNodeId);

        // Below protocol 3 a peer would accept a blind node's events and seal the DEK for it
        // (SyncProtocolVersion.MinPeer). It must not learn of one from us, and anything we pulled
        // from it could have come from one — so nothing moves either way until it upgrades. It
        // refuses our token request anyway; checking first keeps the log clear about why.
        // After this node applied the metadata activation (spec 5.6) the bar is protocol 4, or 3 with the envelope
        // capability: a 2.5 peer is cut off both ways, a 2.6 one that has not applied the activation yet still syncs.
        var compatible = protocolPolicy?.IsCompatiblePeer(remoteIdentity.ProtocolVersion, remoteIdentity.Capabilities)
                         ?? SyncProtocolVersion.IsCompatiblePeer(remoteIdentity.ProtocolVersion);
        if (!compatible)
        {
            // Not "nothing to do": the session did not happen, and every caller has to say so (the phone's heartbeat, "Sync now", the status page).
            // The scheduler writes the one line per streak; the peer is asked again with a growing pause.
            logger.LogDebug("Remote node {NodeId} is on protocol {Remote}, which this node no longer syncs with.", remoteIdentity.NodeId, remoteIdentity.ProtocolVersion);
            throw new PeerIncompatibleException(remoteIdentity.ProtocolVersion);
        }

        // The key on record lets a peer's signed "this device was revoked" refusal be told from a plain 401 (ThisDeviceRevokedException).
        var token = await AuthenticateAsync(http, remoteApiBase, identity, expectedPeerNodeId, ct, onRecord?.Ed25519PublicKey);

        return (identity, remoteIdentity, token);
    }

    /// <summary>
    /// One event of a peer's log, asked for by its id, with the blobs it names fetched into the store; null when that log does
    /// not hold it (it never had it, compacted it away, or is of a version without this route). For a change this node gave up
    /// on. The event is not applied here.
    /// </summary>
    public async Task<SyncEvent?> FetchEventAsync(
        HttpClient http, string remoteApiBase, Guid expectedPeerNodeId, Guid eventId, CancellationToken ct = default)
    {
        remoteApiBase = remoteApiBase.TrimEnd('/');
        using var session = await EventWriteGate.SyncSessions.EnterAdmissionAsync(ct);
        var (_, _, token) = await OpenSessionAsync(http, remoteApiBase, expectedPeerNodeId, ct);

        using var req = new HttpRequestMessage(HttpMethod.Get, $"{remoteApiBase}/api/sync/events/{eventId:D}");
        req.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", token);
        using var resp = await http.SendAsync(req, ct);
        if (resp.StatusCode == System.Net.HttpStatusCode.NotFound) return null;
        PeerPausedException.ThrowIfPaused(resp);
        resp.EnsureSuccessStatusCode();
        var evt = await resp.Content.ReadFromJsonAsync<SyncEvent>(JsonOpts, ct);
        if (evt is null || evt.EventId != eventId) return null;
        await BlobTransport.FetchForAsync(http, remoteApiBase, token, [evt], blobRepo, logger, ct);
        return evt;
    }

    /// <summary>
    /// Synchronizes with a remote node. Returns the number of new events applied locally.
    /// </summary>
    /// <param name="expectedPeerNodeId">
    /// The whitelist entry's NodeId for the peer being dialed — the audience anchor for the
    /// challenge-relay protection. It is a required parameter rather than something resolved in
    /// here precisely because it must come from a source the peer does not control: every caller
    /// (SyncScheduler, and the mobile InitialSyncPage/SyncWorker/SyncStatusService) is already
    /// iterating tbl_whitelist rows and has it in hand. Do not resolve it by matching
    /// remoteApiBase against tbl_whitelist.api_address: an address in a different shape resolves
    /// to "nothing pinned", the only safe answer to which is refusing, so a string mismatch would
    /// become a sync outage. Passing the id explicitly keeps string comparison out of the trust path.
    /// </param>
    public async Task<int> SyncWithAsync(
        HttpClient http, string remoteApiBase, Guid expectedPeerNodeId, CancellationToken ct = default)
    {
        // Defensive: every request below is built as $"{remoteApiBase}/api/sync/...", so a base
        // that ends in a slash produces a double slash and a 404 from ASP.NET routing. Addresses
        // are normalized on ingest (JoinEndpoints, WhitelistEndpoints), but a row predating that,
        // or a caller assembling an address by hand, would otherwise wedge sync with this peer.
        remoteApiBase = remoteApiBase.TrimEnd('/');

        // Belt-and-suspenders for stuck restores: in addition to the unlock-time sweep in
        // SessionService, retry stuck restore events at the start of every sync cycle.
        // Catches the case where the user stays unlocked but a transient failure (network,
        // disk) left a restore in Pending/Downloading. Cheap — no-op if nothing stuck.
        // Not awaited: a restore waits for the sync cycle and its sessions to end, this one included.
        if (restoreRetrier != null)
        {
            using (ExecutionContext.SuppressFlow())
                _ = Task.Run(async () =>
                {
                    try { await restoreRetrier.RetryPendingRestoresAsync(); }
                    catch (Exception ex) { logger.LogWarning(ex, "Pre-sync restore retry sweep failed"); }
                });
        }

        // A key rotation and the other operations that rewrite the bank do not run across a session (ExclusiveVault).
        using var session = await EventWriteGate.SyncSessions.EnterAdmissionAsync(ct);

        var (identity, remoteIdentity, token) = await OpenSessionAsync(http, remoteApiBase, expectedPeerNodeId, ct);

        // The identity was read on this connection and the challenge proved who answers it (spec 5.2): what it advertises
        // is an observation of this peer, for the readiness report of the activation. A 2.5 peer advertises nothing.
        if (whitelistRepo is not null)
        {
            try
            {
                await whitelistRepo.RecordCapabilitiesAsync(remoteIdentity.NodeId,
                    remoteIdentity.Capabilities ?? [], remoteIdentity.AppVersion, DateTime.UtcNow);
            }
            catch (Exception ex) { logger.LogWarning(ex, "Could not record what {NodeId} advertises", remoteIdentity.NodeId); }
        }

        // The challenge proved who answers: what it says it runs on (a Mac, a Linux server, a container) is for the network map.
        contacts?.NotePlatform(remoteIdentity.NodeId, Metadata.NodePlatform.Normalize(remoteIdentity.Platform), remoteIdentity.InContainer);

        int appliedCount = 0;

        var shouldPull = protocolPolicy?.ShouldPullFrom(remoteIdentity.ProtocolVersion)
                         ?? remoteIdentity.ProtocolVersion <= SyncProtocolVersion.Current;
        if (!shouldPull)
        {
            logger.LogWarning("Remote node {NodeId} has a newer protocol version ({RemoteVersion}). Skipping pull-and-apply.",
                remoteIdentity.NodeId, remoteIdentity.ProtocolVersion);
            peerNewerProtocolState.HasNewerProtocol = true;

            // Still tell the peer where we stand. Its compaction refuses to run while any active
            // peer looks far behind, and "far behind" is judged from the position we last
            // reported — a node that stops reporting because it cannot apply newer events would
            // otherwise freeze the peer's event log at its old cursor for as long as it stays on
            // the old protocol. (Protocol-1 builds do not report here, so they still freeze a
            // protocol-2 server's log; nothing on this side can fix that.)
            var stale = await syncPositionRepo.GetAsync(remoteIdentity.NodeId);
            await ReportPositionAsync(http, remoteApiBase, token, stale?.LastSequenceNum ?? 0, ct);
        }
        else
        {
            peerNewerProtocolState.HasNewerProtocol = false;

            // 3. Pull: download new events from the remote node
            var position = await syncPositionRepo.GetAsync(remoteIdentity.NodeId);
            var afterSeq = position?.LastSequenceNum ?? 0;

            List<SyncEvent> remoteEvents;
            try
            {
                remoteEvents = await PullEventsAsync(http, remoteApiBase, token, afterSeq, ct);
            }
            catch (SnapshotRequiredException ex) when (position is null or { Inherited: true } && !BlindNodeId.IsBlind(remoteIdentity.NodeId))
            {
                // A full peer this node has never pulled from, compacted: see AdoptFullPeerCheckpointAsync. A blind peer
                // has its own rule (SyncWithPeerAsync), and a cursor that exists never gets here.
                if (await AdoptFullPeerCheckpointAsync(ex, remoteIdentity.NodeId) is not { } adopted) throw;
                afterSeq = adopted;
                remoteEvents = await PullEventsAsync(http, remoteApiBase, token, afterSeq, ct);
            }
            logger.LogDebug("Received {Count} events from {NodeId}", remoteEvents.Count, remoteIdentity.NodeId);

            // What the page writes is put on disk once, before the cursor moves over it and the peer is told (batch.Persist).
            using var batch = eventApplier.BeginReceiveBatch();

            // Protocol 2: events name their ciphertext by hash. Fetch every blob this page needs
            // that we do not already hold BEFORE applying anything, so EventApplier never touches
            // the network — a blob still missing after this step fails its event with
            // BlobMissingException and goes through the ordinary retry/quarantine path below.
            using (ReceiveBatch.Defer())
                await BlobTransport.FetchForAsync(http, remoteApiBase, token, remoteEvents, blobRepo, logger, ct);

            long lastApplied = afterSeq;
            int droppedCount = 0;
            int ownCount = 0;
            int heldCount = 0;
            foreach (var evt in remoteEvents)
            {
                // Our own event, come back to us. A blind node that was reseeded replays the tail
                // it had received onto the package and re-logs it under the new database's sequences,
                // and we pull that back. While the event is still in our own log the applier's
                // "already applied" shortcut catches it — after a compaction it is not, so it reaches
                // the whitelist lookup, where we are not a peer of ourselves, and is quarantined as
                // deferred. A quarantine row is not cosmetic: the state anchor publishes nothing while
                // one exists, so anchors stop for good.
                //
                // Skipped only when it is PROVEN ours: the node id rides
                // on the wire and is not covered by the signature, so "it says our id" is worth
                // nothing on its own. A peer that fabricates an event with our id — and a sequence
                // past the end of what we hold — would otherwise make us walk past the real events
                // behind it, cursor and all, and on a blind node past the blind-authorship invariant
                // too. An unproven one goes through the ordinary apply, where the invariants, the
                // whitelist and the signature run, and the cursor moves only as far as that allows.
                if (evt.NodeId == identity.NodeId && await IsProvenOwnAsync(evt, identity))
                {
                    lastApplied = evt.SequenceNum;
                    ownCount++;
                    continue;
                }

                try
                {
                    // Who delivered it and where it sits in that peer's log: stored with the row (step-a-spec 6.1).
                    var result = await eventApplier.ApplyAsync(evt,
                        new Metadata.ApplyContext(ReceivedFrom: remoteIdentity.NodeId, ReceivedSeq: evt.SequenceNum));
                    if (result == EventApplyResult.Held)
                    {
                        // Stored durably and applied after unlock (spec 6.2): received, so the cursor moves over it.
                        lastApplied = evt.SequenceNum;
                        heldCount++;
                    }
                    else if (result == EventApplyResult.SilentlyDropped)
                    {
                        // Permanently dropped — advance cursor so we don't re-fetch this event next cycle.
                        // Replay shield and hard-delete gate are monotone (only get raised, not lowered;
                        // shield is auto-cleared by next RESTORE_NETWORK or manual admin action — neither
                        // makes us "want to retry" the dropped event).
                        lastApplied = evt.SequenceNum;
                        droppedCount++;
                    }
                    else
                    {
                        lastApplied = evt.SequenceNum;
                        appliedCount++;
                    }
                    // Applied cleanly (this cycle, possibly after earlier transient failures) —
                    // forget any failure streak SyncEventQuarantine was tracking for it.
                    await SyncEventQuarantine.ClearFailureAsync(quarantineRepo, evt.EventId);
                }
                catch (Exception ex)
                {
                    // A genuinely broken event (bad signature, whitelist ordering, any other
                    // permanent failure) must not stop the WHOLE page every cycle forever: the
                    // cursor would never move past it. Once the SAME event has exhausted its
                    // budget (SyncEventQuarantine.IsQuarantined — a handful of attempts for a
                    // permanent failure, hours for a deferred one: originator not yet whitelisted,
                    // blob not yet transported, DEK rotation predecessor not yet applied — see
                    // SyncFailureClassifier), treat it as skipped: advance past it and keep going.
                    // A failure still within its budget stops here and is retried from this
                    // position next cycle.
                    var quarantined = await SyncEventQuarantine.RecordFailureAsync(quarantineRepo, evt.EventId, evt.EventType, evt.NodeId, ex);
                    if (quarantined)
                    {
                        logger.LogError(ex,
                            "QUARANTINED event {Seq} ({EventId}, {Type}) — exhausted its retry budget, " +
                            "skipping permanently. See GET /api/sync/quarantine.",
                            evt.SequenceNum, evt.EventId, evt.EventType);
                        lastApplied = evt.SequenceNum;
                        droppedCount++;
                        continue;
                    }

                    logger.LogError(ex, "Failed to apply event {Seq} from remote, stopping sync. Will retry from this position.", evt.SequenceNum);
                    break;
                }
            }

            // Recorded on every successful pull, empty page included: the row's timestamp is what
            // "this node has caught up with this peer" is judged by — the state anchor publishes only
            // when every peer it pulls from was pulled from within StateAnchorScheduler.FreshPull —
            // and in a quiet network nothing ever moves the sequence number, so a row only written
            // when events arrive ages out and no anchor is published again. The sequence number still
            // only moves when something was applied (or skipped): an empty pull says nothing new.
            batch.Persist();
            await syncPositionRepo.UpsertAsync(new SyncPosition
            {
                RemoteNodeId = remoteIdentity.NodeId,
                LastSequenceNum = lastApplied,
                UpdatedAt = DateTime.UtcNow
            });
            batch.Dispose(); // what follows is not part of the page
            if (remoteEvents.Count > 0)
                logger.LogInformation("Pull: applied {Applied}, held {Held}, dropped {Dropped}, own {Own}. Position: {Seq}",
                    appliedCount, heldCount, droppedCount, ownCount, lastApplied);

            // Always report our current position back to the remote — even when we're fully caught up
            // and there were no new events. Otherwise the remote never learns our position and shows
            // "Waiting for first sync — Never" forever, and compaction thinks we have no active peers.
            await ReportPositionAsync(http, remoteApiBase, token, lastApplied, ct);
            await FetchRequestedEnvelopesAsync(http, remoteApiBase, token, expectedPeerNodeId, ct);
        }

        // 4. Push: relay all events to the remote node (excluding its own events)
        //
        // Pushed HTTP requests are bounded by cumulative payload SIZE
        // (SplitIntoByteBoundedBatches), not just event count — a fixed 500-event batch can
        // embed a single ~20MB media_create event (~27MB once base64-encoded), and JsonContent
        // sends a chunked body with no Content-Length, so a server-side Content-Length guard
        // cannot be relied on to catch it. PushChunkWithSplitAsync is the safety net if a chunk is still
        // rejected as too large despite the size-aware split (e.g. a config mismatch between this
        // node's MediaService size limit and the peer's per-request cap): it halves and retries
        // rather than resending the same request forever, quarantining a single event that's still
        // too large alone (see SyncEventQuarantine and GET /api/sync/quarantine).
        const int PushFetchSize = 500;
        const long PushBatchByteTarget = 8 * 1024 * 1024;

        var pushPosition = await pushPositionRepo.GetAsync(remoteIdentity.NodeId);
        long pushAfter = pushPosition?.LastPushedSeq ?? 0;
        // Withheld is not dropped (docs/design/lan-peer-sync.md 18): those events were never sent, the peer dropped nothing. Counted apart, and still a
        // reason to save the push position (the cursor moved over them).
        int totalApplied = 0, totalSkipped = 0, totalDropped = 0, totalWithheld = 0;
        long localMaxSeq = await eventLogRepo.GetMaxSequenceAsync();

        // Gap detector (plan 5.1): relaying "everything after pushAfter" would start at the oldest
        // event still here, above the compaction point, and the peer would never see what lay in
        // between. A peer that also pulls from us gets a 410 for that; a peer we only ever push to
        // — a blind node — would not notice at all.
        //
        // Only for a peer we have pushed to before. With no record at all we do not know what it
        // holds — it may have been seeded or joined from another node's snapshot — and pushing
        // what we have is what it always got.
        if (pushPosition != null
            && await eventLogRepo.GetLastCompactionCpAsync() is { } lastCompactionCp && pushAfter < lastCompactionCp)
            throw new PushGapException(remoteApiBase, remoteIdentity.NodeId, pushAfter, lastCompactionCp, localMaxSeq);

        // Protocol-1..3 content after activation (spec 5.7): a blind peer gets content only sealed or inside a baseline,
        // historic rows included. Such rows are left out of what is sent and the cursor moves over them as if accepted;
        // the next baseline carries what they changed.
        var withholdClearContent = BlindNodeId.IsBlind(remoteIdentity.NodeId) && protocolPolicy is { SealsMetadata: true };
        // A peer that does not advertise peer-endpoints-v1 (a 2.7.5 node) never gets a node_endpoints event: a locked, encrypted 2.7.5 node refuses an
        // unknown type in its relay inbox, and every later push would stall behind it (docs/design/lan-peer-sync.md 8, 12). The cursor moves over it.
        var peerCapabilities = remoteIdentity.Capabilities ?? [];
        // A peer that does not see this node as a superadmin refuses its whitelist changes: sent, each one would hold the queue for hours
        // before it is given up on (BMB-172).
        var refused = connections is not null && await OwnAdminRights.IsRefusedByAsync(connections, remoteIdentity.NodeId);
        bool Withheld(SyncEvent e) =>
            (withholdClearContent && Metadata.EventClasses.IsClearContent(e.ProtocolVersion, e.EventType))
            || Metadata.MetadataCapabilities.IsWithheldFrom(e.EventType, peerCapabilities)
            || (refused && e.NodeId == identity.NodeId && OwnAdminRights.IsWhitelistChange(e.EventType));

        logger.LogInformation("Push to {Remote}: localMaxSeq={MaxSeq}, pushAfter={After}", remoteIdentity.NodeId, localMaxSeq, pushAfter);
        // True when the loop ran out of events to send (not when it stopped on a stall): everything after the cursor
        // that is still in the log is then what the peer wrote itself (BMB-315).
        var drained = false;
        while (true)
        {
            // PushFetchSize bounds how many candidate rows we pull from the local event log in one
            // page (unrelated to request size — this is just how many rows we consider before
            // deciding whether there's more to fetch after this page).
            var page = await eventLogRepo.GetEventsToRelayAsync(remoteIdentity.NodeId, pushAfter, PushFetchSize);
            logger.LogInformation("Push page to {Remote}: {Count} events", remoteIdentity.NodeId, page.Count);
            if (page.Count == 0) { drained = true; break; }

            var sendable = page.Where(e => !Withheld(e)).ToList();
            var withheld = page.Count - sendable.Count;

            bool stalled = false;
            foreach (var chunk in SplitIntoByteBoundedBatches(sendable, PushBatchByteTarget))
            {
                // Blobs first, then the events that reference them — the receiver applies events
                // as they arrive and cannot call back for bytes it lacks (it is usually behind
                // NAT). Idempotent, so a chunk retried next cycle just re-checks and re-ships
                // whatever the peer still reports missing.
                await BlobTransport.ShipForAsync(http, remoteApiBase, token, chunk, blobRepo, logger, ct);

                var (applied, skipped, dropped, lastAppliedSeq, outcomes) =
                    await PushChunkWithSplitAsync(http, remoteApiBase, token, chunk, ct);
                totalApplied += applied;
                totalSkipped += skipped;
                totalDropped += dropped;

                if (outcomes is not null)
                {
                    // Per event: the cursor passes over what the peer took or has given up on, and stops at the first
                    // event it wants again (or says nothing about).
                    var final = outcomes.Where(o => PushOutcomes.IsFinal(o.Outcome)).Select(o => o.EventId).ToHashSet();
                    var rejected = outcomes.Count(o => o.Outcome == PushOutcomes.Rejected);
                    if (rejected > 0)
                        logger.LogWarning("{Remote} has given up on {Count} pushed event(s); they are in its sync quarantine and are not sent again.",
                            remoteIdentity.NodeId, rejected);
                    foreach (var sent in chunk)
                    {
                        if (!final.Contains(sent.EventId)) break;
                        pushAfter = sent.SequenceNum;
                    }
                    if (chunk.All(sent => final.Contains(sent.EventId))) continue;
                    logger.LogWarning("Push to {Remote}: it wants {Count} event(s) again later; leaving the cursor at {After}",
                        remoteIdentity.NodeId, chunk.Count(sent => !final.Contains(sent.EventId)), pushAfter);
                    stalled = true;
                    break;
                }

                // A peer that does not say what became of each event (an older version, or a closed node's relay):
                // advance the cursor only as far as the remote actually applied. If the remote
                // skipped event N (signature, schema, replay shield, etc.) and applied N+1,
                // advancing to the chunk end (`chunk[^1].SequenceNum`) would jump past N
                // permanently — the remote would never see it again.
                //
                // Three cases:
                //   1. New server → LastAppliedSequence is the end of its contiguous accepted
                //      prefix. Skipped events stay in our outbox until either they get applied on
                //      the remote or admin intervenes.
                //   2. New server, Applied == 0 and Dropped == 0 → LastAppliedSequence is null AND nothing landed.
                //      Don't advance; break to surface the stall via /api/sync/status.
                //   3. Older server (LastAppliedSequence absent in JSON, deserializes to null) but
                //      Applied > 0 → no per-event detail available; treat "got something, no
                //      detail" as "advance to end of chunk", matching that server's semantics.
                if (applied == 0 && dropped == 0)
                {
                    // 0 applied AND 0 dropped — all skipped (permanent failures). Advancing
                    // would lose events. Break to surface the stall via /api/sync/status.
                    logger.LogWarning(
                        "Push to {Remote}: 0/{Total} events applied (skipped={Skipped}) in this chunk; leaving cursor at {After}",
                        remoteIdentity.NodeId, chunk.Count, skipped, pushAfter);
                    stalled = true;
                    break;
                }
                if (skipped > 0 && !lastAppliedSeq.HasValue)
                {
                    // A current server reports null when the first item was skipped, even if it
                    // later accepted items in this batch. Do not mistake that for the old-server
                    // fallback below: advancing to the chunk end would lose that first event.
                    logger.LogWarning(
                        "Push to {Remote}: the accepted prefix is empty (skipped={Skipped}); leaving cursor at {After}",
                        remoteIdentity.NodeId, skipped, pushAfter);
                    stalled = true;
                    break;
                }
                if (lastAppliedSeq.HasValue)
                {
                    if (lastAppliedSeq.Value > pushAfter)
                        pushAfter = lastAppliedSeq.Value;
                    if (applied + dropped < chunk.Count) { stalled = true; break; } // some skipped — stop, re-push next cycle
                }
                else
                {
                    // Older server: no per-event detail (case 3). Advance to the end of the chunk.
                    // An older peer which sends the historical, non-contiguous value cannot be
                    // recognized per event on protocol 3, so its reported position must still be
                    // trusted. Upgrading that peer is required to close that legacy limitation.
                    pushAfter = chunk[^1].SequenceNum;
                }
            }
            if (stalled) break;

            if (withheld > 0)
            {
                // Everything sendable in the page was accepted: the withheld rows, trailing ones included, are passed over.
                pushAfter = Math.Max(pushAfter, page[^1].SequenceNum);
                totalWithheld += withheld;
            }

            if (page.Count < PushFetchSize) { drained = true; break; }
        }

        if (totalApplied + totalDropped + totalWithheld > 0)
        {
            await pushPositionRepo.UpsertAsync(new SyncPushPosition
            {
                RemoteNodeId = remoteIdentity.NodeId,
                LastPushedSeq = pushAfter,
                PushedAt = DateTime.UtcNow
            });
            if (totalWithheld > 0)
                logger.LogInformation(
                    "Push: applied {Applied}, dropped {Dropped}, withheld {Withheld} ({Why}), skipped {Skipped} on {NodeId}",
                    totalApplied, totalDropped, totalWithheld, WithheldReason(withholdClearContent), totalSkipped, remoteIdentity.NodeId);
            else
                logger.LogInformation("Push: applied {Applied}, dropped {Dropped}, skipped {Skipped} on {NodeId}",
                    totalApplied, totalDropped, totalSkipped, remoteIdentity.NodeId);
        }
        LastPush = new PushCounts(totalApplied, totalDropped, totalWithheld, totalSkipped);

        // BMB-315: what a push sends is "everything but what the peer wrote itself". When all that is left after the cursor is the
        // peer's own events (the page is empty), the cursor used to stay where it was for ever: the delivery status counted the
        // peer's own events as "not delivered" (a progress bar that never filled), and after a compaction a cursor below its
        // point looked like a gap. The loop ran dry, so nothing is owed to the peer up to the head we read before it: move the
        // cursor there. Only for a peer that has a row (the gap check above is the same), and without touching "last delivery".
        if (drained && pushPosition != null && pushAfter < localMaxSeq)
            await pushPositionRepo.AdvanceCursorAsync(remoteIdentity.NodeId, localMaxSeq);

        // What this peer sees of the others, every few minutes: "not on this network, reachable through it" for the peers this node cannot call itself.
        if (reachability is not null && reachability.ShouldAskStanding(remoteIdentity.NodeId, DateTime.UtcNow))
            await AskStandingAsync(http, remoteApiBase, token, remoteIdentity, identity.NodeId, ct);

        return appliedCount;
    }

    /// <summary>The counters of the last push this client made (a test reads them).</summary>
    public PushCounts? LastPush { get; private set; }

    /// <summary>What one push did: applied and dropped by the peer, withheld by this node (never sent), skipped (stays for the next cycle).</summary>
    public sealed record PushCounts(int Applied, int Dropped, int Withheld, int Skipped);

    private static string WithheldReason(bool clearContentForBlind) => clearContentForBlind
        ? "clear content for a blind node, carried by the baseline, and events the peer's version does not take"
        : "events the peer's version does not take";

    private async Task AskStandingAsync(HttpClient http, string baseUrl, string token, RemoteIdentity remote, Guid self, CancellationToken ct)
    {
        try
        {
            using var bound = CancellationTokenSource.CreateLinkedTokenSource(ct);
            bound.CancelAfter(TimeSpan.FromSeconds(10));
            using var req = new HttpRequestMessage(HttpMethod.Get, $"{baseUrl}/api/sync/my-standing");
            req.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", token);
            using var resp = await http.SendAsync(req, bound.Token);
            if (!resp.IsSuccessStatusCode) return;
            if (resp.Content.Headers.ContentLength is > 1024 * 1024) return;
            var standing = await resp.Content.ReadFromJsonAsync<MyStanding>(JsonOpts, bound.Token);
            if (standing is not null && standing.ResponderNodeId == remote.NodeId)
            {
                reachability!.NoteStanding(remote.NodeId, remote.DisplayName, standing, self, DateTime.UtcNow);
                if (connections is not null) await OwnAdminRights.NoteAsync(connections, remote.NodeId, standing.CallerIsSuperadmin);
                await FillMissingTlsKeysAsync(remote.NodeId, standing, self);
            }
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or OperationCanceledException or NotSupportedException
            or System.Data.Common.DbException)
        {
            // Evidence, not a duty: a peer that does not answer it, or a database too busy to note it, leaves things as they were.
            logger.LogDebug("my-standing of {NodeId} could not be read ({Type})", remote.NodeId, ex.GetType().Name);
        }
    }

    /// <summary>
    /// What the answer says about how the responder reaches its peers, for a peer this device holds no TLS key for (<see cref="PeerTlsBackfill"/>).
    /// The id is the one the session was verified against (the answer's own was only compared with it above). A failure to write must not fail
    /// a session that went through: the key is asked for again after the next standing.
    /// </summary>
    private async Task FillMissingTlsKeysAsync(Guid verifiedResponder, MyStanding standing, Guid self)
    {
        if (tlsBackfill is null) return;
        try { await tlsBackfill.FillAsync(verifiedResponder, standing, self); }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Could not take the TLS keys {ResponderId} reports for its peers", verifiedResponder);
        }
    }

    // BMB-307: an address that answers 404 (or with a page that is not an identity) has no sync server behind it; that is said as such
    // (NoSyncServerException), not as a bare "404" a person cannot place, and never as a cycle that ended well.
    private static Task<RemoteIdentity> GetRemoteIdentityAsync(HttpClient http, string baseUrl, CancellationToken ct)
        => SyncAddress.ReadIdentityAsync(http, baseUrl, ct);

    // Delegates to the shared PeerAuthenticator helper — same flow, single source of truth,
    // also used by the reachability self-test (POST /api/sync/probe) endpoint.
    private Task<string> AuthenticateAsync(
        HttpClient http, string baseUrl, NodeIdentity identity, Guid expectedServerNodeId, CancellationToken ct, byte[]? expectedServerPublicKey = null)
        => AuthenticateWithChainAsync(http, baseUrl, identity, expectedServerNodeId, ct, expectedServerPublicKey);

    private async Task<string> AuthenticateWithChainAsync(
        HttpClient http, string baseUrl, NodeIdentity identity, Guid expectedServerNodeId, CancellationToken ct, byte[]? expectedServerPublicKey = null)
    {
        // This node's key transition chain rides along (release 2.12, plan WS-D D4), so that a peer which has not applied its re-key yet still
        // lets it in, and then learns the re-key from the push.
        var chain = (await eventApplier.OwnKeyChainAsync(identity.NodeId)).Select(NodeKeyLinkDto.Of).ToList();
        return await PeerAuthenticator.AuthenticateAsync(authSigner, http, baseUrl, identity, expectedServerNodeId, ct, protocolPolicy?.Declared, chain,
            expectedServerPublicKey);
    }

    private static async Task<List<SyncEvent>> PullEventsAsync(
        HttpClient http, string baseUrl, string token, long afterSequence, CancellationToken ct)
    {
        using var req = new HttpRequestMessage(HttpMethod.Get,
            $"{baseUrl}/api/sync/events?afterSequence={afterSequence}");
        req.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", token);

        var resp = await http.SendAsync(req, ct);
        if ((int)resp.StatusCode == 410)
        {
            var body = await resp.Content.ReadAsStringAsync(ct);
            long lastCp = 0, headSeq = 0;
            string? code = null;
            var headReported = false;
            // The peer's own "message" is never taken over: it would travel through the exception to every screen and log. The code and the numbers are read
            // strictly below; the sentence is this node's.
            const string msg = "Your position is older than remote retained history.";
            try
            {
                using var doc = JsonDocument.Parse(body);
                var root = doc.RootElement;
                if (root.ValueKind == JsonValueKind.Object)
                {
                    // A member of another type is treated as absent, never as a number: the values decide what a
                    // full node may adopt from a blind peer (SyncWithPeerAsync), so they are read strictly.
                    if (root.TryGetProperty("error", out var err) && err.ValueKind == JsonValueKind.String) code = err.GetString();
                    if (root.TryGetProperty("last_compaction_cp", out var cp) && cp.ValueKind == JsonValueKind.Number && cp.TryGetInt64(out var c)) lastCp = c;
                    if (root.TryGetProperty("current_head_seq", out var head) && head.ValueKind == JsonValueKind.Number && head.TryGetInt64(out var h))
                    {
                        headSeq = h;
                        headReported = true;
                    }
                }
            }
            catch (JsonException) { }
            throw new SnapshotRequiredException(baseUrl, lastCp, headSeq, msg, code, headReported);
        }
        PeerPausedException.ThrowIfPaused(resp);
        resp.EnsureSuccessStatusCode();
        return await resp.Content.ReadFromJsonAsync<List<SyncEvent>>(JsonOpts, ct)
            ?? [];
    }

    /// <summary>
    /// Whether an event claiming to come from this node really is one of ours: it is already in our
    /// own log, or it carries a signature that verifies under our own public key. The signature covers
    /// the event id, node id, lamport time, type, entity, payload, protocol version and creation time
    /// (<see cref="EventSignature.BuildPayload"/>), so it cannot be produced without our private key —
    /// which is what makes skipping such an event safe rather than merely convenient. Everything else
    /// — including an event that names us but carries a signature we cannot check — is left to
    /// <see cref="EventApplier"/>, whose answer for an unverifiable one is the ordinary refusal.
    ///
    /// <para>The signature is also what covers the compacted case: an event we authored, whose row a
    /// compaction has since removed, is no longer in our log but is still ours beyond doubt.</para>
    /// </summary>
    /// <summary>
    /// Plan WS-D D4: a rotation this node could not open because its envelope was made for this node's previous identity key asks the node that
    /// rotated for a fresh one. Best effort; the retried rotation opens what was fetched.
    /// </summary>
    private async Task FetchRequestedEnvelopesAsync(HttpClient http, string remoteApiBase, string token, Guid peer, CancellationToken ct)
    {
        try
        {
            foreach (var commit in await eventApplier.EnvelopeRequestsFromAsync(peer))
            {
                using var req = new HttpRequestMessage(HttpMethod.Post, $"{remoteApiBase}/api/sync/dek-envelope/{commit:D}");
                req.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", token);
                using var resp = await http.SendAsync(req, ct);
                if (!resp.IsSuccessStatusCode)
                {
                    logger.LogWarning("A fresh rotation envelope for {Commit} was not given by {Peer} ({Status})", commit, peer, (int)resp.StatusCode);
                    continue;
                }
                if (await resp.Content.ReadFromJsonAsync<DekRotation.DekEnvelopeAnswer>(ct) is { } answer)
                {
                    await eventApplier.StoreRefreshedEnvelopeAsync(commit, answer);
                    logger.LogInformation("Fetched a fresh rotation envelope for {Commit} from {Peer}; the rotation is retried", commit, peer);
                }
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning("Fetching a fresh rotation envelope from {Peer} failed ({Type})", peer, ex.GetType().Name);
        }
    }

    private async Task<bool> IsProvenOwnAsync(SyncEvent evt, NodeIdentity identity)
    {
        if (await eventLogRepo.ExistsAsync(evt.EventId)) return true;
        // Our current key, or a key we retired (plan WS-D D3): an own event signed before our re-key and echoed back is still ours.
        if (evt.NodeId != identity.NodeId || identity.Ed25519PublicKey is not { Length: > 0 }
            || !await eventApplier.IsOwnEchoAsync(evt, identity.Ed25519PublicKey))
            return false;
        // Signed with our key but not one we wrote: skipped all the same - it is never applied as ours - and marked.
        await eventApplier.NoteSignedAsThisNodeAsync(evt, identity);
        return true;
    }

    private async Task ReportPositionAsync(
        HttpClient http, string baseUrl, string token, long sequence, CancellationToken ct)
    {
        try
        {
            // What this node declares, and (spec 5.1) the capabilities and version it advertises.
            using var req = new HttpRequestMessage(HttpMethod.Post,
                $"{baseUrl}/api/sync/report-position?sequence={sequence}&protocolVersion={protocolPolicy?.Declared ?? SyncProtocolVersion.Current}" +
                $"&capabilities={Uri.EscapeDataString(string.Join(",", Metadata.MetadataCapabilities.Advertised))}" +
                $"&appVersion={Uri.EscapeDataString(Metadata.BuildVersion.Current)}");
            req.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", token);
            var resp = await http.SendAsync(req, ct);
            resp.EnsureSuccessStatusCode();
        }
        catch (Exception ex)
        {
            // Non-critical, don't fail the whole sync
            logger.LogWarning(ex, "Failed to report position to {Base}", baseUrl);
        }
    }

    private static async Task<ApplyResultDto> PushEventsAsync(
        HttpClient http, string baseUrl, string token, List<SyncEvent> events, CancellationToken ct)
    {
        using var req = new HttpRequestMessage(HttpMethod.Post, $"{baseUrl}/api/sync/events");
        req.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", token);
        // Wire hygiene: the actor fields and the transported entity id are local metadata — no
        // receiver reads them (the applier overwrites/re-derives both), so they stay here.
        req.Content = JsonContent.Create(SyncWire.Strip(events), options: JsonOpts);

        var resp = await http.SendAsync(req, ct);
        // Report 413 as data instead of throwing, so the caller (PushChunkWithSplitAsync) can
        // split and retry. Throwing would unwind the whole push loop with the cursor unchanged,
        // and the next cycle would resend the same request and 413 again, forever.
        if (resp.StatusCode == System.Net.HttpStatusCode.RequestEntityTooLarge)
            return new ApplyResultDto(0, 0, null, 0, null, TooLarge: true);
        // A blind node whose owner's limit stops it answers 503 + X-BMB-Paused: a pause with a time, not a failure (PausedPeers).
        PeerPausedException.ThrowIfPaused(resp);
        resp.EnsureSuccessStatusCode();
        return await resp.Content.ReadFromJsonAsync<ApplyResultDto>(JsonOpts, ct)
            ?? new ApplyResultDto(0, 0);
    }

    /// <summary>
    /// Pushes one chunk, splitting and retrying if the peer reports it as too large (413) — the
    /// safety net behind client-side size-bounded batching. SplitIntoByteBoundedBatches should
    /// keep an ordinary chunk well under the server's per-request cap, but a config mismatch (e.g. a
    /// future MediaService size limit raised without a matching bump to the cap enforced in
    /// SyncEndpoints.cs) must still degrade gracefully instead of resending the identical oversized
    /// request forever, which would wedge the push permanently. Halves the
    /// chunk and recurses; a single event that STILL 413s alone is quarantined: logged loudly and
    /// counted as permanently skipped rather than retried every cycle with no operator-visible
    /// signal beyond a log line.
    /// </summary>
    private async Task<(int Applied, int Skipped, int Dropped, long? LastAppliedSequence, List<SyncEventOutcome>? Outcomes)> PushChunkWithSplitAsync(
        HttpClient http, string baseUrl, string token, List<SyncEvent> chunk, CancellationToken ct)
    {
        var result = await PushEventsAsync(http, baseUrl, token, chunk, ct);
        if (!result.TooLarge)
            return (result.Applied, result.Skipped, result.Dropped, result.LastAppliedSequence, result.Outcomes);

        if (chunk.Count == 1)
        {
            var evt = chunk[0];
            logger.LogError(
                "Push: event {Seq} ({EventId}, {Type}) was rejected as too large to push even alone " +
                "({Chars} payload chars) — quarantining: skipping it permanently instead of retrying " +
                "forever. This needs operator attention (server per-request cap and actual event size " +
                "are mismatched). See GET /api/sync/quarantine.",
                evt.SequenceNum, evt.EventId, evt.EventType, evt.Payload?.Length ?? 0);
            var quarantined = await SyncEventQuarantine.RecordPermanentFailureUntilQuarantinedAsync(
                quarantineRepo, evt.EventId, evt.EventType, evt.NodeId,
                "Rejected as too large to push (413), even alone.");

            // A 413 for a one-event request cannot be resolved by retrying. It is deliberately
            // consumed immediately, even though the generic failure tracker has not yet reached
            // its retry threshold; otherwise the push cursor would remain before this event and
            // block every later event forever.
            logger.LogDebug("Push: too-large event {EventId} recorded as quarantined={Quarantined}",
                evt.EventId, quarantined);
            return (0, 0, 1, evt.SequenceNum, [new SyncEventOutcome(evt.EventId, PushOutcomes.Rejected)]);
        }

        var mid = chunk.Count / 2;
        var a = await PushChunkWithSplitAsync(http, baseUrl, token, chunk[..mid], ct);
        var b = await PushChunkWithSplitAsync(http, baseUrl, token, chunk[mid..], ct);
        // The second half can extend the prefix only after the first half accepted every item. If
        // the first half skipped an item, returning B's later position would jump the cursor over
        // that skipped item. Re-sending B is safe: EventApplier reports an existing event as
        // Applied without applying its data again.
        var firstHalfAccepted = a.Applied + a.Dropped == mid;
        return (a.Applied + b.Applied, a.Skipped + b.Skipped, a.Dropped + b.Dropped,
            firstHalfAccepted ? b.LastAppliedSequence ?? a.LastAppliedSequence : a.LastAppliedSequence,
            a.Outcomes is null || b.Outcomes is null ? null : [.. a.Outcomes, .. b.Outcomes]);
    }

    /// <summary>
    /// Splits a page of candidate events into HTTP-request-sized chunks, bounded by cumulative
    /// payload size rather than just count — a fixed event-COUNT batch can still silently
    /// exceed the server's per-request size cap (a single media_create event can carry up to ~20MB
    /// of base64 ciphertext alone) and get stuck retrying an oversized request forever. Uses
    /// SyncEvent.Payload.Length (the JSON payload string's UTF-16 char count) as a size estimate —
    /// close enough for base64-heavy content; exactness isn't the goal, just staying safely under
    /// the hard cap with margin. A single event bigger than byteTarget on its own still gets its own
    /// one-event chunk (it can't be split further) — PushChunkWithSplitAsync is the fallback if even
    /// that turns out to be too large for the peer.
    /// </summary>
    private static IEnumerable<List<SyncEvent>> SplitIntoByteBoundedBatches(List<SyncEvent> events, long byteTarget)
    {
        var current = new List<SyncEvent>();
        long currentSize = 0;
        foreach (var evt in events)
        {
            var evtSize = evt.Payload?.Length ?? 0;
            if (current.Count > 0 && currentSize + evtSize > byteTarget)
            {
                yield return current;
                current = [];
                currentSize = 0;
            }
            current.Add(evt);
            currentSize += evtSize;
        }
        if (current.Count > 0) yield return current;
    }

    // Local DTOs for remote API responses
    // LastAppliedSequence is nullable for backward compat with older servers — fall back to
    // advancing to the batch end (batch[^1]) if absent. Current servers always populate it (see
    // SyncApplyResult in BeeMemoryBank.Api.Models).
    // TooLarge is a purely local (client-side) marker for a 413 response — it never round-trips
    // through JSON (the server never returns it; PushEventsAsync constructs it directly), so it's
    // fine that ReadFromJsonAsync<ApplyResultDto> would leave it false by default on every real
    // deserialized response.
    private sealed record ApplyResultDto(int Applied, int Skipped, long? LastAppliedSequence = null, int Dropped = 0,
        List<SyncEventOutcome>? Outcomes = null, bool TooLarge = false);
}
