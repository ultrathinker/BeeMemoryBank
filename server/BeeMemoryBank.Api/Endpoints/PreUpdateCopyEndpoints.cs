using BeeMemoryBank.Api.Helpers;
using BeeMemoryBank.Api.Services;
using BeeMemoryBank.Vault.Upgrade;

namespace BeeMemoryBank.Api.Endpoints;

/// <summary>What the Admin page says about the copy of the database taken before an update (<see cref="PreUpdateCopy"/>).</summary>
public static class PreUpdateCopyEndpoints
{
    public static void MapPreUpdateCopyEndpoints(this WebApplication app)
    {
        // failure is null when the last copy was made, or none was due; last is null when there is no copy.
        app.MapGet("/api/node/pre-update-copy", (SnapshotService snapshots) => Results.Ok(new
            {
                failure = PreUpdateCopy.ReadFailure(snapshots.DataPath),
                last = PreUpdateCopy.ReadLast(snapshots.DataPath),
            }))
            .WithTags("NodeUpdate")
            .RequireInternalKey().RequireSuperadmin().RequireNonAgent();

        app.MapPost("/api/node/pre-update-copy/dismiss", (SnapshotService snapshots) =>
                PreUpdateCopy.DismissFailure(snapshots.DataPath) ? Results.Ok() : Results.StatusCode(StatusCodes.Status500InternalServerError))
            .WithTags("NodeUpdate")
            .RequireInternalKey().RequireSuperadmin().RequireNonAgent();
    }
}
