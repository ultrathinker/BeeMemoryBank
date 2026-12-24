using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using BeeMemoryBank.Api.Helpers;
using BeeMemoryBank.Api.Middleware;
using BeeMemoryBank.Api.Models;
using BeeMemoryBank.Api.Services;
using BeeMemoryBank.Api.Services.BlindLimits;
using BeeMemoryBank.Core.Interfaces;
using BeeMemoryBank.Core.Models;
using BeeMemoryBank.Core.Services;
using BeeMemoryBank.Crypto;
using BeeMemoryBank.Hosting.AspNetCore;
using BeeMemoryBank.Storage.Sqlite;
using Microsoft.Extensions.Logging;
using BeeMemoryBank.Sync;
using BeeMemoryBank.Sync.Metadata;

namespace BeeMemoryBank.Api.Endpoints;

/// <summary>
/// Said when a join's starting vault is about to be served (a desktop node then shows itself on the network by itself).
/// Registered by the full Api only; the blind node links SyncEndpoints without it, so there nothing is said.
/// </summary>
public delegate Task JoinCompletedNotice();

public static class SyncEndpoints
{
    /// <summary>
    /// Named <see cref="IHttpClientFactory"/> client with redirects disabled, no system proxy, and
    /// <see cref="PeerNetworkRules.IsAllowed"/> at connect time. Used by a join by a typed address
    /// (which may target a peer on a home LAN or Tailscale network).
    /// </summary>
    public const string NoRedirectClientName = "no-redirect";

    /// <summary>
    /// Named <see cref="IHttpClientFactory"/> client with redirects disabled, no system proxy, and
    /// <see cref="HostAddressPolicy.IsPublic"/> at connect time. Used by /api/sync/probe-relay,
    /// whose target URL comes from a peer and must resolve to a public address at connect time too.
    /// </summary>
    public const string ProbeRelayClientName = "probe-relay";


