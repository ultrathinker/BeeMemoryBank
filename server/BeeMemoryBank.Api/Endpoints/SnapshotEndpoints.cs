using BeeMemoryBank.Api.Helpers;
using BeeMemoryBank.Api.Middleware;
using BeeMemoryBank.Api.Models;
using BeeMemoryBank.Api.Services;
using BeeMemoryBank.Core.Exceptions;
using BeeMemoryBank.Core.Interfaces;
using BeeMemoryBank.Core.Models;
using BeeMemoryBank.Core.Services;
using BeeMemoryBank.Crypto;
using BeeMemoryBank.Storage.Sealed;
using BeeMemoryBank.Sync;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json;

namespace BeeMemoryBank.Api.Endpoints;

public static class SnapshotEndpoints
{
    // By file name when the request names one (a snapshot this node made carries no id in its name),
    // by id otherwise (an uploaded one does). A name that is not a snapshot of this node resolves to null.
    private static string? ResolveSnapshotFile(SnapshotService svc, RestoreInitiationRequest req)
    {
        if (string.IsNullOrWhiteSpace(req.FileName)) return svc.FindSnapshotFileById(req.SnapshotFileId);
        try { return svc.GetSnapshotPath(req.FileName); }
        catch (Exception ex) when (ex is FileNotFoundException or ArgumentException) { return null; }
    }

