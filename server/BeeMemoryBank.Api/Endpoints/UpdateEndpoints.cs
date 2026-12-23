using BeeMemoryBank.Api.Helpers;
using BeeMemoryBank.Api.Models;
using BeeMemoryBank.Api.Services;

namespace BeeMemoryBank.Api.Endpoints;

/// <summary>
/// /node/update/* — what the desktop app asks its own node around an update. The app installs the update itself (Velopack); the node does
/// not check, download or apply one. Internal-key-gated, superadmin-only, never an agent.
/// </summary>
public static class UpdateEndpoints
{
    public static void MapUpdateEndpoints(this WebApplication app)
    {
        // RequireNonAgent for the same reason as /api/dek-rotation: the header compare this
        // replaces was never satisfiable by an agent request, and handing the open vault over
        // on its owner's behalf is not a capability an MCP key should gain.
        var group = app.MapGroup("/node/update").WithTags("NodeUpdate")
            .RequireInternalKey().RequireSuperadmin().RequireNonAgent();

        // GET /node/update/status — the desktop app asks before it switches profiles. No update runs inside the node, so it is always idle.
        group.MapGet("/status", () => Results.Ok(new UpdateProgressResponse(UpdateFlowStep.Idle, null, 0, null, null, null)));

        // POST /node/update/unlock-handoff — called by the desktop app right before it stops the
        // node to apply an update: keeps the vault open across that restart so the user is not
        // asked for the password again (UpdateUnlockHandoff). 204 when written, 409 when the vault
        // is locked (nothing to hand over), 404 where the OS has no secret store (the handoff is
        // not registered there: Linux, Docker, a blind node). Reaches the API only through the
        // front's loopback-only /node/update route with the tray's internal key.
        group.MapPost("/unlock-handoff", async (HttpContext ctx) =>
        {
            var handoff = ctx.RequestServices.GetService<BeeMemoryBank.Infrastructure.OsAutoUnlock.UpdateUnlockHandoff>();
            if (handoff is not { IsSupported: true }) return Results.NotFound();
            return await handoff.WriteAsync()
                ? Results.NoContent()
                : Results.Json(new ErrorResponse("The vault is locked; there is nothing to hand over."), statusCode: 409);
        });
    }
}
