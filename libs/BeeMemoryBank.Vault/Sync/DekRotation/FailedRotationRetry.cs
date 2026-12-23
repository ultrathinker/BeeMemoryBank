using System.Text.Json;
using BeeMemoryBank.Core.Interfaces;
using BeeMemoryBank.Core.Models;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace BeeMemoryBank.Sync.DekRotation;

/// <summary>
/// The rotations of other nodes recorded as failed are tried once more, once at each unlock: an older release recorded a temporary failure
/// (a busy database, a full disk) as final, and nothing retried it, which left the node on the old key for good. Only those this node would
/// apply by itself; one that a later rotation has overtaken is closed instead.
/// </summary>
public static class FailedRotationRetry
{
    public static async Task RunAsync(
        IServiceProvider services, IDbConnectionFactory db, Func<SyncEvent, Task> accept, ILogger logger)
    {
        var states = services.GetRequiredService<IDekRotationStateRepository>();
        var failed = await states.GetByStateAsync(DekRotationState.Failed);
        if (failed.Count == 0) return;

        var nodes = services.GetRequiredService<INodeIdentityRepository>();
        var identity = await nodes.GetAsync();
        if (identity is null) return;
        var events = services.GetRequiredService<IEventLogRepository>();
        var whitelist = services.GetRequiredService<IWhitelistRepository>();

        var commits = new List<(SyncEvent Commit, int Epoch)>();
        foreach (var row in failed)
        {
            if (!Guid.TryParse(row.EventId, out var id) || await events.GetByIdAsync(id) is not { } commit) continue;
            // This node's own rotation is accepted again by its administrator, with the password.
            if (commit.NodeId == identity.NodeId) continue;
            if (!(await DekRotationReasons.DecideAutoApplyAsync(commit, whitelist, db)).Apply) continue;
            if (EpochOf(commit) is { } epoch) commits.Add((commit, epoch));
        }

        foreach (var (commit, epoch) in commits.OrderBy(c => c.Epoch).ThenBy(c => c.Commit.LamportTs))
        {
            var eventId = commit.EventId.ToString();
            // Applying an overtaken rotation would move the vault back to a key it has left.
            if (epoch <= (await nodes.GetAsync())!.DekEpoch)
            {
                await states.UpdateStateAsync(eventId, DekRotationState.Cancelled, "Overtaken by a later key change.");
                continue;
            }
            logger.LogInformation("Trying again the DEK rotation {EventId} from {NodeId} that was recorded as failed", eventId, commit.NodeId);
            // Pending from here on, so that a temporary failure of this attempt is retried like any other.
            await states.UpdateStateAsync(eventId, DekRotationState.Committing);
            try
            {
                await accept(commit);
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Trying the failed DEK rotation {EventId} again did not work", eventId);
            }
        }
    }

    private static int? EpochOf(SyncEvent commit)
    {
        try
        {
            return JsonSerializer.Deserialize<DekRotationCommitPayload>(commit.Payload, new JsonSerializerOptions(JsonSerializerDefaults.Web))
                ?.NewDekEpoch;
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