    public static void MapSnapshotEndpoints(this WebApplication app)
    {
        // Superadmin is attached per-route rather than to the group: /restore/{eventId}/file and
        // /restore/progress below are SkipInternalKey and authenticate as a sync peer (Bearer) or
        // not at all, so a group-wide gate would break them.
        //
        // RequireNonAgent rides along on every one of them: role checks alone no longer stop
        // agent requests — without it a superadmin-owned MCP key could restore, upload or
        // delete a snapshot, i.e. read and replace the whole vault. Same pairing as /api/keys.
        var group = app.MapGroup("/api/snapshots").WithTags("Snapshots").RequireInternalKey();

        group.MapGet("/", (SnapshotService svc, HttpContext ctx) =>
        {
            return Results.Ok(svc.List());
        }).RequireSuperadmin().RequireNonAgent();

        group.MapPost("/", async (SnapshotService svc, SessionService session, HttpContext ctx, IAuditLogRepository auditRepo) =>
        {
            // Creating a snapshot is an expensive VACUUM INTO + tar/gzip operation; without the
            // role gate above, any authenticated User could DoS the disk.
            if (!session.IsUnlocked)
                return Results.Json(new ErrorResponse("Session is locked"), statusCode: 403);

            // filterSecrets: false — this is a BACKUP of this node, not a package for a peer.
            // Every other backup call site says so explicitly (DEK rotation, compaction, the
            // pre-restore and pre-update backups); this one relied on the default, and when a
            // refactor flipped that default to `true` it silently started producing snapshots with
            // tbl_user, tbl_key_slot, tbl_node_identity and tbl_sync_position DROPPED — which
            // restore cannot consume (it fails on the first DELETE against a table that is no
            // longer there) and which would not carry the accounts back even if it could.
            // A client that goes away ends the work (the archive is written to a temp name and removed on cancellation): a hung write does not hold the lease for good.
            var info = await svc.CreateAsync(filterSecrets: false, ct: ctx.RequestAborted);
            var actor = ctx.Request.Headers["X-User-Id"].FirstOrDefault() ?? "system";
            await auditRepo.LogAsync("snapshot", info.FileName, "snapshot_created", "web", $"Snapshot created by user {actor}");
            return Results.Created($"/api/snapshots/{info.FileName}", info);
        }).RequireSuperadmin().RequireNonAgent()
            .SingleFlight("snapshot-create", "Creating a snapshot");

        group.MapGet("/{fileName}/download", async (string fileName, SnapshotService svc, SessionService session, HttpContext ctx, IAuditLogRepository auditRepo) =>
        {
            // Snapshots contain the encrypted DB (incl. wrapped DEKs and key slots). Even though
            // contents are at rest under master-DEK encryption, exfil enables offline brute-force
            // against weak passwords — hence the superadmin gate on this route.
            if (!session.IsUnlocked)
                return Results.Json(new ErrorResponse("Session is locked"), statusCode: 403);

            try
            {
                var filePath = svc.GetSnapshotPath(fileName);
                // A copy of the whole encrypted vault leaves the node: who took which file is on record before the first byte is sent.
                var actor = ctx.Request.Headers["X-User-Id"].FirstOrDefault() ?? "system";
                await auditRepo.LogAsync("snapshot", Path.GetFileName(filePath), "snapshot_downloaded", "web", $"Snapshot downloaded by user {actor}");
                return Results.File(filePath, "application/gzip", Path.GetFileName(fileName));
            }
            catch (FileNotFoundException)
            {
                return Results.NotFound(new ErrorResponse($"Snapshot {fileName} not found"));
            }
            catch (ArgumentException)
            {
                return Results.BadRequest(new ErrorResponse("Invalid snapshot file name"));
            }
        }).RequireSuperadmin().RequireNonAgent();

        group.MapPost("/restore", async (RestoreSnapshotRequest req, SnapshotService svc, SessionService session,
            MaintenanceModeService maintenance, HttpContext ctx, ILogger<Program> logger, IAuditLogRepository auditRepo) =>
        {
            var actor = ctx.Request.Headers["X-User-Id"].FirstOrDefault() ?? "system";

            // The mode is named by the request and checked here, before the password is looked at:
            // the dialog's choice is not the only gate. A mode this route does not serve (the
            // network one has its own route and its own checks) or one nobody defined is refused,
            // and the refusal is on the record.
            if (!SnapshotRestoreModes.TryResolveLocal(req.Mode, req.StandaloneMode, out var mode, out var refusal))
            {
                await auditRepo.LogAsync("snapshot", req.FileName, "snapshot_restore_refused", "web",
                    $"Mode={req.Mode}, by user {actor}: {refusal}");
                return Results.BadRequest(new ErrorResponse(refusal!));
            }

            // A node whose database is not encrypted takes no restore (BMB-306): refused before anything is done - no password check, no audit entry
            // of a started restore, no safety backup, no change to the session. RestoreAsync refuses it again; this is the same refusal, just early.
            try { svc.RequireEncryptedNodeForRestore(); }
            catch (RestoreRefusedException ex)
            {
                await auditRepo.LogAsync("snapshot", req.FileName, "snapshot_restore_refused", "web", $"Mode={mode}, by user {actor}: {ex.Message}");
                return Results.BadRequest(new ErrorResponse(ex.Message));
            }

            // Re-authenticate. Only unlock the shared session when it is actually locked — an
            // encrypted snapshot needs the master DEK to apply, and the restore path locks again
            // when it is done. Calling UnlockAsync unconditionally (as this used to) also fired the
            // post-unlock catch-up tasks on an already-open vault for no reason.
            var unlockOk = session.IsUnlocked
                ? await session.VerifyMasterPasswordAsync(req.MasterPassword)
                : await session.UnlockAsync(req.MasterPassword);
            if (!unlockOk)
            {
                await auditRepo.LogAsync("snapshot", req.FileName, "snapshot_restore_refused", "web",
                    $"Mode={mode}, by user {actor}: wrong master password");
                return Results.Json(new ErrorResponse("Invalid master password"), statusCode: 403);
            }

            // A removal of a superadmin that is still open (the service refuses it too): said before a safety backup is made for nothing.
            try { svc.RequireNoOpenRemoval(); }
            catch (RestoreRefusedException)
            {
                const string why = LocalRestoreCarryOver.OpenRemovalMessage;
                await auditRepo.LogAsync("snapshot", req.FileName, "snapshot_restore_refused", "web", $"Mode={mode}, by user {actor}: {why}");
                return Results.BadRequest(new ErrorResponse(why));
            }

            // Audit the intent BEFORE we touch the DB. Restore replaces the
            // entire vault — including tbl_audit_log itself — so a post-action
            // log entry can be wiped out by the very operation it describes.
            // Logging up-front means at least the "started" record survives in
            // any later snapshot taken from the pre-restore state.
            await auditRepo.LogAsync("snapshot", req.FileName, "snapshot_restore_started", "web",
                $"Mode={mode}, backupFirst={req.CreateBackupFirst}, by user {actor}");

            string? backupFileName = null;
            var restored = false;
            var warnings = new List<string>();
            try
            {
                maintenance.Enter("Restoring from snapshot...");

                // The session stays UNLOCKED across both steps below, and is locked afterwards in
                // the finally. Locking here (as this used to) broke the two things that follow, in
                // ways that only show up on the paths nobody exercises in a test:
                //   • CreateAsync encrypts the snapshot DB only while the session is unlocked, so
                //     the pre-restore safety backup — a full copy of the vault — was written to
                //     disk in the clear.
                //   • RestoreAsync → DecryptDbIfNeededAsync throws outright on an encrypted
                //     snapshot when the session is locked, and CreateAsync encrypts by default —
                //     so restoring an ordinary admin-made snapshot could not succeed at all.
                // Locking AFTER is still required: the restore swaps the database file, and the
                // master DEK held in memory belongs to the vault that was just replaced.

                if (req.CreateBackupFirst)
                {
                    // filterSecrets: false — the whole point of this copy is to be restorable if
                    // the restore below goes wrong, and a filtered snapshot is neither restorable
                    // nor complete. Matches the pre-restore backup RestoreInitiatorService takes.
                    logger.LogInformation("Creating backup snapshot before restore");
                    var backup = await svc.CreateAsync(filterSecrets: false, ct: ctx.RequestAborted);
                    backupFileName = backup.FileName;
                    logger.LogInformation("Backup created: {FileName}", backupFileName);
                }

                logger.LogInformation("Starting restore from {FileName} (mode {Mode})", req.FileName, mode);
                // Only the standalone restore is served here (release 2.12, plan R2: keep-identity is refused above).
                var outcome = await svc.RestoreAsync(req.FileName, masterPassword: req.MasterPassword, ct: ctx.RequestAborted);
                restored = true;
                warnings.AddRange(outcome.Warnings ?? []);
                logger.LogInformation("Restore completed successfully");

                // The database on disk is the restored one now, so this entry belongs to the node's
                // new life; the "started" entry above lives on in the pre-restore backup. Never let
                // the record decide the outcome of a restore that has already been done.
                try
                {
                    await auditRepo.LogAsync("snapshot", req.FileName, "snapshot_restored", "web",
                        outcome.Standalone
                            ? $"Mode={mode}, new node id {outcome.NewNodeId}, backup {backupFileName ?? "none"}, by user {actor}"
                            : $"Mode={mode}, backup {backupFileName ?? "none"}, by user {actor}");
                }
                catch (Exception ex)
                {
                    logger.LogWarning(ex, "Could not record the completed restore in the audit log");
                }

                return Results.Ok(new
                {
                    success = true,
                    backupFileName,
                    mode,
                    newNodeId = outcome.NewNodeId,
                    nodeName = outcome.NodeDisplayName,
                    warnings
                });
            }
            catch (Exception ex) when (ex is NotEnoughMemoryException or InsufficientDiskSpaceException or SnapshotContainerException)
            {
                // The refusals that have a status and a machine-readable code of their own in ExceptionStatusMap: not enough memory for the image, not enough room on
                // the disk (507, the NODE's fault), and a snapshot whose database cannot be opened (400 bad_snapshot, the file's). They derive from
                // InvalidOperationException, so they must be caught before the arm below (which answers every such exception 400 without a code).
                logger.LogWarning(ex, "Restore refused for {FileName} ({Code})", req.FileName, ExceptionStatusMap.Details(ex).Code);
                await auditRepo.LogAsync("snapshot", req.FileName, "snapshot_restore_refused", "web",
                    $"Mode={mode}, by user {actor}: {ex.Message}");
                var (status, message) = ExceptionStatusMap.Map(ex);
                var (code, _) = ExceptionStatusMap.Details(ex);
                return Results.Json(new ErrorResponse(backupFileName != null ? $"{message} (A backup was saved as {backupFileName}.)" : message, code), statusCode: status);
            }
            catch (Exception ex) when (ex is InvalidOperationException or ArgumentException)
            {
                // Our own pre-flight refusals — wrong archive shape, no database inside, not enough
                // disk space — carry an operator-facing explanation and a way forward. Folding them
                // into the generic 500 below answered "check server logs" for the one class of
                // failure the operator can actually act on without a shell on the server.
                logger.LogWarning(ex, "Restore refused for {FileName}", req.FileName);
                await auditRepo.LogAsync("snapshot", req.FileName, "snapshot_restore_refused", "web",
                    $"Mode={mode}, by user {actor}: {ex.Message}");
                return Results.BadRequest(new ErrorResponse(backupFileName != null
                    ? $"{ex.Message} (A backup was saved as {backupFileName}.)"
                    : ex.Message));
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Restore failed for {FileName}", req.FileName);
                return Results.Json(
                    new ErrorResponse(backupFileName != null
                        ? $"Restore failed. A backup was saved as {backupFileName}. Check server logs for details."
                        : "Restore failed. No backup was created. Check server logs for details."),
                    statusCode: 500);
            }
            finally
            {
                // Whatever happened, do not carry the old vault's key into whatever is on disk now.
                try { session.Lock(); }
                catch (Exception ex) when (restored)
                {
                    // Into the answer already made, which is sent after this: the restore is done and says so.
                    logger.LogError(ex, "The node could not lock itself after a restore");
                    warnings.Add("The node could not lock itself after the restore. Restart it.");
                }
                finally { maintenance.Exit(); }
            }
        }).RequireSuperadmin().RequireNonAgent()
            .SingleFlight("snapshot-restore", "A restore of this node");

        group.MapDelete("/{fileName}", async (string fileName, SnapshotService svc, SessionService session, HttpContext ctx, IAuditLogRepository auditRepo) =>
        {
            if (!session.IsUnlocked)
                return Results.Json(new ErrorResponse("Session is locked"), statusCode: 403);

            if (!svc.Delete(fileName))
                return Results.NotFound(new ErrorResponse($"Snapshot {fileName} not found"));

            var actor = ctx.Request.Headers["X-User-Id"].FirstOrDefault() ?? "system";
            await auditRepo.LogAsync("snapshot", fileName, "snapshot_deleted", "web", $"Snapshot deleted by user {actor}");
            return Results.NoContent();
        }).RequireSuperadmin().RequireNonAgent();

        group.MapPost("/upload", async (
            HttpRequest request,
            SnapshotService svc,
            SessionService session,
            HttpContext ctx,
            ILogger<Program> logger,
            IAuditLogRepository auditRepo) =>
        {
            if (!session.IsUnlocked) return Results.Json(new ErrorResponse("Session is locked"), statusCode: 403);

            // Read part by part: a form read as a whole keeps its files in the system's temporary folder, and this file is the vault.
            if (!MediaTypeHeaderValue.TryParse(request.ContentType, out var contentType)
                || !contentType.MediaType.Equals("multipart/form-data", StringComparison.OrdinalIgnoreCase)
                || HeaderUtilities.RemoveQuotes(contentType.Boundary).Value is not { Length: > 0 } boundary)
                return Results.BadRequest(new { error = "Expected multipart/form-data" });

            try
            {
                var parts = new MultipartReader(boundary, request.Body);
                while (await parts.ReadNextSectionAsync(ctx.RequestAborted) is { } part)
                {
                    if (!ContentDispositionHeaderValue.TryParse(part.ContentDisposition, out var disposition)
                        || !(disposition.FileName.HasValue || disposition.FileNameStar.HasValue))
                        continue;
                    var name = HeaderUtilities.RemoveQuotes(disposition.FileNameStar.HasValue ? disposition.FileNameStar : disposition.FileName).Value ?? "";
                    var response = await svc.SaveUploadedAsync(part.Body);
                    var actor = ctx.Request.Headers["X-User-Id"].FirstOrDefault() ?? "system";
                    await auditRepo.LogAsync("snapshot", name, "snapshot_uploaded", "web",
                        $"Snapshot uploaded ({response.FileSizeBytes} bytes) by user {actor}");
                    return Results.Ok(response);
                }

                return Results.BadRequest(new { error = "No file provided" });
            }
            catch (BadHttpRequestException ex)
            {
                // The server's own refusal of the request (too large a body among them), met while the file was read.
                return Results.StatusCode(ex.StatusCode);
            }
            catch (InvalidDataException)
            {
                return Results.BadRequest(new ErrorResponse("The upload could not be read."));
            }
            catch (InvalidOperationException ex)
            {
                // SaveUploadedAsync throws InvalidOperationException when the manifest signature
                // claims a trusted originator but doesn't verify against their pubkey, or when
                // the signature blob is unreadable. Treat as 400 (bad upload), not 500.
                logger.LogWarning("Snapshot upload rejected: {Reason}", ex.Message);
                return Results.BadRequest(new ErrorResponse(ex.Message));
            }
        })
        .RequireSuperadmin().RequireNonAgent()
        .DisableAntiforgery()
        .WithName("UploadSnapshot")
            .SingleFlight("snapshot-upload", "A snapshot upload");

        group.MapPost("/restore-network", async (
            RestoreInitiationRequest req,
            SnapshotService snapshotSvc,
            RestoreInitiatorService restoreSvc,
            SessionService session,
            INodeIdentityRepository nodeRepo,
            ILamportClock clock,
            IEventLogRepository eventLogRepo,
            IAuditLogRepository auditRepo,
            Microsoft.Extensions.Hosting.IHostApplicationLifetime lifetime,
            HttpContext ctx,
            ILogger<Program> logger) =>
        {
            var actor = ctx.Request.Headers["X-User-Id"].FirstOrDefault() ?? "system";
            if (!session.IsUnlocked) return Results.Json(new ErrorResponse("Session is locked"), statusCode: 403);
            if (req.Mode != RestoreMode.NetworkWide) return Results.BadRequest("Use /restore for standalone");

            // The Admin page re-asks for the master password before it starts this — a restore for the
            // whole network replaces the content of every node that accepts it. Only the session is
            // verified, never unlocked, so a wrong password costs nothing but the refusal.
            if (req.MasterPassword is not null && !await session.VerifyMasterPasswordAsync(req.MasterPassword))
            {
                await auditRepo.LogAsync("snapshot", req.FileName ?? req.SnapshotFileId.ToString(), "snapshot_restore_refused", "web",
                    $"Mode={SnapshotRestoreModes.Network}, by user {actor}: wrong master password");
                return Results.Json(new ErrorResponse("Invalid master password"), statusCode: 403);
            }

            // Step A (docs/design/step-a-spec.md 6.8): not while changes received here wait to be applied.
            if (await restoreSvc.InitiationRefusalAsync() is { } refusal)
                return Results.Json(new ErrorResponse(refusal), statusCode: StatusCodes.Status409Conflict);

            var filePath = ResolveSnapshotFile(snapshotSvc, req);
            if (filePath == null || !File.Exists(filePath))
                return Results.NotFound(new { error = "Snapshot file not found" });

            var identity = await nodeRepo.GetAsync();
            if (identity == null) return Results.BadRequest("Node identity not found");

            // On the record before anything is distributed: peers act on the event appended below.
            await auditRepo.LogAsync("snapshot", Path.GetFileName(filePath), "snapshot_restore_started", "web",
                $"Mode={SnapshotRestoreModes.Network}, by user {actor}");

            var evtId = Guid.NewGuid();
            var pendingDir = Path.Combine(snapshotSvc.SnapshotsDir, "restore-pending");
            Directory.CreateDirectory(pendingDir);
            var destPath = Path.Combine(pendingDir, $"{evtId}.bin");

            // CRITICAL: rebuild snapshot with secrets filtered out before distributing to peers.
            // Distributing the original file would leak the originator's identity (Ed25519 private key,
            // wrapped Master DEK, user records) to every peer that accepts the restore — and via
            // distributed seeding to every peer that downloads from them.
            await snapshotSvc.CreateFilteredVariantAsync(filePath, destPath);

            var fi = new FileInfo(destPath);
            string hash;
            await using (var stream = File.OpenRead(destPath))
            {
                var hashBytes = await SHA256.HashDataAsync(stream);
                hash = Convert.ToHexStringLower(hashBytes);
            }

            var payload = new RestoreNetworkEventPayload(
                SnapshotHash: hash,
                RestorePointTs: DateTime.UtcNow.ToString("O"),
                FileSizeBytes: fi.Length,
                ExpiresAt: DateTime.UtcNow.AddDays(30).ToString("O"),
                SourceUrl: Environment.GetEnvironmentVariable("BMB_API_URL") ?? "http://localhost:5300",
                FilterSecrets: true
            );

            var evt = new SyncEvent
            {
                EventId = evtId,
                NodeId = identity.NodeId,
                LamportTs = clock.Tick(),
                EventType = EventTypes.RestoreNetwork,
                Payload = JsonSerializer.Serialize(payload, new JsonSerializerOptions { DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull }),
                ProtocolVersion = 1,
                CreatedAt = DateTime.UtcNow
            };

            // Signed and logged inside the event-write gate, with the key of that moment (an identity re-key quiesces the gate).
            using var restoreWriteGate = await EventWriteGate.Instance.EnterAsync();
            using var restoreOwnerFlow = EventWriteGate.EnterOwnerFlow();
            identity = await nodeRepo.GetAsync() ?? identity;
            var sigPayload = EventSignature.BuildPayload(evt);
            var masterDek = session.GetMasterDek();
            try
            {
                evt.Signature = NodeIdentityVault.SignWithIdentity(
                    identity.Ed25519PrivateKey, identity.Ed25519PrivateKeyIV, identity.Ed25519PrivateKeyV,
                    identity.NodeId, masterDek, sigPayload);
            }
            finally
            {
                Array.Clear(masterDek);
            }

            await eventLogRepo.AppendAsync(evt);

            // The lease of this route is the claim on "a restore of this node". The request answers 202 at once and the restore goes on in the background, so the
            // lease goes with the background work and is given back when that work is over, whichever way it ends (BMB-311): a second request meanwhile is
            // refused with 409 here, before it can append a second restore event.
            // The work is tracked by the service and linked to the application's stopping token (a node that shuts down cancels it before it replaces anything), and the
            // lease is given back when the work is over: done, failed or cancelled - never earlier, and with no timer.
            var lease = ctx.DetachSingleFlightLease();
            try
            {
                restoreSvc.StartBackground(token => restoreSvc.AcceptRestoreAsync(evt.EventId.ToString(), payload, evt, token), lifetime.ApplicationStopping, lease);
            }
            catch
            {
                lease.Dispose();
                throw;
            }

            return Results.Accepted(value: new { eventId = evt.EventId.ToString(), mode = SnapshotRestoreModes.Network });
        })
        .RequireSuperadmin().RequireNonAgent()
        .WithName("InitiateNetworkRestore")
            .SingleFlight("snapshot-restore", "A restore of this node");

        group.MapGet("/restore/{eventId}/file", async (
            string eventId,
            SnapshotService snapshotSvc,
            IWhitelistRepository whitelistRepo,
            HttpContext ctx,
            INodeIdentityRepository nodeRepo,
            IEventLogRepository eventLogRepo,
            SyncTokenStore tokenStore,
            ILogger<Program> logger) =>
        {
            // Use the same Bearer-token auth as the rest of /api/sync (challenge-response).
            // The X-BMB-Node-Id header is trivially spoofable; tokens are issued by /api/sync/authenticate
            // only after successful Ed25519 signature verification, so they bind a real whitelisted peer.
            var authHeader = ctx.Request.Headers.Authorization.FirstOrDefault();
            if (authHeader == null || !authHeader.StartsWith("Bearer ", StringComparison.Ordinal))
                return Results.Unauthorized();
            var token = authHeader["Bearer ".Length..];
            if (await tokenStore.ValidateActivePeerAsync(token, whitelistRepo) is null)
                return Results.Unauthorized();

            if (!Guid.TryParse(eventId, out var eventIdGuid)) return Results.BadRequest();

            // SECURITY: only serve files that correspond to a real RESTORE_NETWORK event in our log
            // and only from the dedicated restore-pending directory. Searching the full snapshots dir
            // (or scanning by substring) would let any whitelisted peer enumerate / exfiltrate
            // unrelated local snapshots — including pre-restore backups containing originator identity.
            var pendingPath = Path.Combine(snapshotSvc.SnapshotsDir, "restore-pending", $"{eventIdGuid}.bin");
            if (!File.Exists(pendingPath))
                return Results.NotFound();

            // Verify the eventId actually corresponds to an event we have in the log. Without
            // this check, any leftover .bin in restore-pending could be served indefinitely.
            // (Event type is implicitly RESTORE_NETWORK because only restore code writes to
            // restore-pending/<eventId>.bin.)
            if (!await eventLogRepo.ExistsAsync(eventIdGuid))
                return Results.NotFound();

            // We expose SHA256(file) as a header for clients that want to verify before downloading.
            // The signature header was dropped in commit baa0773 because integrity is already
            // proven by payload.SnapshotHash inside the originator-signed RESTORE_NETWORK event.
            // Signing here would require an unlocked session for every file serve — fragile —
            // and adds nothing on top of the originator hash check. Hash-only is correct.
            byte[] hashBytes;
            await using (var hashStream = File.OpenRead(pendingPath))
                hashBytes = await SHA256.HashDataAsync(hashStream);
            ctx.Response.Headers["X-BMB-Snapshot-Sha256"] = Convert.ToHexStringLower(hashBytes);

            return Results.File(pendingPath, "application/octet-stream", enableRangeProcessing: true);
        })
        .WithName("ServeRestoreFile")
        .WithMetadata(new SkipInternalKey());

        group.MapGet("/restore/progress", (RestoreInitiatorService restoreSvc, HttpContext ctx) =>
        {
            // This endpoint is intentionally reachable from the locked Login screen, so it cannot
            // require InternalKey (Web proxy adds the header, but we want to support direct calls
            // from the splash UI). Return only the minimum information: bucket the step into a
            // coarse status and strip the eventId / error text so an unauth observer cannot
            // fingerprint the node or read filesystem paths leaked through exception messages.
            var p = restoreSvc.GetProgress();
            string status = p.CurrentStep switch
            {
                RestoreFlowStep.Idle => "idle",
                RestoreFlowStep.Completed => "completed",
                RestoreFlowStep.Failed => "failed",
                RestoreFlowStep.NeedsAdminDecision => "needs_admin",
                RestoreFlowStep.Cancelled => "cancelled",
                _ => "in_progress"
            };
            // For authenticated callers (Web proxy presents X-Internal-Key) we expose the full
            // progress payload so the admin's polling loop can render percentage + error.
            if (InternalKeyValidator.Validate(ctx))
                return Results.Ok(p);
            return Results.Ok(new
            {
                status,
                percentage = p.PercentageComplete,
                requiresMasterPassword = p.RequiresMasterPassword
            });
        })
        .WithName("GetRestoreProgress")
        .WithMetadata(new SkipInternalKey());

        group.MapPost("/restore/continue-without-backup", async (
            RestoreContinueWithoutBackupRequest req,
            RestoreInitiatorService restoreSvc,
            IHostApplicationLifetime lifetime,
            HttpContext ctx,
            ILogger<Program> logger) =>
        {
            try
            {
                await restoreSvc.StartContinueWithoutBackupAsync(req.EventId.ToString(), req.MasterPassword, lifetime.ApplicationStopping);
                return Results.Accepted();
            }
            catch (UnauthorizedAccessException)
            {
                return Results.Unauthorized();
            }
            catch (Exception ex)
            {
                logger.LogWarning("Restore continue-without-backup failed for event {EventId}: {ExceptionType}", req.EventId, ex.GetType().Name);
                return Results.BadRequest(new ErrorResponse("Restore continuation failed. Check server logs for details."));
            }
        })
        .RequireSuperadmin().RequireNonAgent()
        .WithName("ContinueWithoutBackup");

        group.MapPost("/restore/cancel", async (
            [FromQuery] string eventId,
            RestoreInitiatorService restoreSvc,
            SessionService session,
            HttpContext ctx) =>
        {
            // Note: do NOT require session.IsUnlocked here — sessions are intentionally locked
            // throughout maintenance/restoration mode (see RestoreInitiatorService.AcceptRestoreAsync),
            // so the cancel endpoint must remain reachable from the locked Login screen.
            if (!Guid.TryParse(eventId, out _))
                return Results.BadRequest(new ErrorResponse("eventId must be a valid GUID"));
            await restoreSvc.CancelAsync(eventId);
            return Results.Ok();
        })
        .RequireSuperadmin().RequireNonAgent()
        .WithName("CancelRestore");
    }
}
