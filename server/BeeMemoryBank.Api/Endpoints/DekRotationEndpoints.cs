using System.Text.Json;
using BeeMemoryBank.Api.Helpers;
using BeeMemoryBank.Api.Models;
using BeeMemoryBank.Api.Services;
using BeeMemoryBank.Core.Exceptions;
using BeeMemoryBank.Core.Interfaces;
using BeeMemoryBank.Core.Models;
using BeeMemoryBank.Core.Services;
using BeeMemoryBank.Storage.Sqlite;
using BeeMemoryBank.Sync;
using Dapper;

namespace BeeMemoryBank.Api.Endpoints;

public static class DekRotationEndpoints
{
    private static readonly JsonSerializerOptions JsonOpts = new(JsonSerializerDefaults.Web);

    public static void MapDekRotationEndpoints(this WebApplication app)
    {
        // Rotating the vault's master DEK is a superadmin operation end to end, so the gate is
        // declared once here. RequireNonAgent rides along: role checks alone no longer stop
        // agent requests — a superadmin-owned agent resolves through CallerIdentity with full
        // owner rights and must never inherit the ability to re-key the vault (see KeyEndpoints
        // for the same pairing).
        var group = app.MapGroup("/api/dek-rotation").WithTags("DekRotation")
            .RequireInternalKey().RequireSuperadmin().RequireNonAgent();

        // The bridge from an old master key (2.12): the v1 doors a rotation could not re-seal and the chain that lets them reach the
        // current key. Shown on the Master key page; the owner can remove it at once.
        group.MapGet("/bridge", async (BeeMemoryBank.Sync.DekRotation.DekBridgeService bridge) => Results.Ok(await bridge.GetReportAsync()));

        group.MapPost("/bridge/remove", async (BeeMemoryBank.Sync.DekRotation.DekBridgeService bridge, SessionService session, HttpContext ctx) =>
        {
            if (!session.IsUnlocked)
                return Results.Json(new ErrorResponse("Session is locked"), statusCode: 403);
            var actor = ctx.Request.Headers["X-User-Id"].FirstOrDefault() is { Length: > 0 } uid ? $"user {uid}" : "system";
            try
            {
                var removal = await bridge.RemoveNowAsync(actor);
                return Results.Ok(new { removal.DoorsRemoved, removal.ChainRowsCleared });
            }
            catch (InvalidOperationException)
            {
                return Results.Json(new ErrorResponse(BeeMemoryBank.Sync.DekRotation.DekBridgeService.NobodyLeftRefusal), statusCode: 409);
            }
        });

        group.MapPost("/propose", async (
            ProposeDekRotationRequest req,
            DekRotationService svc,
            SessionService session,
            IAuditLogRepository auditRepo,
            HttpContext ctx,
            ILogger<Program> logger) =>
        {
            if (!session.IsUnlocked)
                return Results.Json(new ErrorResponse("Session is locked"), statusCode: 403);

            try
            {
                int? initiatorUserId = null;
                if (int.TryParse(ctx.Request.Headers["X-User-Id"].FirstOrDefault(), out var uid))
                    initiatorUserId = uid;

                // The reason is taken from a superadmin only: the group is superadmin-only, and the shape is checked by the service.
                var commitEventId = await svc.ProposeRotationAsync(req.MasterPassword, initiatorUserId, string.IsNullOrWhiteSpace(req.Reason) ? null : req.Reason);

                var actorId = initiatorUserId?.ToString() ?? "system";
                await auditRepo.LogAsync(
                    "dek_rotation",
                    commitEventId.ToString(),
                    "dek_rotation_proposed",
                    "web",
                    $"DEK rotation proposed by user {actorId}" + (string.IsNullOrWhiteSpace(req.Reason) ? "" : $"; reason {req.Reason}"));

                return Results.Ok(new { commitEventId });
            }
            catch (UnauthorizedAccessException ex)
            {
                return Results.Json(new ErrorResponse(ex.Message), statusCode: 403);
            }
            catch (ConflictException ex)
            {
                return Results.Json(new ErrorResponse(ex.Message), statusCode: 409);
            }
            catch (InvalidOperationException ex)
            {
                return Results.Json(new ErrorResponse(ex.Message), statusCode: 400);
            }
        });

        // Roadmap p4: /accept returns 202 immediately and fire-and-forgets the destructive
        // work. For large vaults the rewrap loop takes minutes, longer than nginx/browser
        // timeouts. UI already polls /progress; password / "already applied" errors surface as
        // currentStep=Failed + errorMessage in the next poll. "Another rotation is in progress"
        // and a held key-operation lock (an offline or identity re-key) are answered right here with
        // 409: both locks are claimed before this handler returns.
        group.MapPost("/accept", (
            AcceptDekRotationRequest req,
            DekRotationService svc,
            SessionService session,
            HttpContext ctx,
            ILogger<Program> logger) =>
        {
            if (!session.IsUnlocked)
                return Results.Json(new ErrorResponse("Session is locked"), statusCode: 403);

            int? initiatorUserId = null;
            if (int.TryParse(ctx.Request.Headers["X-User-Id"].FirstOrDefault(), out var uid))
                initiatorUserId = uid;

            var accept = svc.TryStartAcceptCommit(req.CommitEventId, req.MasterPassword, initiatorUserId, out var refusal);
            if (accept == null)
                return Results.Json(new ErrorResponse(refusal ?? DekRotationService.AnotherRotationRefusal), statusCode: 409);

            _ = Task.Run(async () =>
            {
                try
                {
                    await accept;
                }
                catch (Exception ex)
                {
                    // svc itself sets _currentStep=Failed and _errorMessage on its catch path,
                    // so the polling UI sees the failure. We just log here.
                    logger.LogError(ex, "Background DEK rotation accept failed for {CommitEventId}", req.CommitEventId);
                }
            });

            return Results.Accepted(value: new { commitEventId = req.CommitEventId });
        });

        group.MapPost("/cancel/{eventId}", async (
            string eventId,
            DekRotationService svc) =>
        {
            try
            {
                await svc.CancelAsync(eventId);
                return Results.Ok();
            }
            catch (InvalidOperationException ex)
            {
                return Results.Json(new ErrorResponse(ex.Message), statusCode: 409);
            }
        });

        // NOT on the superadmin group, and the only route here that is not. The locked Login
        // screen shows a "rotation in progress" banner, and it polls this before anyone has
        // signed in — so the request arrives with the Web layer's internal key but no user role,
        // and the group's RequireSuperadmin returned 403 for every one of them. The banner has
        // rendered nothing since that gate was added.
        //
        // Two detail levels, exactly like GET /api/snapshots/restore/progress next door: a
        // superadmin gets the full payload its polling loop needs, and everyone else gets a
        // bucketed step and a percentage. The event id and the error text stay behind the gate —
        // error messages are where filesystem paths and internals leak, and an anonymous observer
        // has no business fingerprinting a node by them.
        app.MapGet("/api/dek-rotation/progress", (DekRotationService svc, HttpContext ctx) =>
        {
            var p = svc.GetProgress();

            if (CallerIdentity.Extract(ctx).IsSuperadmin)
                return Results.Ok(p);

            // Same FIELD NAMES and the same capitalisation as the full payload, deliberately: the
            // Login page reads currentStep and compares it against "Idle" / "Completed" / "Failed"
            // to decide whether to show the banner at all. A payload shaped {status, percentage},
            // or one spelling the buckets in lower case, would deserialise into a null step that
            // matches none of those three — and an idle node would show a rotation banner forever.
            // A subset of the same shape needs no special case on the client.
            var step = p.CurrentStep switch
            {
                DekRotationFlowStep.Idle => "Idle",
                DekRotationFlowStep.Completed => "Completed",
                DekRotationFlowStep.Failed => "Failed",
                _ => "InProgress"
            };

            return Results.Ok(new
            {
                currentStep = step,
                percentageComplete = p.PercentageComplete
            });
        })
        .WithTags("DekRotation")
        .WithMetadata(new SkipInternalKey());

        // Same fire-and-forget treatment as /accept (roadmap p4) — auto-accept is also
        // potentially long-running on large vaults.
        group.MapPost("/peer-accept/{commitEventId}", async (
            string commitEventId,
            IDekRotationApplier applier,
            SessionService session,
            IEventLogRepository eventLogRepo,
            IAuditLogRepository auditRepo,
            HttpContext ctx,
            ILogger<Program> logger) =>
        {
            if (!session.IsUnlocked)
                return Results.Json(new ErrorResponse("Session is locked"), statusCode: 403);

            var raw = Guid.TryParse(commitEventId, out var commitId) ? await eventLogRepo.GetByIdAsync(commitId) : null;

            if (raw == null)
                return Results.Json(new ErrorResponse($"Commit event {commitEventId} not found"), statusCode: 404);
            if (raw.EventType != EventTypes.DekRotationCommit)
                return Results.Json(new ErrorResponse($"Event {commitEventId} is not a dek_rotation_commit"), statusCode: 400);
            var commitEvent = raw;

            int? userId = null;
            if (int.TryParse(ctx.Request.Headers["X-User-Id"].FirstOrDefault(), out var uid))
                userId = uid;

            await auditRepo.LogAsync(
                "dek_rotation",
                commitEventId,
                "dek_rotation_peer_accepted",
                "web",
                $"Peer DEK rotation manually accepted by user {userId?.ToString() ?? "system"}");

            _ = Task.Run(async () =>
            {
                try
                {
                    await applier.AutoAcceptCommitAsync(commitEvent);
                }
                catch (Exception ex)
                {
                    logger.LogError(ex, "Background peer DEK rotation accept failed for {CommitEventId}", commitEventId);
                }
            });

            return Results.Accepted(value: new { commitEventId });
        });

        group.MapPost("/peer-reject/{commitEventId}", async (
            string commitEventId,
            IDekRotationStateRepository stateRepo,
            IAuditLogRepository auditRepo,
            HttpContext ctx) =>
        {
            await stateRepo.UpdateStateAsync(commitEventId, DekRotationState.Rejected, "Rejected by peer admin");

            int? userId = null;
            if (int.TryParse(ctx.Request.Headers["X-User-Id"].FirstOrDefault(), out var uid))
                userId = uid;

            await auditRepo.LogAsync(
                "dek_rotation",
                commitEventId,
                "dek_rotation_peer_rejected",
                "web",
                $"Peer DEK rotation rejected by user {userId?.ToString() ?? "system"}; node will desync from network if peers proceed without it");

            return Results.Ok();
        });

        group.MapGet("/peer-pending", async (
            DbConnectionFactory connFactory,
            IEventLogRepository eventLogRepo,
            INodeIdentityRepository nodeIdentityRepo,
            IWhitelistRepository whitelistRepo) =>
        {
            var identity = await nodeIdentityRepo.GetAsync();
            if (identity == null)
                return Results.Ok(new List<object>());

            var localNodeId = identity.NodeId.ToString();

            using var conn = connFactory.CreateConnection();
            // A failed rotation is listed too: applying it again is the only way this node gets back onto the network's key.
            var openRows = await conn.QueryAsync<dynamic>(
                @"SELECT drs.event_id AS EventId, drs.rotation_ts AS RotationTs, drs.state AS State
                  FROM tbl_dek_rotation_state drs
                  WHERE drs.state IN ('COMMITTING', 'FAILED')");

            var result = new List<PeerPendingDekRotationDto>();

            foreach (var row in openRows)
            {
                var eventId = (string)row.EventId;
                var rotationTs = (string)row.RotationTs;

                var evt = Guid.TryParse(eventId, out var parsedEventId) ? await eventLogRepo.GetByIdAsync(parsedEventId) : null;

                if (evt == null || evt.EventType != EventTypes.DekRotationCommit)
                    continue;

                DekRotationCommitPayload? payload;
                try
                {
                    payload = JsonSerializer.Deserialize<DekRotationCommitPayload>(evt.Payload, JsonOpts);
                }
                catch
                {
                    continue;
                }
                if (payload == null) continue;

                if (payload.OriginatorNodeId.Equals(localNodeId, StringComparison.OrdinalIgnoreCase))
                    continue;

                if (!Guid.TryParse(payload.OriginatorNodeId, out var originatorGuid))
                    continue;

                var failed = (string)row.State == "FAILED";
                // A later rotation has passed it by: there is nothing left to apply.
                if (failed && payload.NewDekEpoch <= identity.DekEpoch)
                    continue;
                var originator = await whitelistRepo.GetByNodeIdAsync(originatorGuid);
                var displayName = originator?.DisplayName ?? payload.OriginatorNodeId;

                result.Add(new PeerPendingDekRotationDto(eventId, payload.OriginatorNodeId, displayName, rotationTs, failed));
            }

            return Results.Ok(result);
        });
    }
}

public record PeerPendingDekRotationDto(
    string EventId,
    string OriginatorNodeId,
    string OriginatorDisplayName,
    string RotationTs,
    bool Failed = false);

