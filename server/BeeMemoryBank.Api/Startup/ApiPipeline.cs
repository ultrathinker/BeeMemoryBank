using System.Text.Encodings.Web;
using BeeMemoryBank.Api.Endpoints;
using BeeMemoryBank.Api.McpTools;
using BeeMemoryBank.Api.Models;
using BeeMemoryBank.Api.Services;
using BeeMemoryBank.Core;
using BeeMemoryBank.Core.Interfaces;
using BeeMemoryBank.Core.Services;
using BeeMemoryBank.Hosting.AspNetCore;
using BeeMemoryBank.Storage;
using BeeMemoryBank.Storage.Sqlite;
using BeeMemoryBank.Sync;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace BeeMemoryBank.Api.Startup;

/// <summary>
/// The middleware chain and the endpoint map. Order in <see cref="UseBeeApiPipeline"/> IS the
/// behaviour — each entry says why it sits where it does.
/// </summary>
public static class ApiPipeline
{
    public static void UseBeeApiPipeline(this WebApplication app)
    {
// Error handling FIRST: an exception handler only sees exceptions thrown by middleware AFTER it,
// so every identity/ACL gate below (public surface, rate limit, maintenance, agent auth, caller
// scope, MCP guards) must sit inside its reach — a failure there is a mapped JSON error response,
// not the server default page.
app.UseExceptionHandler(errorApp =>
{
    errorApp.Run(async context =>
    {
        var feature = context.Features.Get<Microsoft.AspNetCore.Diagnostics.IExceptionHandlerFeature>();
        // The type→status pairs live in ExceptionStatusMap so a test can assert them
        // directly, rather than the pairs being reachable only through a request.
        var (statusCode, message) = BeeMemoryBank.Api.Helpers.ExceptionStatusMap.Map(feature?.Error);
        var (code, retryAfter) = BeeMemoryBank.Api.Helpers.ExceptionStatusMap.Details(feature?.Error);
        if (feature?.Error.Data[BeeMemoryBank.Core.Interfaces.IVaultGate.AnswerInstead] is string said) message = said;
        context.Response.StatusCode = statusCode;
        if (retryAfter is { } seconds)
            context.Response.Headers.RetryAfter = seconds.ToString(System.Globalization.CultureInfo.InvariantCulture);
        await context.Response.WriteAsJsonAsync(new ErrorResponse(message, code));
    });
});

// unpublished path should not consume a rate-limit slot or reach agent auth, and until now the
// answer to "what is visible from the internet" lived only in the reverse proxy's configuration.
BeeMemoryBank.Api.Middleware.PublicSurfaceMiddleware.LogStartupState();
app.UseMiddleware<BeeMemoryBank.Api.Middleware.PublicSurfaceMiddleware>();

// Rate limiting for sensitive endpoints (unlock, join) — brute-force protection
app.UseMiddleware<BeeMemoryBank.Api.Middleware.RateLimitMiddleware>();

// A blind node's own limits (2.7): what it may store and move for the mesh — after RateLimit and
// before Maintenance, as in the blind host's own pipeline (BlindNodePipeline). Not a role switch
// read at runtime: a full node never registers the guard, and the middleware passes everything through.
if (app.Services.GetRequiredService<INodeRole>().IsBlind)
    app.UseMiddleware<BeeMemoryBank.Api.Middleware.BlindUsageMiddleware>();

// Maintenance mode — blocks all requests except snapshot restore and session unlock
app.UseMiddleware<BeeMemoryBank.Api.Middleware.MaintenanceMiddleware>();

// A blind node has neither (plan 3.4): agent auth would auto-unlock the session with an agent's
// wrapped DEK — the one thing a blind node must never hold — and with no users or agents there is
// no caller scope to resolve; every request keeps the deny-all default.
var isBlind = app.Services.GetRequiredService<INodeRole>().IsBlind;
if (!isBlind)
{
    // Agent bearer auth (non-blocking, auto-unlock; on a sealed node it opens a closed database through the agent's door, spec 4.6)
    app.UseMiddleware<BeeMemoryBank.Api.Middleware.AgentAuthMiddleware>();

    // A sealed node whose database is closed serves the relay and a short allow-list and answers 503 vault_sealed to the rest, without
    // touching the database (spec 5.6). Right after the agent auth, so an agent's request can open the database first; in front of everything
    // that reads the vault. A plain node, a blind host and an open sealed node pass through.
    app.UseMiddleware<BeeMemoryBank.Api.Middleware.SealedVaultMiddleware>();

    // Who the caller is: a person the Web layer names in X-User-Id is whatever tbl_user says they are right now (role, active flag), never what a
    // header says. After the closed-database gate, because it reads tbl_user; after the agent auth, whose identity it leaves alone; before the
    // caller scope, which builds the folder rules from the identity.
    app.UseMiddleware<BeeMemoryBank.Api.Middleware.CallerIdentityMiddleware>();

    // Ambient caller scope — resolves folder ACL once per request, repos filter reads automatically. The ACL is read from the database, so
    // a request the closed gate lets through (the allow-list, /mcp) keeps the deny-all default instead.
    app.UseWhen(
        ctx => ctx.RequestServices?.GetService<IVaultGate>() is not { IsSealed: true, IsUsable: false },
        branch => branch.UseMiddleware<BeeMemoryBank.Api.Middleware.CallerScopeMiddleware>());
}

// Validate MCP tool/call parameter names. The SDK silently drops unknown args,
// which sends weak models into guess-the-flag loops. We short-circuit with a
// schema-bearing error before the SDK sees the request.
// A blind node has no MCP at all (plan 3.4): neither the server nor these guards are registered.
if (!isBlind)
app.UseWhen(
    ctx => ctx.Request.Path.StartsWithSegments("/mcp"),
    branch =>
    {
        // Identity gate runs first — "are you allowed to talk to MCP at all" is more
        // fundamental than either session state or argument spelling. A keyless caller
        // gets 401 before the MCP SDK ever runs (so it cannot open an MCP session),
        // and a bmbrt_ remote token (scoped to RemoteAuthEndpoints) is rejected here
        // rather than later, with a distinct answer.
        branch.UseMiddleware<BeeMemoryBank.Api.Middleware.McpIdentityGateMiddleware>();
        // Session/identity guard runs second — still handles "unrecognized bee_ key"
        // as a JSON-RPC error (clients depend on the wording for key-rotation detection).
        branch.UseMiddleware<BeeMemoryBank.Api.Middleware.McpSessionGuardMiddleware>();
        branch.UseMiddleware<BeeMemoryBank.Api.Middleware.McpParameterValidationMiddleware>();
    });

if (app.Environment.IsDevelopment())
    app.MapOpenApi();
    }