    // JSON options for deserializing peer-to-peer relay responses. Matches the API's global
    // ConfigureHttpJsonOptions (web defaults + JsonStringEnumConverter) so enum-typed relay
    // DTOs round-trip correctly — HttpContent.ReadFromJsonAsync uses plain web defaults by
    // default, which would choke on string-serialized enums.
    private static readonly JsonSerializerOptions PeerJsonOpts = new(JsonSerializerDefaults.Web)
    {
        Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter() }
    };

    // /api/sync/challenge is intentionally unauthenticated (a peer needs a challenge before it
    // can prove anything) and, unlike every other sync endpoint, has no Bearer-token gate to bound
    // request volume. Each call allocates a ChallengeEntry plus a CSPRNG-filled 32-byte buffer; the
    // 60s TTL bounds how long any one entry lives, but nothing else bounds the ALLOCATION
    // rate within that window. Reuses the same SlidingWindowRateLimiter the API's RateLimitMiddleware
    // and the Web layer's public-endpoint limiter use, keyed per-IP like RateLimitMiddleware — a
    // generous budget, since this endpoint is legitimately hit once per sync cycle by every peer in
    // the mesh, each from a different IP with its own independent bucket.
    //
    // Resolved from DI (registered as a singleton in Program.cs) rather than held in a `static`
    // field: a static makes the budget PROCESS-wide, so two nodes hosted in one process share it.
    // That is not just a test-harness detail — it made the integration suite intermittently 429 on
    // an unrelated test — it is the same shape as a node whose own budget can be consumed by
    // something that is not its peer. The bucket belongs to the node, so it lives in the node's
    // container.
    public sealed class SyncChallengeRateLimiter
    {
        private readonly SlidingWindowRateLimiter _limiter = new(30, TimeSpan.FromMinutes(1));

        public bool TryAcquire(string key) => _limiter.TryAcquire(key);
    }

    // Sized to comfortably fit a single legitimate event — MediaService's 20MB max file size,
    // base64-expanded (~4/3x, ~27MB), plus JSON envelope overhead for the rest of the SyncEvent's
    // fields and the enclosing array. Matches what SyncClient's own size-aware push batching
    // (SplitIntoByteBoundedBatches / PushChunkWithSplitAsync) assumes "too large" means.
    private const long PushMaxRequestBytes = 32L * 1024 * 1024;

    // Pull responses are also bounded by cumulative payload size, not just event count — see
    // the /api/sync/events GET handler below.
    private const long PullResponseByteTarget = 32L * 1024 * 1024;

    public static void MapSyncEndpoints(this WebApplication app)
    {
        // ─── Identity (no auth) ─────────────────────────────────────────────────
        app.MapGet("/api/sync/identity", async (INodeIdentityRepository nodeRepo, ISyncProtocolPolicy policy, HttpContext ctx) =>
        {
            var identity = await nodeRepo.GetAsync();
            if (identity == null) return Results.Problem("Node is not initialized.", statusCode: 503);
            // The key transition chain (plan WS-D D4): a caller that pinned an older key of this node walks it to the current one.
            var chain = ctx.RequestServices.GetService<BeeMemoryBank.Storage.Sqlite.NodeKeyHistoryStore>() is { } history
                ? (await history.ChainAsync(identity.NodeId)).Select(BeeMemoryBank.Sync.NodeKeyLinkDto.Of).ToList()
                : null;
            // The protocol this node declares (3 until it applied the metadata activation, 4 after) and what this build
            // advertises (docs/design/step-a-spec.md 5.1); older nodes ignore the two new fields.
            return Results.Ok(new SyncIdentityResponse(
                identity.NodeId,
                identity.DisplayName,
                Convert.ToBase64String(identity.Ed25519PublicKey),
                policy.Declared,
                MetadataCapabilities.Advertised,
                BuildVersion.Current,
                NodePlatform.Current,
                NodePlatform.InContainer,
                chain is { Count: > 0 } ? chain : null));
        }).WithTags("Sync");

        // ─── Sentinel (no auth — encrypted, useless without DEK) ───────────────
        app.MapGet("/api/sync/sentinel", async (INodeIdentityRepository nodeRepo, INodeRole role) =>
        {
            // A blind node has no DEK and so no sentinel of its own (plan 3.4). Said explicitly
            // rather than left to an empty column: a sentinel that arrived in its database some
            // other way must not make it look like a node on a particular key.
            if (role.IsBlind) return Results.NotFound();
            var sentinel = await nodeRepo.GetSentinelAsync();
            if (NodeSentinel.IsMissing(sentinel)) return Results.NotFound();
            return Results.Ok(new { sentinelB64 = Convert.ToBase64String(sentinel) });
        }).WithTags("Sync");

        // ─── Challenge ───────────────────────────────────────────────────────────
        app.MapPost("/api/sync/challenge", async (
            HttpContext ctx,
            SyncTokenStore store,
            SyncChallengeRateLimiter challengeLimiter,
            INodeIdentityRepository nodeRepo) =>
        {
            // Per-IP throttle — see SyncChallengeRateLimiter's doc comment. Uses the raw
            // connection IP, same as RateLimitMiddleware, not the GDPR-masked one MaskIp produces
            // for logging (that would bucket a whole /24 together and let one IP in a subnet
            // exhaust another's budget).
            var ip = ctx.Connection.RemoteIpAddress?.ToString() ?? "unknown";
            if (!challengeLimiter.TryAcquire(ip))
                return Results.StatusCode(429);

            var identity = await nodeRepo.GetAsync();
            if (identity == null) return Results.Problem("Node is not initialized.", statusCode: 503);
            var challenge = store.IssueChallenge(identity.NodeId);
            return Results.Ok(new SyncChallengeResponse(challenge, identity.NodeId));
        }).WithTags("Sync");

        // ─── Authenticate ────────────────────────────────────────────────────────
        app.MapPost("/api/sync/authenticate", async (
            SyncAuthRequest req,
            SyncTokenStore store,
            IWhitelistRepository whitelist,
            ISyncProtocolPolicy policy,
            ILoggerFactory loggerFactory,
            HttpContext httpCtx) =>
        {
            var logger = loggerFactory.CreateLogger("SyncAuthenticate");
            // Mask last octet (v4) / last 80 bits (v6) for GDPR-friendly logging — enough
            // signal to spot abuse patterns (per-/24 subnet, per-/48 prefix), insufficient
            // for identifying an individual host without correlating with other data.
            var remoteIp = MaskIp(httpCtx.Connection.RemoteIpAddress);

            // ConsumeChallenge hands back the NodeId THIS node stamped into the challenge when it
            // issued it (IssueChallenge(identity.NodeId) below) — our own real identity at that
            // moment, from server-side state, not anything the caller supplies. This is the audience
            // anchor for the M6 verification below: a signature is only accepted here if it was made
            // FOR THIS NODE, regardless of what req.NodeId or anything else in the request claims.
            if (!store.ConsumeChallenge(req.ChallengeB64, out var serverNodeId))
            {
                logger.LogWarning("Auth 401 from {Ip} for {NodeId}: challenge not found or expired", remoteIp, req.NodeId);
                return Results.Unauthorized();
            }

            var entry = await whitelist.GetByNodeIdAsync(req.NodeId);
            if (entry == null || entry.Status != "A")
            {
                logger.LogWarning("Auth 401 from {Ip} for {NodeId}: whitelist entry={HasEntry} status={Status}",
                    remoteIp, req.NodeId, entry != null, entry?.Status);
                // A revoked device that proves it is itself is told so, signed (2.12): it then says one calm sentence instead of a sync error.
                if (entry is null && await whitelist.GetByNodeIdAsync(req.NodeId, includeDeleted: true) is { Status: "R" } revokedRow
                    && await RevokedRefusalAsync(revokedRow, req, serverNodeId, httpCtx.RequestServices, logger) is { } revoked)
                    return revoked;
                return Results.Unauthorized();
            }

            byte[] challengeBytes;
            byte[] signature;
            try
            {
                challengeBytes = Convert.FromBase64String(req.ChallengeB64);
                signature = Convert.FromBase64String(req.SignatureB64);
            }
            catch
            {
                return Results.BadRequest("Invalid base64 format.");
            }

            // Domain-separated Ed25519 signature, bound to OUR OWN NodeId (serverNodeId,
            // above) as well as the challenge bytes. Without the NodeId binding, the signed payload is just
            // "BMB-CHALLENGE-V1\0" + challenge with no audience binding at all — a malicious peer
            // (or a LAN MITM; plain-HTTP peers are realistic given mDNS discovery) that a victim
            // node authenticates TO could fetch a challenge from some unrelated third node C and
            // hand it to the victim as its own. The victim would sign it not knowing any better, and
            // whoever relayed it could redeem that signature AS THE VICTIM on C — full event-log
            // pull and join-snapshot access, on a node the victim never intended to talk to. Binding
            // our real NodeId into what's verified means a signature only verifies at the node it
            // was actually made for.
            //
            // An UNBOUND V1 signature must never be honoured here, even as an interop fallback:
            // that acceptance is exactly what would make the relay attack redeemable — an attacker
            // only has to get SOME node to produce an unbound signature over a challenge fetched
            // from here, and this branch would honour it. The client half is gone too
            // (PeerAuthenticator no longer signs V1 at all, and refuses a challenge with no
            // ServerNodeId), so a verifier here would preserve only attack surface
            // and no peer that still needs it. Both ends changed together: every
            // node in the mesh must run this build or newer to authenticate.
            var domainTagV2 = "BMB-CHALLENGE-V2\0"u8.ToArray();
            var taggedPayloadV2 = domainTagV2.Concat(serverNodeId.ToByteArray()).Concat(challengeBytes).ToArray();
            // Only the peer's CURRENT key authenticates (plan WS-D D1): after a re-key the retired one cannot open a session (the helper's
            // current-key check, which never throws for a key or signature of the wrong size).
            var sigOk = BeeMemoryBank.Sync.NodeEventVerifier.SignatureVerifies(entry.Ed25519PublicKey, taggedPayloadV2, signature);
            // A caller that re-keyed and whose re-key this node has not applied yet (plan WS-D D4): its chain must lead from the key on record to a key
            // that verifies the signature. Nothing is recorded from it - the whitelist row moves only with the node_key_rotated event the caller pushes
            // next. Never for a node in an identity conflict: there the old key is in doubt.
            if (!sigOk && req.KeyChain is { Count: > 0 }
                && BeeMemoryBank.Sync.PeerKey.Follow(req.NodeId, entry.Ed25519PublicKey, LastKeyOf(req.KeyChain), req.KeyChain) is { } followed
                && BeeMemoryBank.Sync.NodeEventVerifier.SignatureVerifies(followed, taggedPayloadV2, signature)
                && (httpCtx.RequestServices.GetService<BeeMemoryBank.Storage.Sqlite.NodeKeyHistoryStore>() is not { } keyHistory
                    || await keyHistory.GetConflictAsync(req.NodeId) is not { IsOpen: true }))
            {
                logger.LogInformation("Auth for {NodeId} ({Display}) with the key its transition chain leads to; its re-key is applied when it arrives",
                    req.NodeId, entry.DisplayName);
                sigOk = true;
            }
            if (!sigOk)
            {
                logger.LogWarning("Auth 401 for {NodeId} ({Display}): Ed25519 signature verify failed (pubkey {PubLen}b, sig {SigLen}b)",
                    req.NodeId, entry.DisplayName, entry.Ed25519PublicKey.Length, signature.Length);
                return Results.Unauthorized();
            }

            // Only after the signature verified: an unauthenticated caller must not be able to write
            // a version onto someone else's row and so steer the PC's pre-flight for blind nodes.
            if (req.ProtocolVersion is { } declared)
                await whitelist.RecordProtocolVersionAsync(req.NodeId, declared, DateTime.UtcNow);
            // What it advertises (docs/design/step-a-spec.md 5.2), recorded even when it is nothing: a 2.5 node sends no
            // capabilities, and the readiness report of the activation must see it as one.
            await whitelist.RecordCapabilitiesAsync(req.NodeId, req.Capabilities ?? [], req.AppVersion, DateTime.UtcNow);
            if (httpCtx.RequestServices.GetService<ISuperadminDoorsNotifier>() is { } authDoorsNotifier)
                await authDoorsNotifier.NotifyChangedAsync(immediate: false);

            // Protocol 3 is a boundary, not a hint (SyncProtocolVersion.MinPeer): an older peer
            // would accept a blind node's events and seal the DEK for it, so it gets no token and
            // with it none of the data endpoints. Recorded above first, so the PC's pre-flight
            // sees why this peer stopped syncing. After the metadata activation (spec 5.6) the bar is
            // protocol 4, or 3 with the envelope capability: a 2.5 node is cut off.
            if (!policy.IsCompatiblePeer(req.ProtocolVersion, req.Capabilities))
            {
                logger.LogWarning("Auth 426 for {NodeId}: protocol {Version} is not accepted by this node; upgrade that node",
                    req.NodeId, req.ProtocolVersion?.ToString() ?? "(none)");
                return Results.Problem(
                    policy.SealsMetadata
                        ? "This network encrypts its metadata; update this node to version 2.6 or newer."
                        : $"Sync protocol {SyncProtocolVersion.MinPeer} or newer is required; update this node.",
                    statusCode: StatusCodes.Status426UpgradeRequired);
            }

            var token = store.IssueToken(req.NodeId, req.ProtocolVersion!.Value, req.Capabilities);
            // The peer called this node and the session got as far as a token: that is contact, it -> us (BMB-313).
            // Where the call came from and what the caller says it runs on go to the network map; the caller is proven by its signature above.
            var contacts = httpCtx.RequestServices.GetService<PeerContactLog>();
            contacts?.NoteInbound(req.NodeId, DateTime.UtcNow, NetworkMapBuilder.CallerAddress(httpCtx.Connection.RemoteIpAddress));
            contacts?.NotePlatform(req.NodeId, NodePlatform.Normalize(req.Platform), req.InContainer);
            // A device that signs in again has not left (it was re-paired, or its owner changed their mind): what it said when it left no longer holds.
            contacts?.ClearLeft(req.NodeId);
            return Results.Ok(new SyncAuthResponse(token));
        }).WithTags("Sync");

        // ─── Pull events ─────────────────────────────────────────────────────────
        app.MapGet("/api/sync/events", async (
            HttpContext ctx,
            SyncTokenStore store,
            IEventLogRepository eventLogRepo,
            ISyncPushPositionRepository pushPositionRepo,
            BeeMemoryBank.Core.Services.InvisibleModeService invisibleMode,
            ISyncProtocolPolicy policy,
            long afterSequence = 0,
            int limit = 1000) =>
        {
            if (await AuthenticatePeerAsync(ctx, store) is not { } nodeId) return Results.Unauthorized();
            if (ctx.ReserveForPeer() is { } admissionPause) return new BlindPauseResult(admissionPause);
            if (invisibleMode.IsInvisible) return Results.StatusCode(503);

            // Clamp the caller-suppliable page size — a peer requesting an arbitrarily large
            // `limit` would otherwise force a correspondingly large single DB fetch before we ever
            // get a chance to size-bound the response below.
            limit = Math.Clamp(limit, 1, 1000);

            var lastCompactionCp = await eventLogRepo.GetLastCompactionCpAsync();
            if (lastCompactionCp != null && afterSequence < lastCompactionCp.Value)
            {
                var headSeq = await eventLogRepo.GetMaxSequenceAsync();
                return Results.Json(new
                {
                    error = "SEQUENCE_TOO_OLD",
                    last_compaction_cp = lastCompactionCp.Value,
                    current_head_seq = headSeq,
                    message = "Your position is older than the last compaction point. Wipe this node and rejoin via /Setup."
                }, statusCode: 410);
            }

            var events = await eventLogRepo.GetAfterSequenceAsync(afterSequence, limit);

            // Protocol-1..3 content after activation (docs/design/step-a-spec.md 5.7): a blind requester gets content only
            // sealed or inside a baseline, historic rows included. Such rows are left out, and the page is filled with the
            // rows it may have: the log is read on until `limit` of them are found or it ends, because a page cut first
            // and filtered after could come back empty while a sealed row waits further on, and a client that follows the
            // last row it was given would ask for the same page forever. The next baseline carries what the left-out rows
            // changed.
            long? endOfLog = null;
            // The same filling for a requester that does not advertise peer-endpoints-v1 (a 2.7.5 node): it is never served a node_endpoints event,
            // which a locked, encrypted 2.7.5 node would refuse and so stall on (docs/design/lan-peer-sync.md 8, 12).
            if (ServedTo(ctx, store, nodeId, policy, await RefusedOwnAsync(ctx, nodeId)) is { } mayHave)
                (events, endOfLog) = await FillPageAsync(eventLogRepo, events, limit, mayHave);
            var offeredAll = events.Count;

            // Even at the count-based `limit` (1000 by default), events aren't uniformly
            // sized — a burst of near-max-size media_create events (~27MB each once base64-encoded)
            // could otherwise balloon this single response to tens of gigabytes. Trim to a
            // cumulative byte budget, always keeping at least one event so pull still makes forward
            // progress; the client naturally continues from wherever its cursor lands on the next
            // sync cycle (SyncClient does one page per cycle, not an internal drain-everything
            // loop), so returning fewer than `limit` events here is not a correctness issue.
            if (events.Count > 0)
            {
                var trimmed = new List<SyncEvent>(events.Count);
                long size = 0;
                foreach (var evt in events)
                {
                    var evtSize = evt.Payload?.Length ?? 0;
                    if (trimmed.Count > 0 && size + evtSize > PullResponseByteTarget) break;
                    trimmed.Add(evt);
                    size += evtSize;
                }
                events = trimmed;
            }

            // Record the highest sequence we sent, so delivery-status knows this node is up to date. A blind requester that
            // was offered everything it may have (the log ended, nothing sendable was cut by the limit or the size budget)
            // is up to date over the rows left out too, as on the push side.
            var sentThrough = events.Count > 0 ? events[^1].SequenceNum : (long?)null;
            if (endOfLog is { } end && events.Count == offeredAll && end > (sentThrough ?? afterSequence))
                sentThrough = end;
            if (sentThrough is { } through)
                await pushPositionRepo.UpdatePositionAsync(nodeId, through);

            // Wire hygiene: the envelope fields no receiver reads (actorType, actorName,
            // viaAgentName, entity_id — unsigned and overwritten or re-derived on every apply)
            // never leave the node. See SyncWire.
            return Results.Json(SyncWire.Strip(events), SyncWire.Options);
        }).WithMetadata(BlindMeteredEndpoint.Instance).WithTags("Sync");

        // ─── One event by id ────────────────────────────────────────────────────
        // For a change a node gave up on (its quarantine). The same checks as the pull page, so a requester gets by id nothing the
        // page would not give it. Its blobs are asked for through /api/sync/blobs/get, like those of a page.
        // No constraint on the id: the token is checked first, whatever stands in its place.
        app.MapGet("/api/sync/events/{eventId}", async (
            HttpContext ctx,
            string eventId,
            SyncTokenStore store,
            IEventLogRepository eventLogRepo,
            BeeMemoryBank.Core.Services.InvisibleModeService invisibleMode,
            ISyncProtocolPolicy policy) =>
        {
            if (await AuthenticatePeerAsync(ctx, store) is not { } nodeId) return Results.Unauthorized();
            if (ctx.ReserveForPeer() is { } admissionPause) return new BlindPauseResult(admissionPause);
            if (invisibleMode.IsInvisible) return Results.StatusCode(503);

            var evt = Guid.TryParse(eventId, out var id) ? await eventLogRepo.GetByIdAsync(id) : null;
            if (evt is null || ServedTo(ctx, store, nodeId, policy, await RefusedOwnAsync(ctx, nodeId)) is { } mayHave && !mayHave(evt))
                return Results.Json(new
                {
                    error = "EVENT_NOT_HERE",
                    message = "This node's log does not hold that event: it never had it, or has compacted it away."
                }, statusCode: 404);
            return Results.Json(SyncWire.Strip([evt])[0], SyncWire.Options);
        }).WithMetadata(BlindMeteredEndpoint.Instance).WithTags("Sync");

        // ─── Snapshot for join ──────────────────────────────────────────────────
        app.MapGet("/api/sync/snapshot/for-join", async (
            HttpContext ctx,
            SyncTokenStore store,
            SnapshotService snapshotService,
            SnapshotJoinCache cache,
            IEventLogRepository eventLogRepo,
            ISyncPositionRepository syncPositionRepo,
            INodeIdentityRepository nodeRepo,
            ILamportClock clock,
            BeeMemoryBank.Core.Services.InvisibleModeService invisibleMode,
            INodeRole role,
            ILogger<Program> logger) =>
        {
            // A full node joins through a node that holds the DEK (plan 2): the join snapshot is
            // the joiner's starting point for its own vault, and a blind node serves blind
            // packages only (/api/blind/replica).
            if (role.IsBlind) return Results.NotFound();

            if (await AuthenticatePeerAsync(ctx, store) is not { } requesterNodeId)
                return Results.Unauthorized();

            // A blind requester gets nothing here even when whitelisted: the join snapshot is a
            // full node's starting vault, and a blind node holds no key for it and no use for it —
            // its packages are the blind ones (/api/blind/replica, /api/blind/restore). Checked
            // before the snapshot build, which needs an unlocked session to sign.
            if (BlindNodeId.IsBlind(requesterNodeId))
                return Results.StatusCode(StatusCodes.Status403Forbidden);

            if (invisibleMode.IsInvisible)
                return Results.StatusCode(503);

            // After activation (docs/design/step-a-spec.md 11) the archive's database is a container under the master DEK: it needs an
            // unlocked vault, no received event may wait to be applied (the snapshot would miss it), and the cache is keyed by the key
            // it is sealed under. Resolved from the request services, not as parameters: a blind host also maps this route.
            var sealForJoin = ctx.RequestServices.GetService<BeeMemoryBank.Sync.Metadata.ISyncProtocolPolicy>()?.SealsMetadata == true;
            if (ctx.RequestServices.GetService<BeeMemoryBank.Sync.Metadata.IHeldEventStatus>() is { } heldStatus
                && await heldStatus.AnyHeldAsync(ctx.RequestAborted))
            {
                return Results.Json(new
                {
                    error = "EVENTS_HELD",
                    message = "Some received changes are not applied on this node yet, so a join snapshot would miss them. Unlock this node and wait for them to be applied, then try again."
                }, statusCode: 409);
            }
            string? joinKey = null;
            if (sealForJoin)
            {
                joinKey = snapshotService.JoinKeyFingerprint();
                if (joinKey is null)
                    return Results.Json(new
                    {
                        error = "NODE_LOCKED",
                        message = "This node is locked. Unlock it (sign in on its web UI) and try the join again."
                    }, statusCode: 423);
            }

            var existingPos = await syncPositionRepo.GetAsync(requesterNodeId);
            if (existingPos != null)
            {
                return Results.Json(new
                {
                    error = "ALREADY_SYNCED",
                    message = "This node already has sync position. Use /api/sync/events to catch up, or wipe locally and rejoin."
                }, statusCode: 409);
            }

            var cached = cache.TryGet(joinKey);
            string filePath;
            string sigPath;
            long cpSeq;
            long lamportTs;
            Guid producerId;

            if (cached != null)
            {
                filePath = cached.FilePath;
                sigPath = cached.SignatureFilePath;
                cpSeq = cached.CpSeq;
                lamportTs = cached.LamportTs;
                producerId = cached.ProducerNodeId;
                logger.LogInformation("Serving cached snapshot (CP={Cp}) to node {Node}", cpSeq, requesterNodeId);
            }
            else
            {
                var headSeq = await eventLogRepo.GetMaxSequenceAsync();
                logger.LogInformation("Generating snapshot for node {Node} at CP={Cp}", requesterNodeId, headSeq);

                var snapInfo = await snapshotService.CreateAsync(
                    filterSecrets: true,
                    sign: true,
                    cpSequenceNum: headSeq,
                    // Before activation the joining node has no master DEK yet — plaintext over authenticated TLS, as always. After
                    // activation the database is sealed under the DEK the joiner has just been handed (BMBCH1, purpose "join").
                    encryptDb: false,
                    sealForJoin: sealForJoin,
                    forJoin: true);

                filePath = snapshotService.GetSnapshotPath(snapInfo.FileName);
                sigPath = $"{filePath}.sig";
                cpSeq = headSeq;
                lamportTs = clock.Current;
                var identity = await nodeRepo.GetAsync()
                    ?? throw new InvalidOperationException("Node not initialized");
                producerId = identity.NodeId;

                cache.Set(filePath, sigPath, cpSeq, producerId, lamportTs, joinKey);
            }

            if (!File.Exists(filePath))
            {
                logger.LogWarning("Cached snapshot file missing: {Path}", filePath);
                cache.Invalidate();
                return Results.StatusCode(500);
            }

            var signatureBytes = File.Exists(sigPath) ? await File.ReadAllBytesAsync(sigPath) : Array.Empty<byte>();
            var signatureB64 = Convert.ToBase64String(signatureBytes);

            ctx.Response.Headers["Content-Disposition"] = $"attachment; filename=\"bmb-snapshot-join.tar.gz\"";
            ctx.Response.Headers["X-BMB-Snapshot-CP-Seq"] = cpSeq.ToString();
            ctx.Response.Headers["X-BMB-Snapshot-Lamport"] = lamportTs.ToString();
            ctx.Response.Headers["X-BMB-Snapshot-Producer"] = producerId.ToString();
            ctx.Response.Headers["X-BMB-Snapshot-Signature"] = signatureB64;

            // The joiner is about to have its starting vault: the join completed, so the node shows itself on the network
            // by itself. Best effort, and while the door is mid-download its own finish callback does it after.
            // Only the full Api registers the notice (a desktop node's front acts on it); the blind node links this file without it.
            if (ctx.RequestServices.GetService<JoinCompletedNotice>() is { } joined) await joined();

            return Results.File(filePath, "application/gzip", Path.GetFileName(filePath));
        }).WithTags("Sync");

        // ─── Report position (explicit ACK) ─────────────────────────────────────
        app.MapPost("/api/sync/report-position", async (
            HttpContext ctx,
            SyncTokenStore store,
            ISyncPushPositionRepository pushPositionRepo,
            IEventLogRepository eventLogRepo,
            IWhitelistRepository whitelist,
            BeeMemoryBank.Core.Services.InvisibleModeService invisibleMode,
            long sequence,
            int? protocolVersion,
            string? capabilities,
            string? appVersion,
            string? paused,
            string? pausedUntil) =>
        {
            if (await AuthenticatePeerAsync(ctx, store) is not { } nodeId) return Results.Unauthorized();
            if (invisibleMode.IsInvisible) return Results.StatusCode(503);

            // The number is a claim about how far this peer has read OUR log, and it is what lets the
            // log be cut: a blind node trims up to the position every active peer has reached, and
            // ordinary compaction reads the same rows. So it is checked rather than recorded on trust
            //. Above the head it is a claim the peer cannot have read — with a single peer
            // the minimum IS that number, and the log is then cut past what the peer really holds.
            // Below what is already recorded for it, the peer contradicts itself, and taking the
            // lower value would move the cut-off back over events the peer has already passed.
            // Equal is the ordinary caught-up report, sent every cycle.
            //
            // A node whose own log was just replaced by a reseed is empty and has issued nothing
            // yet, so a peer's still-older position is refused until its first event lands — that
            // direction only ever withholds a cut-off, never cuts ahead of a peer.
            // Checked against what the peer itself reported before, not against the delivery
            // watermark: that one moves when a page is merely served, so an honest report that has
            // not caught up with the last page served would be refused here (and the refusal would
            // leave the delivery watermark in place as the only number anyone could trim by).
            long head = await eventLogRepo.GetMaxSequenceAsync();
            long recorded = (await pushPositionRepo.GetAsync(nodeId))?.ReportedSeq ?? 0;
            if (sequence > head || sequence < recorded)
            {
                return Results.Json(new
                {
                    error = "POSITION_OUT_OF_RANGE",
                    current_head_seq = head,
                    recorded_position = recorded,
                    message = "A position above the log head is not one this peer can have read, and one "
                        + "below its recorded position would move the log's cut-off backwards."
                }, statusCode: 400);
            }

            // The peer's own word about its position — the number the log may be trimmed by — and,
            // separately, the delivery watermark, which says a peer has been *sent* this far (the
            // status page and the push cursor read it). Only the first may delete events.
            await pushPositionRepo.RecordReportedPositionAsync(nodeId, sequence);
            await pushPositionRepo.UpdatePositionAsync(nodeId, sequence);
            // Also here, not only at authenticate: a token lives an hour, and a peer that upgraded
            // in the meantime should not stay "old" in the PC's pre-flight until it re-authenticates.
            if (protocolVersion is { } declared)
                await whitelist.RecordProtocolVersionAsync(nodeId, declared, DateTime.UtcNow);
            // Refreshed only when sent (spec 5.2): authentication, which always comes first, records what a peer that sends
            // nothing has.
            if (capabilities is not null)
            {
                await whitelist.RecordCapabilitiesAsync(nodeId, MetadataCapabilities.Parse(capabilities), appVersion, DateTime.UtcNow);
                if (ctx.RequestServices.GetService<ISuperadminDoorsNotifier>() is { } posDoorsNotifier)
                    await posDoorsNotifier.NotifyChangedAsync(immediate: false);
            }
            // A blind copy stopped by its owner's limits says so (release 2.7: paused, pausedUntil - additive; an older copy sends neither and is not paused).
            // Memory only, closed set of reasons, blind copies only: it is what turns "silent" into "paused" on the owner's page.
            if (BlindNodeId.IsBlind(nodeId))
                ctx.RequestServices.GetService<PeerContactLog>()?.NotePauseReport(nodeId, DateTime.UtcNow, paused, pausedUntil);
            return Results.Ok();
        }).WithTags("Sync");

        // ─── My standing (plan 4.2) ──────────────────────────────────────────────
        // How THIS node sees the caller — its superadmin flag lives in our whitelist, not in the
        // caller's — plus the protocol we last saw from each peer, for the PC's pre-flight before
        // it adds a blind node. A blind responder also says whether it wants a reseed (plan 5.3).
        app.MapGet("/api/sync/my-standing", async (
            HttpContext ctx,
            SyncTokenStore store,
            IWhitelistRepository whitelist,
            INodeIdentityRepository nodeRepo,
            INodeRole role,
            IDbConnectionFactory db,
            ISyncProtocolPolicy policy,
            IServiceProvider services) =>
        {
            if (await AuthenticatePeerAsync(ctx, store) is not { } callerId) return Results.Unauthorized();
            var self = await nodeRepo.GetAsync();
            if (self == null) return Results.Problem("Node is not initialized.", statusCode: 503);

            var rows = await whitelist.GetAllActiveAsync();
            // Revoked between the token check and this read: an authorization answer, not a crash.
            if (rows.FirstOrDefault(r => r.NodeId == callerId) is not { } caller) return Results.Unauthorized();
            var reseedNeeded = role.IsBlind
                && await services.GetRequiredService<BeeMemoryBank.Sync.Blind.BlindState>().GetReseedNeededAsync() != null;
            // Step A (docs/design/step-a-spec.md 5.1, 5.3): what this node advertises and whether it applied the activation,
            // what it last saw from each peer (the caller's readiness report merges it), and on a blind node what it holds.
            var storeSource = services.GetService<IBlindStoreSummarySource>();
            return Results.Ok(new BeeMemoryBank.Sync.Blind.MyStanding(
                self.NodeId, policy.Declared, caller.IsSuperadmin, reseedNeeded,
                rows.Select(r =>
                {
                    // How this node reaches the peer over TLS, by the rule the join hands it on (JoinTls): a device that joined before 2.5.1 holds no key
                    // for a blind node and takes it from here (PeerTlsBackfill). A damaged pin is not reported (both come out empty).
                    JoinTls.TryInherit(r.TlsTrust, r.TlsSpki, out var tlsTrust, out var tlsSpki);
                    return new BeeMemoryBank.Sync.Blind.PeerProtocolSeen(
                        r.NodeId, r.DisplayName, r.LastProtocolVersion, r.LastProtocolSeenAt, r.CreatedAt,
                        r.LastCapabilitiesSeenAt is null ? null : MetadataCapabilities.Parse(r.LastCapabilities),
                        r.LastAppVersion, r.LastCapabilitiesSeenAt, tlsTrust, tlsSpki);
                }).ToList(),
                await new BeeMemoryBank.Sync.Blind.BlindState(db).GetDekExposureAsync(),
                MetadataCapabilities.Advertised, BuildVersion.Current, policy.SealsMetadata,
                storeSource is null ? null : await storeSource.GetSummaryAsync()));
        }).WithTags("Sync");

        // ─── Apply events (push from remote) ─────────────────────────────────────
        app.MapPost("/api/sync/events", async (
            HttpContext ctx,
            SyncTokenStore store,
            EventApplier applier,
            BeeMemoryBank.Core.Services.InvisibleModeService invisibleMode,
            CallerScopeHolder scopeHolder,
            ISyncQuarantineRepository quarantineRepo,
            ILoggerFactory loggerFactory) =>
        {
            if (await AuthenticatePeerAsync(ctx, store) is not { } pusherId) return Results.Unauthorized();
            if (ctx.ReserveForPeer() is { } admissionPause) return new BlindPauseResult(admissionPause);
            if (invisibleMode.IsInvisible) return Results.StatusCode(503);

            // `ctx.Request.ContentLength is > 10MB` is NOT a usable guard here:
            // HttpClient sends a JsonContent body chunked,
            // with no Content-Length header at all, so that check silently never fires against a
            // normal push. It only fires behind a buffering proxy that adds a Content-Length
            // header, and even then 10MB is too small: a single legitimate media_create event can
            // carry up to ~20MB of base64 ciphertext (~27MB once JSON-encoded) alone, so a WORKING
            // guard at that size would permanently 413 every push containing it (SyncClient
            // would retry the identical batch forever — see PushChunkWithSplitAsync's doc comment).
            //
            // Fix: set the actual Kestrel per-request body size limit, which is enforced against
            // bytes actually read off the stream regardless of Content-Length/chunking, to a cap
            // that comfortably fits the largest legitimate single event.
            var maxBodyFeature = ctx.Features.Get<Microsoft.AspNetCore.Http.Features.IHttpMaxRequestBodySizeFeature>();
            if (maxBodyFeature is { IsReadOnly: false })
                maxBodyFeature.MaxRequestBodySize = PushMaxRequestBytes;

            SyncEvent[] events;
            try
            {
                events = await ctx.Request.ReadFromJsonAsync<SyncEvent[]>() ?? [];
            }
            catch (Microsoft.AspNetCore.Http.BadHttpRequestException ex) when (ex.StatusCode == 413)
            {
                // Body exceeded PushMaxRequestBytes while reading — the pusher's
                // PushChunkWithSplitAsync reacts to this by halving and retrying, or quarantining a
                // single event that's still too large alone, rather than resending the same request
                // forever.
                return Results.StatusCode(413);
            }
            catch
            {
                return Results.BadRequest(new ErrorResponse("Invalid JSON"));
            }

            if (events.Length > 2000)
                return Results.BadRequest(new ErrorResponse("Batch too large (max 2000 events)"));

            // Sync peers are trusted — bypass per-user ACL guards that CallerScopeMiddleware
            // sets to an empty AllowList for non-user/non-agent requests. Bounded to the apply loop
            // via RunAsSystemAsync: the elevated region is exactly this delegate, so it cannot leak
            // onto user-facing work after the handler — the risk the old handler-wide `using`
            // elevation warned was "one refactor away".
            var logger = loggerFactory.CreateLogger("SyncEndpoints");
            int applied = 0, skipped = 0, dropped = 0, held = 0;
            long? lastAppliedSeq = null;
            var acceptedPrefixEnded = false;
            var outcomes = new List<SyncEventOutcome>(events.Length);
            await scopeHolder.RunAsSystemAsync(async () =>
            {
                using var batch = applier.BeginReceiveBatch();
                foreach (var evt in events)
                {
                    try
                    {
                        // The pusher and the event's place in its log are stored with the row (step-a-spec 6.1).
                        var result = await applier.ApplyAsync(evt,
                            new BeeMemoryBank.Sync.Metadata.ApplyContext(ReceivedFrom: pusherId, ReceivedSeq: evt.SequenceNum));
                        outcomes.Add(new SyncEventOutcome(evt.EventId, result == EventApplyResult.Held ? PushOutcomes.Held : PushOutcomes.Applied));
                        if (result == EventApplyResult.SilentlyDropped)
                        {
                            dropped++;
                        }
                        else
                        {
                            // A held event is here durably and applies after unlock (spec 6.2): accepted, so the
                            // pusher's cursor moves over it, whatever version the pusher runs.
                            applied++;
                            if (result == EventApplyResult.Held) held++;
                        }
                        if (!acceptedPrefixEnded)
                        {
                            lastAppliedSeq = evt.SequenceNum;
                        }
                        // Applied (or deliberately dropped) cleanly — forget any failure streak the
                        // quarantine was tracking for this event from an earlier push, so an event that
                        // recovers (its dependency finally arrived) is not left looking quarantined.
                        // Mirrors the pull path (SyncClient's apply loop). Isolated in its own try: a
                        // quarantine-store hiccup must never turn a successfully-applied event into the
                        // outer catch's skipped-and-recorded-failure path.
                        try
                        {
                            await SyncEventQuarantine.ClearFailureAsync(quarantineRepo, evt.EventId);
                        }
                        catch (Exception clearEx)
                        {
                            logger.LogWarning(clearEx,
                                "Failed to clear quarantine streak for applied event {EventId}", evt.EventId);
                        }
                    }
                    catch (Exception ex)
                    {
                        // A pushed event that fails to apply must leave a persistent trace, not just
                        // a log line: a permanently-broken push (bad
                        // signature, an unmet dependency that never arrives, ...) would otherwise be invisible to the
                        // operator and silently re-pushed every cycle. Record the failure through the
                        // SAME quarantine the pull path uses, so it surfaces in GET /api/sync/quarantine
                        // once it exhausts its retry budget. The receiver goes on with the next event either way; the
                        // answer tells the sender which failed events to send again ("later") and which it has
                        // given up on ("rejected"), so one event that can never apply does not hold the queue.
                        //
                        // The quarantine write is itself wrapped: recording is best-effort observability
                        // and must not abort the whole batch (the pre-quarantine behaviour was a bare
                        // LogWarning, which could not throw) if the quarantine store is momentarily
                        // unavailable.
                        bool quarantined = false;
                        try
                        {
                            quarantined = await SyncEventQuarantine.RecordFailureAsync(
                                quarantineRepo, evt.EventId, evt.EventType, evt.NodeId, ex);
                        }
                        catch (Exception recordEx)
                        {
                            logger.LogError(recordEx,
                                "Failed to record quarantine for failed event {EventId}", evt.EventId);
                        }
                        outcomes.Add(new SyncEventOutcome(evt.EventId, quarantined ? PushOutcomes.Rejected : PushOutcomes.Later));
                        if (quarantined)
                        {
                            logger.LogError(ex,
                                "QUARANTINED pushed event {EventId} of type {EventType} — exhausted its " +
                                "retry budget. See GET /api/sync/quarantine.", evt.EventId, evt.EventType);
                            // Counted as dropped, inside the accepted prefix: a sender of any version moves past it.
                            dropped++;
                            if (!acceptedPrefixEnded) lastAppliedSeq = evt.SequenceNum;
                        }
                        else
                        {
                            logger.LogWarning(ex, "Skipped event {EventId} of type {EventType}", evt.EventId, evt.EventType);
                            skipped++;
                            acceptedPrefixEnded = true;
                        }
                    }
                }
                // The answer says what is here: it is on disk before the sender hears it.
                batch.Persist();
            });
            return Results.Ok(new SyncApplyResult(applied, skipped, lastAppliedSeq, dropped, held, outcomes));
        }).WithMetadata(BlindMeteredEndpoint.Instance).WithTags("Sync");

        // ─── Blob transport (protocol 2) ─────────────────────────────────────────
        // Events carry ciphertext_sha256; the bytes move through these three endpoints, always
        // driven by the peer that opened the connection (BlobTransport in BeeMemoryBank.Sync):
        // a pusher calls check → blobs → events, a puller calls events → get. Nothing here ever
        // dials back to the peer.

        // Which of these hashes do I lack? The pusher asks before uploading so that re-pushing a
        // chunk (retries are routine) costs a list of 64-byte strings, not the blobs again.
        app.MapPost("/api/sync/blobs/check", async (
            HttpContext ctx,
            SyncTokenStore store,
            IBlobRepository blobRepo,
            BeeMemoryBank.Core.Services.InvisibleModeService invisibleMode) =>
        {
            if (await AuthenticatePeerAsync(ctx, store) is null) return Results.Unauthorized();
            if (ctx.ReserveForPeer() is { } admissionPause) return new BlindPauseResult(admissionPause);
            if (invisibleMode.IsInvisible) return Results.StatusCode(503);
            // The body is read here, after the credential, and no further than its route's limit (never bound as a parameter: that would read it before anybody is known).
            var (req, refusal) = await BlindBodyLimits.ReadJsonAsync<SyncBlobHashList>(ctx, BlindBodyLimits.HashList);
            if (refusal is not null) return refusal;
            if (!ValidateHashList(req!.Hashes, out var problem)) return problem;

            var have = await blobRepo.GetExistingAsync(req.Hashes);
            return Results.Ok(new SyncBlobMissing(req.Hashes.Where(h => !have.Contains(h)).Distinct().ToList()));
        }).WithMetadata(BlindMeteredEndpoint.Instance).WithTags("Sync");

        // Store these blobs. Each is stored under the hash its bytes actually have — a peer cannot
        // plant wrong content at an address an event will look up. Same request-size cap as the
        // event push: the pusher batches to ~8MB raw, and a single 20MB media blob (~27MB base64)
        // still fits alone.
        app.MapPost("/api/sync/blobs", async (
            HttpContext ctx,
            SyncTokenStore store,
            IBlobRepository blobRepo,
            IDbConnectionFactory connections,
            BeeMemoryBank.Core.Services.InvisibleModeService invisibleMode,
            ILoggerFactory loggerFactory) =>
        {
            if (await AuthenticatePeerAsync(ctx, store) is not { } nodeId) return Results.Unauthorized();
            if (ctx.ReserveForPeer() is { } admissionPause) return new BlindPauseResult(admissionPause);
            if (invisibleMode.IsInvisible) return Results.StatusCode(503);

            var maxBodyFeature = ctx.Features.Get<Microsoft.AspNetCore.Http.Features.IHttpMaxRequestBodySizeFeature>();
            if (maxBodyFeature is { IsReadOnly: false })
                maxBodyFeature.MaxRequestBodySize = PushMaxRequestBytes;

            SyncBlobBatch? batch;
            try
            {
                batch = await ctx.Request.ReadFromJsonAsync<SyncBlobBatch>();
            }
            catch (Microsoft.AspNetCore.Http.BadHttpRequestException ex) when (ex.StatusCode == 413)
            {
                return Results.StatusCode(413);
            }
            catch
            {
                return Results.BadRequest(new ErrorResponse("Invalid JSON"));
            }
            if (batch?.Blobs is null) return Results.BadRequest(new ErrorResponse("Missing blobs"));
            if (batch.Blobs.Count > 2000) return Results.BadRequest(new ErrorResponse("Batch too large (max 2000 blobs)"));

            var logger = loggerFactory.CreateLogger("SyncEndpoints");
            int stored = 0, rejected = 0;
            // All of one upload is put on disk once, before the answer says it is stored.
            using var received = (connections as DbConnectionFactory)?.BeginReceiveBatch();
            foreach (var blob in batch.Blobs)
            {
                byte[] data;
                try { data = Convert.FromBase64String(blob.Data ?? ""); }
                catch (FormatException) { rejected++; continue; }
                if (data.Length == 0) { rejected++; continue; }

                // Bytes that do not hash to the claim are rejected outright, not stored under their
                // real hash: no signed event will ever ask for that address, so keeping them would
                // only hand the collector garbage, and counting them as stored would tell the
                // pusher its event is deliverable when it is not. (StoreAsync hashes the bytes
                // itself regardless, so even a bug here could not plant content at a wrong address.)
                if (!BlobHash.Matches(blob.Hash, data))
                {
                    logger.LogWarning("Peer {NodeId} uploaded bytes that do not hash to claimed {Claimed}; rejected",
                        nodeId, blob.Hash);
                    rejected++;
                    continue;
                }
                using (ReceiveBatch.Defer())
                    await blobRepo.StoreAsync(data);
                stored++;
            }
            received?.Persist();
            return Results.Ok(new SyncBlobStoreResult(stored, rejected));
        }).WithMetadata(BlindMeteredEndpoint.Instance).WithTags("Sync");

        // Give me these blobs. Bounded by the same byte budget as the event pull; the client keeps
        // asking for whatever it did not get back. POST rather than GET only because a page of
        // hashes does not fit in a query string.
        app.MapPost("/api/sync/blobs/get", async (
            HttpContext ctx,
            SyncTokenStore store,
            IBlobRepository blobRepo,
            BeeMemoryBank.Core.Services.InvisibleModeService invisibleMode) =>
        {
            if (await AuthenticatePeerAsync(ctx, store) is null) return Results.Unauthorized();
            if (ctx.ReserveForPeer() is { } admissionPause) return new BlindPauseResult(admissionPause);
            if (invisibleMode.IsInvisible) return Results.StatusCode(503);
            var (req, refusal) = await BlindBodyLimits.ReadJsonAsync<SyncBlobHashList>(ctx, BlindBodyLimits.HashList);
            if (refusal is not null) return refusal;
            if (!ValidateHashList(req!.Hashes, out var problem)) return problem;

            var blobs = await blobRepo.GetManyAsync(req.Hashes, PullResponseByteTarget);
            return Results.Ok(new SyncBlobBatch(
                blobs.Select(b => new SyncBlob(b.Hash, Convert.ToBase64String(b.Data))).ToList()));
        }).WithMetadata(BlindMeteredEndpoint.Instance).WithTags("Sync");

        // ─── Sync status (for Web UI progress display) ─────────────────────────
        app.MapGet("/api/sync/status", async (
            HttpContext ctx,
            IEventLogRepository eventLogRepo,
            ISyncPositionRepository syncPositionRepo,
            IWhitelistRepository whitelistRepo,
            BeeMemoryBank.Core.Services.InvisibleModeService invisibleMode,
            INodeIdentityRepository nodeRepo,
            PeerNewerProtocolState peerNewerProtocolState,
            SnapshotRequiredState snapshotRequiredState,
            IHeldEventStatus heldStatus) =>
        {
            var identity = await nodeRepo.GetAsync();
            var totalEvents = await eventLogRepo.GetTotalCountAsync();
            var held = await heldStatus.GetSummaryAsync();
            var positions = await syncPositionRepo.GetAllAsync();
            var whitelist = await whitelistRepo.GetAllActiveAsync();
            var remoteNodes = whitelist.Where(n => !string.IsNullOrEmpty(n.ApiAddress)).ToList();

            var nodeStatuses = new List<object>();
            foreach (var node in remoteNodes)
            {
                var pos = positions.FirstOrDefault(p => p.RemoteNodeId == node.NodeId);
                nodeStatuses.Add(new
                {
                    nodeId = node.NodeId,
                    displayName = node.DisplayName,
                    apiAddress = node.ApiAddress,
                    lastSyncedSequence = pos?.LastSequenceNum ?? 0,
                    lastSyncedAt = pos?.PulledAt,
                });
            }

            return Results.Ok(new
            {
                localNodeId = identity?.NodeId,
                localNodeName = identity?.DisplayName,
                totalLocalEvents = totalEvents,
                connectedNodes = remoteNodes.Count,
                isInvisible = invisibleMode.IsInvisible,
                peerNewerProtocol = peerNewerProtocolState.HasNewerProtocol,
                // A full peer compacted past this node's position: it cannot catch up and must be wiped and joined again.
                snapshotRequired = snapshotRequiredState.LastException is { } required
                    ? new
                    {
                        remoteUrl = required.RemoteUrl,
                        lastCompactionCp = required.LastCompactionCp,
                        currentHeadSeq = required.CurrentHeadSeq,
                        message = SnapshotRequiredState.Describe(required.RemoteUrl, required.LastCompactionCp, required.CurrentHeadSeq)
                    }
                    : null,
                // Received but not applied yet (docs/design/step-a-spec.md 6.6, 6.9): the received position covers them,
                // the applied one stops before the first.
                held = new
                {
                    count = held.Held,
                    locked = held.HeldLocked,
                    key = held.HeldKey,
                    order = held.HeldOrder,
                    oldest_at = held.OldestHeldAt,
                    applied_through_seq = held.AppliedThroughSequence,
                    head_seq = held.HeadSequence,
                    quarantined_after_receipt = held.QuarantinedAfterReceipt,
                    warning = HeldEventStatus.NeedsWarning(held, DateTime.UtcNow),
                    message = HeldEventStatus.Describe(held, DateTime.UtcNow),
                },
                nodes = nodeStatuses
            });
        // Network topology — peer node ids, display names and, in /status, their API addresses. Every browser consumer already reaches it through an /api-proxy route that requires the superadmin role, so this only stops a signed-in user calling the API directly.
        }).RequireInternalKey().RequireSuperadmin().WithTags("Sync");

        // ─── Ping (lightweight check if new events exist) ────────────────────────
        app.MapGet("/api/sync/ping", async (
            HttpContext ctx,
            IEventLogRepository eventLogRepo,
            BeeMemoryBank.Core.Services.InvisibleModeService invisibleMode,
            long afterSequence = 0) =>
        {
            if (invisibleMode.IsInvisible) return Results.StatusCode(503);
            var events = await eventLogRepo.GetAfterSequenceAsync(afterSequence, 1);
            if (events.Count == 0)
                return Results.NoContent();
            return Results.Ok(new { count = await eventLogRepo.GetTotalCountAsync() - afterSequence });
        }).RequireInternalKey().WithTags("Sync");

        app.MapGet("/api/sync/invisible", (
            BeeMemoryBank.Core.Services.InvisibleModeService invisibleMode) =>
        {
            return Results.Ok(new { IsInvisible = invisibleMode.IsInvisible });
        }).RequireInternalKey().RequireSuperadmin().RequireNonAgent().WithTags("Sync");

        // RequireNonAgent, like the read above: invisible mode cuts this node off from every peer,
        // and the check it replaces (a raw X-User-Role compare) refused every agent by construction
        // because agents do not send that header. The filter alone would have widened it silently.
        // ─── Invisible Mode Toggle ───────────────────────────────────────────────
        app.MapPost("/api/sync/invisible", (
            BeeMemoryBank.Core.Services.InvisibleModeService invisibleMode,
            [Microsoft.AspNetCore.Mvc.FromBody] bool isInvisible) =>
        {
            invisibleMode.IsInvisible = isInvisible;
            return Results.Ok();
        }).RequireInternalKey().RequireSuperadmin().RequireNonAgent().WithTags("Sync");

        // ─── Delivery status (requires internal key — exposes node topology) ────
        app.MapGet("/api/sync/delivery-status", async (
            HttpContext ctx,
            IEventLogRepository eventLogRepo,
            ISyncPushPositionRepository pushPositionRepo,
            ISyncPositionRepository pullPositionRepo,
            IWhitelistRepository whitelistRepo,
            PeerContactLog contacts,
            BeeMemoryBank.Core.Services.InvisibleModeService invisibleMode,
            INodeIdentityRepository nodeRepo,
            SyncScheduler? scheduler) =>
        {
            var services = ctx.RequestServices;
            var identity = await nodeRepo.GetAsync();
            // Use the head sequence number (MAX), NOT COUNT(*): after compaction trims early
            // events, COUNT is lower than the head seq, so comparing a node's last_pushed_seq
            // (a sequence number) against COUNT falsely reports caught-up nodes as behind and —
            // worse — behind nodes as "Up to date" once their seq exceeds the shrunken count.
            var headSeq = await eventLogRepo.GetMaxSequenceAsync();
            var pushPositions = await pushPositionRepo.GetAllAsync();
            var pullPositions = (await pullPositionRepo.GetAllAsync()).ToDictionary(p => p.RemoteNodeId, p => p.PulledAt);
            var whitelist = await whitelistRepo.GetAllActiveAsync();

            var statuses = new List<DeliveryNodeStatus>();
            // One COUNT query per node below — N is the number of ACTIVE whitelist nodes (a handful
            // in practice), so the per-node CountEventsAfterSequenceAsync is acceptable. Batch into a
            // single query if the active-node count ever grows large.
            foreach (var node in whitelist.Where(node => node.NodeId != identity?.NodeId)) // exclude self
            {
                var push = pushPositions.FirstOrDefault(p => p.RemoteNodeId == node.NodeId);
                var lastPushed = push?.LastPushedSeq ?? 0;
                // Exact count of events the node hasn't received yet — robust to gaps left by
                // compaction (head - lastPushed would over-count deleted events). Events the node
                // wrote itself are never sent back to it, so they are not "not delivered" either
                // (BMB-315): the count is of what a push to it would carry.
                var unsyncedCount = await eventLogRepo.CountEventsToRelayAfterAsync(node.NodeId, lastPushed);
                // LastContactAt is the last successful contact, either way (BMB-313); the last push of events is LastPushAt.
                var contact = contacts.Get(node.NodeId, node.ApiAddress);
                var pulled = pullPositions.GetValueOrDefault(node.NodeId);
                var now = DateTime.UtcNow;
                statuses.Add(PeerContactView.Build(node, contact, pulled, push, headSeq, unsyncedCount, now,
                    scheduler?.Interval, await PeerContactView.LanFactsAsync(services, node, contact, pulled, scheduler?.Interval, now)));
            }

            return Results.Ok(new DeliveryStatusResponse(identity?.NodeId, invisibleMode.IsInvisible, statuses));
        // Network topology — peer node ids, display names and, in /status, their API addresses. Every browser consumer already reaches it through an /api-proxy route that requires the superadmin role, so this only stops a signed-in user calling the API directly.
        }).RequireInternalKey().RequireSuperadmin().WithTags("Sync");

        // ─── The network map (BMB-322: the page the header's "Sync Status" opens) ────────────────────────────────────────────────────────────
        // This node, the nodes of the whitelist with what this node knows about each, and who calls whom (NetworkMapBuilder says what is measured and what is
        // only the network's rule). The same topology and superadmin gate as the delivery status it extends; read only.
        app.MapGet("/api/sync/network", async (
            IEventLogRepository eventLogRepo,
            ISyncPushPositionRepository pushPositionRepo,
            ISyncPositionRepository pullPositionRepo,
            IWhitelistRepository whitelistRepo,
            IArticleRepository articleRepo,
            IFolderRepository folderRepo,
            PeerContactLog contacts,
            BeeMemoryBank.Core.Services.InvisibleModeService invisibleMode,
            INodeIdentityRepository nodeRepo,
            INodeRole role,
            ISyncProtocolPolicy policy,
            SyncScheduler? scheduler,
            HttpContext ctx) =>
        {
            var identity = await nodeRepo.GetAsync();
            if (identity is null) return Results.Problem("Node is not initialized.", statusCode: 503);
            var headSeq = await eventLogRepo.GetMaxSequenceAsync();
            var pushPositions = await pushPositionRepo.GetAllAsync();
            var pullPositions = (await pullPositionRepo.GetAllAsync()).ToDictionary(p => p.RemoteNodeId, p => p.PulledAt);
            var whitelist = await whitelistRepo.GetAllActiveAsync();
            var now = DateTime.UtcNow;

            var peers = new List<NetworkMapBuilder.Peer>();
            foreach (var node in whitelist.Where(node => node.NodeId != identity.NodeId))
            {
                var push = pushPositions.FirstOrDefault(p => p.RemoteNodeId == node.NodeId);
                var unsynced = await eventLogRepo.CountEventsToRelayAfterAsync(node.NodeId, push?.LastPushedSeq ?? 0);
                var contact = contacts.Get(node.NodeId, node.ApiAddress);
                var pulledAt = pullPositions.GetValueOrDefault(node.NodeId);
                var status = PeerContactView.Build(node, contact, pulledAt, push, headSeq, unsynced, now, scheduler?.Interval,
                    await PeerContactView.LanFactsAsync(ctx.RequestServices, node, contact, pulledAt, scheduler?.Interval, now));
                peers.Add(new NetworkMapBuilder.Peer(node, status, contact));
            }

            // What this node holds: counted when it can be (a closed vault cannot be read: the map is then drawn without the numbers).
            int? notes = null, folders = null;
            try { notes = await articleRepo.CountAsync(); folders = await folderRepo.CountAsync(); }
            catch (Exception) { notes = null; folders = null; }

            var self = new NetworkMapBuilder.SelfInfo(
                identity.NodeId, identity.DisplayName, role.IsBlind, whitelist.FirstOrDefault(n => n.NodeId == identity.NodeId), NodePlatform.Current, NodePlatform.InContainer,
                BuildVersion.Current, policy.Declared, notes, folders, headSeq);
            return Results.Ok(NetworkMapBuilder.Build(self, peers, invisibleMode.IsInvisible, now, scheduler?.Interval));
        }).RequireInternalKey().RequireSuperadmin().WithTags("Sync");

        // ─── Check one node now (BMB-313: a double-click on a node of the sync status) ───────────────────────────────────────────────────────
        // A node with an address is called once, now, in a full session, and the answer is what that session found. A node without an address (a
        // phone, a node behind a NAT) calls this node: nothing is asked, and the answer says so with the time of its last call. Superadmin and
        // internal key like the status it is opened from; never an agent (it makes this node call out).
        app.MapPost("/api/sync/nodes/{nodeId:guid}/check", async (
            Guid nodeId,
            SyncScheduler scheduler,
            IEventLogRepository eventLogRepo,
            ISyncPushPositionRepository pushPositionRepo,
            ISyncPositionRepository pullPositionRepo,
            IWhitelistRepository whitelistRepo,
            PeerContactLog contacts,
            BeeMemoryBank.Core.Services.InvisibleModeService invisibleMode,
            INodeIdentityRepository nodeRepo,
            HttpContext ctx,
            CancellationToken ct) =>
        {
            var identity = await nodeRepo.GetAsync();
            var node = (await whitelistRepo.GetAllActiveAsync()).FirstOrDefault(n => n.NodeId == nodeId && n.NodeId != identity?.NodeId);
            if (node is null) return Results.Json(new NodeCheckResponse("unknown_node", "This node is not in the whitelist.", 0, null), statusCode: 404);

            async Task<DeliveryNodeStatus> StatusAsync()
            {
                var push = (await pushPositionRepo.GetAllAsync()).FirstOrDefault(p => p.RemoteNodeId == nodeId);
                var pulled = (await pullPositionRepo.GetAllAsync()).FirstOrDefault(p => p.RemoteNodeId == nodeId)?.PulledAt;
                var contact = contacts.Get(nodeId, node.ApiAddress);
                var now = DateTime.UtcNow;
                return PeerContactView.Build(node, contact, pulled, push, await eventLogRepo.GetMaxSequenceAsync(),
                    await eventLogRepo.CountEventsToRelayAfterAsync(nodeId, push?.LastPushedSeq ?? 0), now, scheduler.Interval,
                    await PeerContactView.LanFactsAsync(ctx.RequestServices, node, contact, pulled, scheduler.Interval, now));
            }

            if (invisibleMode.IsInvisible)
                return Results.Json(new NodeCheckResponse("invisible", "Invisible Mode is on: this node calls nobody and answers nobody.", 0, await StatusAsync()), statusCode: 409);
            // A node with no way to be called (no address of its own, none announced, seen or typed) calls this node: nothing is asked.
            var check = await scheduler.CheckPeerNowAsync(nodeId, ct);
            if (!check.Called && !check.Busy)
            {
                // Its addresses are all on a network this computer is not on now (a laptop on a trip): not one that calls this node.
                var status = await StatusAsync();
                return status.Reachability is BeeMemoryBank.Sync.Channels.ReachabilityStates.Away or BeeMemoryBank.Sync.Channels.ReachabilityStates.ViaRelay
                    ? Results.Ok(new NodeCheckResponse("away", "It is not on this network now; it is called again when this computer is on its network.", 0, status))
                    : Results.Ok(new NodeCheckResponse("calls_us", null, 0, status));
            }
            if (check.Busy)
                return Results.Json(new NodeCheckResponse("busy", "A sync is running or this node is busy; try again in a moment.", 0, await StatusAsync()), statusCode: 409);
            return Results.Ok(new NodeCheckResponse(check.Answered ? "answered" : "not_answering", check.Reason, check.Applied, await StatusAsync()));
        }).RequireInternalKey().RequireSuperadmin().RequireNonAgent().WithTags("Sync");

        // ─── Quarantined events (M5c operator visibility) ───────────────────────
        // Events that have repeatedly failed to apply during pull — see SyncEventQuarantine's doc
        // comment for why this exists: before it, a permanently-broken event silently wedged the
        // whole pull loop behind it every cycle, forever, with nothing beyond a repeating log line
        // to notice it by. Internal-key-gated like the other diagnostic endpoints above (exposes
        // node/event topology, not sensitive content — event payloads aren't included).
        //
        // Reads through ISyncQuarantineRepository (persisted), not an in-memory dictionary —
        // see SyncEventQuarantine's doc comment for why in-memory is a real gap (a restart
        // re-opens a stall it looked like it had just fixed).
        app.MapGet("/api/sync/quarantine", async (ISyncQuarantineRepository quarantineRepo) =>
        {
            var entries = await SyncEventQuarantine.ListAllAsync(quarantineRepo);
            return Results.Ok(entries);
        // Network topology — peer node ids, display names and, in /status, their API addresses. Every browser consumer already reaches it through an /api-proxy route that requires the superadmin role, so this only stops a signed-in user calling the API directly.
        }).RequireInternalKey().RequireSuperadmin().WithTags("Sync");

        // ─── Clear / retry a quarantined event (operator-triggered) ────
        // Deletes the tracking row so the event's failure streak starts fresh (FailureCount back
        // to 0) — the same state transition ClearFailureAsync already performs automatically the
        // moment an event applies/pushes cleanly (SyncClient.cs), just triggered by an operator
        // instead of by success. Exists specifically so fixing the underlying cause (bad
        // signature, a peer's cap mismatch, whatever LastError pointed at) doesn't also require
        // editing the database by hand to give the event a fresh chance.
        //
        // IMPORTANT caveat, spelled out here because it's easy to assume this endpoint does more
        // than it does: clearing resets visibility/counters but does NOT itself force redelivery.
        // The pull/push cursor that skipped past this event when it was originally quarantined
        // (SyncClient.cs's lastApplied/pushAfter "advance past a quarantined event" logic) is left
        // untouched, so whether the event actually gets a chance to re-apply depends on it being
        // redelivered some other way — e.g. gossip relay from a different peer at a different
        // local sequence number, or a future rejoin/resnapshot. There is no general "rewind this
        // peer's position and re-fetch" tool today; building one is a materially bigger feature
        // (deciding which peer/sequence to rewind to, and re-validating everything applied after
        // that point) that's out of scope here — this endpoint only ever needed to stop requiring
        // manual DB surgery for the tracking row itself.
        // Superadmin: clearing the quarantine row makes this node retry an event that failed
        // to apply — operator surgery on sync state, not something a regular user should
        // be able to trigger.
        app.MapDelete("/api/sync/quarantine/{eventId:guid}", async (Guid eventId, ISyncQuarantineRepository quarantineRepo) =>
        {
            await SyncEventQuarantine.ClearFailureAsync(quarantineRepo, eventId);
            return Results.NoContent();
        }).RequireInternalKey().RequireSuperadmin().WithTags("Sync");

        // ─── Reachability self-test: probe (local call, internal-key-gated) ──
        // The originating node (an admin tool or script) calls THIS endpoint on
        // itself. It picks one active whitelisted peer, authenticates to it (reusing the same
        // challenge/sign/authenticate flow as SyncClient via PeerAuthenticator), and asks that
        // peer to relay-fetch the candidate URL — because a node can't prove its OWN public
        // reachability from inside its own LAN. See probe-relay below for the peer side.
        app.MapPost("/api/sync/probe", async (
            HttpContext ctx,
            IWhitelistRepository whitelistRepo,
            INodeIdentityRepository nodeRepo,
            INodeAuthSigner authSigner,
            System.Net.Http.IHttpClientFactory httpClientFactory,
            ILoggerFactory loggerFactory) =>
        {
            var logger = loggerFactory.CreateLogger("SyncProbe");

            SyncProbeRequest? req;
            try { req = await ctx.Request.ReadFromJsonAsync<SyncProbeRequest>(); }
            catch { return Results.BadRequest(new ErrorResponse("Invalid JSON")); }
            if (req == null || string.IsNullOrWhiteSpace(req.Url))
                return Results.Json(new SyncProbeResponse(
                    SyncProbeOutcome.InvalidUrl, null, null, null, SyncProbeErrorCategory.None,
                    "No URL supplied."), statusCode: 400);

            if (!Uri.TryCreate(req.Url, UriKind.Absolute, out var uri)
                || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
            {
                return Results.Json(new SyncProbeResponse(
                    SyncProbeOutcome.InvalidUrl, null, null, null, SyncProbeErrorCategory.None,
                    "Invalid URL — must be an absolute http(s) URL."), statusCode: 400);
            }
            var targetUrl = uri.ToString().TrimEnd('/');

            var identity = await nodeRepo.GetAsync();
            if (identity == null)
                return Results.Problem("Node is not initialized.", statusCode: 503);

            // Pick active, reachable whitelisted peers — same filter convention as
            // /api/sync/status, /delivery-status, etc. (Status == "A" && !empty ApiAddress).
            var whitelist = await whitelistRepo.GetAllActiveAsync();
            var peers = whitelist
                .Where(p => p.Status == "A" && !string.IsNullOrEmpty(p.ApiAddress))
                .ToList();

            if (peers.Count == 0)
            {
                return Results.Ok(new SyncProbeResponse(
                    SyncProbeOutcome.NoPeersAvailable,
                    null, null, null, SyncProbeErrorCategory.None,
                    "No whitelisted peers with a known address are available to verify reachability. " +
                    "Try opening this URL on your phone over mobile data (disconnect from Wi-Fi) to check manually."));
            }

            // Try peers in order until one successfully relays. A peer that is offline or
            // refuses auth is skipped (the result still needs to come from AT LEAST one
            // independent outside observer to be meaningful).
            var http = httpClientFactory.CreateClient();
            WhitelistEntry? usedPeer = null;
            SyncProbeRelayResponse? relayResult = null;
            foreach (var peer in peers)
            {
                var peerBase = peer.ApiAddress!.TrimEnd('/');
                string token;
                try
                {
                    // peer.NodeId (the whitelist entry we're iterating) is the trusted audience
                    // anchor for M6's challenge-relay protection — it's what we independently
                    // believe this peerBase belongs to, not anything the peer's own responses claim.
                    token = await PeerAuthenticator.AuthenticateAsync(
                        authSigner, http, peerBase, identity, peer.NodeId, ctx.RequestAborted);
                }
                catch (Exception ex)
                {
                    logger.LogWarning(ex, "Probe: could not authenticate to peer {Peer} ({Base})",
                        peer.DisplayName, peerBase);
                    continue; // try next peer
                }

                // Ask the peer to relay-fetch the target URL.
                try
                {
                    using var relayReq = new HttpRequestMessage(HttpMethod.Post, $"{peerBase}/api/sync/probe-relay");
                    relayReq.Headers.Authorization =
                        new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", token);
                    relayReq.Content = JsonContent.Create(new SyncProbeRelayRequest(targetUrl));
                    var relayResp = await http.SendAsync(relayReq, ctx.RequestAborted);
                    relayResp.EnsureSuccessStatusCode();
                    relayResult = await relayResp.Content.ReadFromJsonAsync<SyncProbeRelayResponse>(PeerJsonOpts)
                        ?? throw new InvalidDataException("Invalid relay response.");
                    usedPeer = peer;
                    break; // got a real relay result from this peer
                }
                catch (Exception ex)
                {
                    logger.LogWarning(ex, "Probe: relay call to peer {Peer} ({Base}) failed",
                        peer.DisplayName, peerBase);
                    continue; // try next peer
                }
            }

            if (relayResult == null)
            {
                // No peer could be reached/authenticated at all.
                return Results.Ok(new SyncProbeResponse(
                    SyncProbeOutcome.PeerUnreachable,
                    null, null, null, SyncProbeErrorCategory.Unknown,
                    "Could not reach any whitelisted peer to perform the check. Verify your peers are online."));
            }

            return Results.Ok(new SyncProbeResponse(
                relayResult.Reachable ? SyncProbeOutcome.Reachable : SyncProbeOutcome.Unreachable,
                usedPeer!.NodeId,
                usedPeer.DisplayName,
                relayResult.HttpStatusCode,
                relayResult.ErrorCategory,
                relayResult.Reachable
                    ? $"Peer '{usedPeer.DisplayName}' confirmed {targetUrl} is reachable (HTTP {relayResult.HttpStatusCode})."
                    : $"Peer '{usedPeer.DisplayName}' could not reach {targetUrl} " +
                      $"({relayResult.ErrorCategory}). No response came back at all — this typically " +
                      $"means the port is not forwarded, or your ISP uses CGNAT."));
        }).RequireInternalKey().RequireSuperadmin().WithTags("Sync");

        // ─── Reachability self-test: relay (peer-to-peer, Bearer auth) ──────────
        // Called BY a whitelisted peer (standard TryAuth Bearer token), this node fetches
        // {url}/api/sync/ping and reports whether it got any HTTP response back. ANY HTTP
        // status (even the 403 from the ping endpoint's internal-key gate, or 503 invisible
        // mode) proves the target server is reachable from outside its LAN — i.e. the port
        // forward works. Only a total connection failure (refused/timeout/DNS) means
        // "unreachable", which is the signal that lets the wizard suggest CGNAT.
        app.MapPost("/api/sync/probe-relay", async (
            HttpContext ctx,
            SyncTokenStore store,
            System.Net.Http.IHttpClientFactory httpClientFactory,
            ILoggerFactory loggerFactory,
            IPublicHostValidator hostValidator) =>
        {
            if (await AuthenticatePeerAsync(ctx, store) is null) return Results.Unauthorized();

            SyncProbeRelayRequest? req;
            try { req = await ctx.Request.ReadFromJsonAsync<SyncProbeRelayRequest>(); }
            catch { return Results.BadRequest(new ErrorResponse("Invalid JSON")); }
            if (req == null || string.IsNullOrWhiteSpace(req.Url))
                return Results.BadRequest(new ErrorResponse("No URL supplied."));

            if (!Uri.TryCreate(req.Url, UriKind.Absolute, out var uri)
                || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
                return Results.BadRequest(new ErrorResponse("Invalid URL — must be an absolute http(s) URL."));

            var logger = loggerFactory.CreateLogger("SyncProbeRelay");

            // SSRF guard: a whitelisted peer's whole purpose here is "fetch this PUBLIC URL for
            // me" — it must not become a way for a peer to make this node probe its own loopback,
            // LAN, or cloud-metadata addresses. Reject any target that resolves to a
            // loopback/private/link-local/unspecified address.
            if (!await hostValidator.IsPublicHostAsync(uri.Host, ctx.RequestAborted))
                return Results.BadRequest(new ErrorResponse(
                    "Target host must resolve to a public address (not loopback/private/link-local)."));

            var target = $"{uri.ToString().TrimEnd('/')}/api/sync/ping";

            // Bound the reachability check so a stealth-dropping firewall (silent packet drop,
            // typical CGNAT symptom) doesn't hang the wizard indefinitely.
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ctx.RequestAborted);
            cts.CancelAfter(TimeSpan.FromSeconds(15));

            // Redirects disabled, no system proxy, and HostAddressPolicy.IsPublic checked again at
            // connect time: IsPublicHostAsync validated the host we were GIVEN, so without the
            // public-only connector a DNS rebind between the pre-check and connect (or a 302) could
            // steer the probe onto loopback, a private address, Tailscale/CGNAT, or cloud metadata.
            // A 3xx is reported as-is instead, which is also the honest answer to "is this URL reachable".
            var http = httpClientFactory.CreateClient(ProbeRelayClientName);
            try
            {
                using var resp = await http.GetAsync(target, cts.Token);
                return Results.Ok(new SyncProbeRelayResponse(
                    Reachable: true,
                    HttpStatusCode: (int)resp.StatusCode,
                    ErrorCategory: SyncProbeErrorCategory.None,
                    ErrorDetail: null));
            }
            catch (HttpRequestException ex) when (PeerSocketConnector.IsRefusal(ex))
            {
                logger.LogInformation("Probe-relay: target {Url} refused at connect (non-public address)", target);
                return Results.BadRequest(new ErrorResponse(
                    "Target host must resolve to a public address (not loopback/private/link-local)."));
            }
            catch (OperationCanceledException)
            {
                logger.LogInformation("Probe-relay: target {Url} timed out", target);
                return Results.Ok(new SyncProbeRelayResponse(
                    Reachable: false,
                    HttpStatusCode: null,
                    ErrorCategory: SyncProbeErrorCategory.Timeout,
                    ErrorDetail: "Connection timed out."));
            }
            catch (HttpRequestException ex)
            {
                var category = ClassifyHttpError(ex);
                logger.LogInformation("Probe-relay: target {Url} unreachable ({Category}, {Type})",
                    target, category, ex.GetType().Name);
                // Category only, never ex.Message: this runs on OUR node on behalf of a peer, and
                // the exception text can name our internal resolver, proxy or certificate chain.
                // The category is what the wizard actually renders; the full text stays in our log.
                return Results.Ok(new SyncProbeRelayResponse(
                    Reachable: false,
                    HttpStatusCode: null,
                    ErrorCategory: category,
                    ErrorDetail: null));
            }
        }).WithTags("Sync");
    }

    /// <summary>
    /// Rejects a blob-hash list that is absent, oversized, or contains anything but well-formed
    /// lowercase-hex SHA-256 strings — so the repository only ever sees values that can be keys.
    /// </summary>
    /// <summary>
    /// The page a requester gets when some rows are not for it: a blind requester after the metadata activation (docs/design/step-a-spec.md 5.7)
    /// has no protocol-1..3 content, a requester without peer-endpoints-v1 has no node_endpoints. The rows of the
    /// log after its cursor that it may have (<paramref name="mayHave"/>), at most <paramref name="limit"/>,
    /// in order. <paramref name="first"/> is the first <paramref name="limit"/> rows after the cursor; the log is read on
    /// until enough rows are found or it ends. <c>EndOfLog</c> is the last sequence read when the log ended inside the
    /// scan and the page holds every row the requester may have (so it is up to date over the rows left out), else null.
    /// </summary>
    private static async Task<(List<SyncEvent> Page, long? EndOfLog)> FillPageAsync(
        IEventLogRepository eventLogRepo, List<SyncEvent> first, int limit, Func<SyncEvent, bool> mayHave)
    {
        var page = new List<SyncEvent>();
        var batch = first;
        long? lastRead = null;
        while (true)
        {
            if (batch.Count > 0) lastRead = batch[^1].SequenceNum;
            page.AddRange(batch.Where(mayHave));
            if (page.Count > limit) return (page.GetRange(0, limit), null);
            if (batch.Count < limit) return (page, lastRead); // the log ended inside this batch
            if (page.Count == limit) return (page, null);
            batch = await eventLogRepo.GetAfterSequenceAsync(batch[^1].SequenceNum, limit);
        }
    }

    private static bool ValidateHashList(List<string>? hashes, out IResult problem)
    {
        problem = Results.Empty;
        if (hashes is null) { problem = Results.BadRequest(new ErrorResponse("Missing hashes")); return false; }
        if (hashes.Count > 2000) { problem = Results.BadRequest(new ErrorResponse("Too many hashes (max 2000)")); return false; }
        if (hashes.Any(h => !BlobReferences.IsWellFormedHash(h)))
        {
            problem = Results.BadRequest(new ErrorResponse("Malformed blob hash"));
            return false;
        }
        return true;
    }

    /// <summary>This node's id when the requester does not see it as a superadmin (<see cref="OwnAdminRights"/>), else null.</summary>
    private static async Task<Guid?> RefusedOwnAsync(HttpContext ctx, Guid requester)
    {
        var db = ctx.RequestServices.GetRequiredService<IDbConnectionFactory>();
        if (!await OwnAdminRights.IsRefusedByAsync(db, requester)) return null;
        return (await ctx.RequestServices.GetRequiredService<INodeIdentityRepository>().GetAsync())?.NodeId;
    }

    /// <summary>
    /// Which rows of the log this requester may be given, or null for all of them: a blind node gets no clear content after the
    /// metadata activation, a node without peer-endpoints-v1 (2.7.5) no node_endpoints event, which a locked one would refuse,
    /// and a node that does not see this one as a superadmin none of its whitelist changes, which it would refuse too.
    /// </summary>
    private static Func<SyncEvent, bool>? ServedTo(HttpContext ctx, SyncTokenStore store, Guid requester, ISyncProtocolPolicy policy,
        Guid? refusedSelf = null)
    {
        var bearer = ctx.Request.Headers.Authorization.ToString();
        var capabilities = store.CapabilitiesOf(bearer.StartsWith("Bearer ", StringComparison.Ordinal) ? bearer["Bearer ".Length..] : "");
        var withholdClearContent = policy.SealsMetadata && BlindNodeId.IsBlind(requester);
        if (!withholdClearContent && refusedSelf is null && MetadataCapabilities.HasPeerEndpointsV1(capabilities)) return null;
        return e => !(withholdClearContent && EventClasses.IsClearContent(e.ProtocolVersion, e.EventType))
                    && !MetadataCapabilities.IsWithheldFrom(e.EventType, capabilities)
                    && !(e.NodeId == refusedSelf && OwnAdminRights.IsWhitelistChange(e.EventType));
    }

    /// <summary>
    /// Resolves the peer behind a sync bearer token, or null. A token alone is not enough: it is
    /// checked against the whitelist on every request, so revoking a peer cuts it off immediately
    /// instead of when its hour-long token happens to expire.
    /// </summary>
    internal static async Task<Guid?> AuthenticatePeerAsync(HttpContext ctx, SyncTokenStore store)
    {
        var authHeader = ctx.Request.Headers.Authorization.FirstOrDefault();
        if (authHeader == null || !authHeader.StartsWith("Bearer ", StringComparison.Ordinal))
            return null;
        var whitelistRepo = ctx.RequestServices.GetRequiredService<IWhitelistRepository>();
        var peer = await store.ValidateActivePeerAsync(authHeader["Bearer ".Length..], whitelistRepo);
        // Every request with a good token is the peer calling this node: contact, it -> us (BMB-313).
        if (peer is { } nodeId) ctx.RequestServices.GetService<PeerContactLog>()?.NoteInbound(nodeId, DateTime.UtcNow);
        return peer;
    }

    /// <summary>
    /// Maps a connection-level <see cref="HttpRequestException"/> to a coarse category so the
    /// probe response can tell the wizard "no response came back at all" (CGNAT candidate) apart
    /// from e.g. a TLS misconfiguration. Intentionally coarse-grained — exact socket errors vary
    /// by platform/runtime, and the wizard only needs the broad distinction.
    /// </summary>
    private static SyncProbeErrorCategory ClassifyHttpError(HttpRequestException ex)
    {
        if (ex.InnerException is System.Net.Sockets.SocketException sock)
        {
            return sock.SocketErrorCode switch
            {
                System.Net.Sockets.SocketError.ConnectionRefused => SyncProbeErrorCategory.ConnectionRefused,
                System.Net.Sockets.SocketError.TimedOut => SyncProbeErrorCategory.Timeout,
                System.Net.Sockets.SocketError.HostNotFound or
                System.Net.Sockets.SocketError.HostUnreachable or
                System.Net.Sockets.SocketError.HostDown => SyncProbeErrorCategory.DnsFailure,
                _ => SyncProbeErrorCategory.Unknown,
            };
        }

        // Authentication/cert failures surface as HttpRequestException with an SSL/TLS message
        // (no socket inner exception on some runtimes).
        var msg = ex.Message.AsSpan();
        if (msg.Contains("SSL", StringComparison.OrdinalIgnoreCase) ||
            msg.Contains("TLS", StringComparison.OrdinalIgnoreCase) ||
            msg.Contains("certificate", StringComparison.OrdinalIgnoreCase))
        {
            return SyncProbeErrorCategory.TlsError;
        }

        return SyncProbeErrorCategory.Unknown;
    }

    /// <summary>
    /// Truncate an IP for logs. v4: last octet → "x" (1.2.3.x). v6: last 80 bits → "::x".
    /// Preserves enough resolution for abuse-pattern detection while reducing PII surface.
    /// </summary>
    /// <summary>The newest key of a caller's transition chain (the link with the highest counter), or null.</summary>
    private static string? LastKeyOf(IReadOnlyList<BeeMemoryBank.Sync.NodeKeyLinkDto> chain) =>
        chain.Where(l => l is not null).MaxBy(l => l.Counter)?.NewPublicKeyB64;

    /// <summary>
    /// The 401 a caller whose whitelist row is revoked gets once its challenge signature verified under that row's key (release 2.12): a body naming
    /// the refusal and this node's signature of it (<see cref="DeviceRevokedProof"/>, bound to this node, the caller and the challenge), so the
    /// device can tell "an administrator disconnected this device" from any other refusal and nobody else can make it believe so. Null - the plain
    /// 401 - when the signature does not verify, or this node cannot sign now (a locked vault): it says no more than before.
    /// </summary>
    private static async Task<IResult?> RevokedRefusalAsync(WhitelistEntry entry, SyncAuthRequest req, Guid serverNodeId, IServiceProvider services, ILogger logger)
    {
        byte[] challenge, signature;
        try
        {
            challenge = Convert.FromBase64String(req.ChallengeB64);
            signature = Convert.FromBase64String(req.SignatureB64);
        }
        catch (FormatException)
        {
            return null;
        }
        var payload = "BMB-CHALLENGE-V2\0"u8.ToArray().Concat(serverNodeId.ToByteArray()).Concat(challenge).ToArray();
        // The key on record only, through the helper (plan WS-D D3): a revoked node that re-keyed since gets the plain 401.
        if (!BeeMemoryBank.Sync.NodeEventVerifier.SignatureVerifies(entry.Ed25519PublicKey, payload, signature)) return null;

        if (services.GetService<INodeAuthSigner>() is not { } signer || services.GetService<INodeIdentityRepository>() is not { } nodes) return null;
        try
        {
            var identity = await nodes.GetAsync();
            if (identity is null || identity.NodeId != serverNodeId) return null;
            var proof = signer.SignChallenge(identity, DeviceRevokedProof.Payload(serverNodeId, entry.NodeId, challenge));
            logger.LogInformation("Auth 401 for {NodeId} ({Display}): its row is revoked; it was told so", entry.NodeId, entry.DisplayName);
            return Results.Json(new { refusal = DeviceRevokedProof.Refusal, proofB64 = Convert.ToBase64String(proof) },
                statusCode: StatusCodes.Status401Unauthorized);
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.Security.Cryptography.CryptographicException or VaultSealedException)
        {
            // A locked vault cannot sign: the plain refusal, as before.
            logger.LogDebug("Auth 401 for {NodeId}: revoked, and this node cannot sign the refusal now", entry.NodeId);
            return null;
        }
    }

    private static string MaskIp(System.Net.IPAddress? ip)
    {
        if (ip == null) return "?";
        var bytes = ip.GetAddressBytes();
        if (bytes.Length == 4)
            return $"{bytes[0]}.{bytes[1]}.{bytes[2]}.x";
        if (bytes.Length == 16)
        {
            // First 48 bits (network prefix) preserved; rest zeroed for display.
            return $"{bytes[0]:x2}{bytes[1]:x2}:{bytes[2]:x2}{bytes[3]:x2}:{bytes[4]:x2}{bytes[5]:x2}::x";
        }
        return "?";
    }
}
