using BeeMemoryBank.Api.Helpers;
using BeeMemoryBank.Core.Interfaces;
using BeeMemoryBank.Core.Models;
using BeeMemoryBank.Core.Services;
using BeeMemoryBank.Sync;
using BeeMemoryBank.Sync.Metadata;

namespace BeeMemoryBank.Api.Endpoints;

/// <summary>What one "try again" of a quarantined change came to.</summary>
/// <param name="Outcome">"applied", "held", "already", "failed", "not_found", "unreachable" or "busy".</param>
public sealed record QuarantineRetryResult(string Outcome, string Message);

/// <summary>
/// "Try again" for a change this node gave up on (GET /api/sync/quarantine): the other devices are asked for it by its id, and
/// what comes back is applied like any received event. Full nodes only: a blind node applies nothing.
/// </summary>
public static class SyncQuarantineEndpoints
{
    public static void MapSyncQuarantineEndpoints(this WebApplication app)
    {
        app.MapPost("/api/sync/quarantine/{eventId:guid}/retry", async (Guid eventId, HttpContext ctx) =>
            Results.Ok(await RetryAsync(eventId, ctx.RequestServices, ctx.RequestAborted)))
            .RequireInternalKey().RequireSuperadmin().RequireNonAgent().WithTags("Sync");
    }

    private static async Task<QuarantineRetryResult> RetryAsync(Guid eventId, IServiceProvider services, CancellationToken ct)
    {
        var quarantine = services.GetRequiredService<ISyncQuarantineRepository>();
        var log = services.GetRequiredService<IEventLogRepository>();
        var entry = (await quarantine.GetAllAsync()).FirstOrDefault(e => e.EventId == eventId);
        if (entry is null || await log.ExistsAsync(eventId)
            || await CoveredEvents.ContainsAsync(services.GetRequiredService<IDbConnectionFactory>(), eventId))
        {
            await SyncEventQuarantine.ClearFailureAsync(quarantine, eventId);
            return new("already", "This change is no longer waiting.");
        }

        var self = (await services.GetRequiredService<INodeIdentityRepository>().GetAsync())?.NodeId;
        // The device that made the change first: the others only have it if it reached them.
        var peers = (await services.GetRequiredService<IWhitelistRepository>().GetAllActiveAsync())
            .Where(p => p.NodeId != self)
            .OrderByDescending(p => p.NodeId == entry.OriginNodeId)
            .ToList();
        var scheduler = services.GetRequiredService<SyncScheduler>();
        // A key rotation, a wipe or a reseed holds the loop off while it rewrites what a change is applied into.
        if (scheduler.IsPaused) return new("busy", "This device is busy with another operation. Try again when it has finished.");
        var logger = services.GetRequiredService<ILoggerFactory>().CreateLogger("SyncQuarantine");

        var answered = false;
        foreach (var peer in peers)
        {
            SyncEvent? found = null;
            try
            {
                if (!await scheduler.WithPeerAsync(peer.NodeId, async (client, http, url) =>
                        found = await client.FetchEventAsync(http, url, peer.NodeId, eventId, ct), ct))
                    continue;
                answered = true;
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                logger.LogInformation("Asking {NodeId} for event {EventId} failed ({Type})", peer.NodeId, eventId, ex.GetType().Name);
                continue;
            }
            if (found is null) continue;
            return await ApplyAsync(found, peer, services, quarantine, logger);
        }

        return answered
            ? new("not_found", "No device that answered still has this change in its log.")
            : new("unreachable", "No other device answered. Try again when one is on the network.");
    }

    private static async Task<QuarantineRetryResult> ApplyAsync(SyncEvent evt, WhitelistEntry peer, IServiceProvider services,
        ISyncQuarantineRepository quarantine, ILogger logger)
    {
        try
        {
            var applier = services.GetRequiredService<EventApplier>();
            var result = await services.GetRequiredService<CallerScopeHolder>().RunAsSystemAsync(() =>
                applier.ApplyAsync(evt, new ApplyContext(ReceivedFrom: peer.NodeId, ReceivedSeq: evt.SequenceNum)));
            await SyncEventQuarantine.ClearFailureAsync(quarantine, evt.EventId);
            return result == EventApplyResult.Held
                ? new("held", $"Received from {peer.DisplayName}; it is applied once this device can.")
                : new("applied", $"Received from {peer.DisplayName} and applied.");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Event {EventId} fetched from {NodeId} still does not apply", evt.EventId, peer.NodeId);
            await SyncEventQuarantine.RecordFailureAsync(quarantine, evt.EventId, evt.EventType, evt.NodeId, ex);
            return new("failed", $"Received from {peer.DisplayName}, but it still does not apply: {FailureText.Say(ex)}");
        }
    }
}