    public static void MapBeeApiEndpoints(this WebApplication app)
    {
MapHealthAndVersion(app);

// A blind node (plan 3.4) serves only what the mesh needs from a store that cannot read: sync and
// its own /api/blind/* surface. Leaving the rest unmapped — rather than guarding each endpoint —
// is what keeps notes, search, MCP, AI, export, compaction, /api/session/unlock and /api/join off
// in that role, including any endpoint added later.
if (app.Services.GetRequiredService<INodeRole>().IsBlind)
{
    app.MapSyncEndpoints();
    app.MapBlindSeedEndpoints();
    app.MapBlindNodeEndpoints(); // BMB-54: blind status, backups, console, wipe
    app.MapBlindReplicaEndpoint();
    app.MapBlindRestoreEndpoints(); // BMB-53: restore codes, the restore package and events, the claim
    return;
}

app.MapSessionEndpoints();
// Step B: the status of the encrypted database, "Encrypt this node". Mapped where the sealed composition is registered
// (AddSealedVault, Program.cs): a host composed without it has none of these routes and, as before Step B, nothing of them to fail on.
if (app.Services.GetService<BeeMemoryBank.Vault.Sealed.SealMigrationService>() is not null)
    app.MapVaultEndpoints();
app.MapArticleEndpoints();
app.MapTreeEndpoints();
app.MapConceptTagEndpoints();
app.MapFolderEndpoints();
app.MapCopyEndpoints();
app.MapRemoteAuthEndpoints();
app.MapRemoteAccountEndpoints();
app.MapSearchEndpoints();
app.MapKeyEndpoints();
app.MapRecoveryEndpoints();
app.MapBlindRestoreEndpoints();
app.MapRestoreEndpoints();
app.MapWhitelistEndpoints();
app.MapPeerChannelEndpoints();
app.MapAgentEndpoints();
app.MapFavoriteEndpoints();
app.MapBrandingEndpoints();
app.MapUserEndpoints();
app.MapAccountsHomeEndpoints();
app.MapOffboardingEndpoints();   // the removal of a superadmin (release 2.12.0)
app.MapJoinEndpoints();
app.MapInitEndpoints();
app.MapSyncEndpoints();
app.MapSyncActivationEndpoints(); // Step A: readiness and the metadata activation (full nodes only)
app.MapSyncQuarantineEndpoints(); // "try again" for a change this node gave up on (full nodes only)
app.MapBlindReplicaEndpoint();
app.MapBlindNodeManagementEndpoints();
app.MapBlindInviteManagementEndpoints();
app.MapBlindInvitePublicEndpoints();
app.MapBlindLeaveEndpoint();
app.MapBlindPhonePairingEndpoints();
app.MapSnapshotEndpoints();
    app.MapDekRotationEndpoints();
    app.MapNodeIdentityEndpoints();
    app.MapUpdateEndpoints();
    app.MapPreUpdateCopyEndpoints();
app.MapActivityEndpoints();
app.MapCommentEndpoints();
app.MapRestrictionEndpoints();
app.MapRoleEndpoints();
app.MapDownloadEndpoints();
    app.MapMediaEndpoints();
    app.MapVersionEndpoints();
    app.MapObsidianImportEndpoints();
    app.MapBeeImportEndpoints();
    app.MapHardDeleteEndpoints();
    app.MapCompactionEndpoints();
    app.MapAdminEndpoints();
    app.MapSearchMetricsEndpoints();
    app.MapBlindNodeEndpoints(); // BMB-54: blind status, backups, console, wipe
    app.MapAutoUnlockEndpoints();
    app.MapRekeyReportEndpoints();
    app.MapChatEndpoints();
    app.MapDreamEndpoints();
    app.MapMcp("/mcp");
    }

    private static void MapHealthAndVersion(WebApplication app)
    {
app.MapGet("/health", () => Results.Ok(new { status = "ok", timestamp = DateTime.UtcNow }))
   .WithTags("Health");

app.MapGet("/api/version", () =>
{
    var asm = System.Reflection.Assembly.GetExecutingAssembly();
    var location = asm.Location;
    var deployedAt = File.Exists(location)
        ? File.GetLastWriteTimeUtc(location)
        : DateTime.UtcNow;
    // `version` is the compiled-in build version (source of truth for update checks).
    // `deployedAt`/`build` are kept for backward compatibility (older mobile/Maestro readers);
    // `build` is the actual deploy date derived from the running binary's timestamp, not a frozen
    // constant — old readers only need A date, not THE original date.
    return Results.Ok(new { version = BeeMemoryBank.Api.Helpers.AppVersion.Current, deployedAt, build = deployedAt.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture) });
}).WithTags("Health").AllowAnonymous();
    }
}
