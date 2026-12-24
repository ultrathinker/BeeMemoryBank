using BeeMemoryBank.Api.Helpers;
using BeeMemoryBank.Api.Models;
using BeeMemoryBank.Api.Services;
using BeeMemoryBank.Api.Services.Recovery;
using BeeMemoryBank.Core.Exceptions;
using BeeMemoryBank.Core.Interfaces;
using BeeMemoryBank.Core.Models;
using BeeMemoryBank.Core.Services;
using BeeMemoryBank.Infrastructure.OsAutoUnlock;
using BeeMemoryBank.Storage.PreUnlock;
using BeeMemoryBank.Infrastructure.Secrets;
using Microsoft.AspNetCore.Mvc;

namespace BeeMemoryBank.Api.Endpoints;

public static class SessionEndpoints
{
    /// <summary>The one answer to every refused recovery-key reset; the Web page shows it verbatim.</summary>
    internal const string RecoverAccessRefusal = "The username or the recovery key is not correct.";

    /// <summary>The one answer of a closed sealed node to a login that opened nothing (docs/design/step-b-spec.md 4.5): no oracle for names or roles.</summary>
    private static IResult SealedLoginRefusal() => Results.Json(
        new ErrorResponse("Invalid password, or this server is locked: only an administrator can open it.", "session_locked_or_invalid"), statusCode: 401);

    /// <summary>503 <c>vault_busy</c> while a closed database is held for a file copy (spec 5.10): no door is used, no boot-store row is written.</summary>
    private static IResult BusyAnswer() => new BusyResult();

    private sealed class BusyResult : IResult
    {
        public async Task ExecuteAsync(HttpContext httpContext)
        {
            httpContext.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
            httpContext.Response.Headers.RetryAfter = "5";
            await httpContext.Response.WriteAsJsonAsync(
                new ErrorResponse("This node is being backed up for a few seconds: try again shortly.", "vault_busy"));
        }
    }

    /// <summary>
    /// The database is being opened by somebody else's sign-in. That is over in a moment as a rule and is waited for; after an update, with
    /// the copy and the migrations, it can take long, and then the caller is told (no attempt is used up).
    /// </summary>
    private static async Task WaitForAnotherOpeningAsync(SessionService session)
    {
        for (var tenth = 0; session.IsBeingOpenedByAnUnlock; tenth++)
        {
            if (tenth == 50)
                throw new VaultBusyException("Another sign-in is opening the database (after an update this takes a while). Sign in again in a minute.");
            await Task.Delay(100);
        }
    }

    public static void MapSessionEndpoints(this WebApplication app)
    {
        // Clear any cached protected-article passphrases the instant the vault
        // locks, from ANY call site — not just the /lock handler below. SessionService.Locked
        // fires for node reset, snapshot/network restore, and the shutdown hook too, and all of
        // them equally invalidate a cached passphrase (it was only ever "trustworthy" for as
        // long as the session that verified it stayed unlocked). This runs once at startup,
        // for the lifetime of the singleton SessionService/ProtectedUnlockCache pair.
        var lockSubscriptionSession = app.Services.GetRequiredService<SessionService>();
        var unlockCacheForLockSubscription = app.Services.GetRequiredService<ProtectedUnlockCache>();
        lockSubscriptionSession.Locked += unlockCacheForLockSubscription.Clear;

        var group = app.MapGroup("/api/session").WithTags("Session").RequireInternalKey();

        group.MapPost("/unlock", async (UnlockRequest req, SessionService session, [FromServices] IVaultGate? gate, [FromServices] BeeMemoryBank.Api.Services.AutoSealService? autoSeal) =>
        {
            // A closed database held for a file copy is not unlocked, not even to look at the password (spec 5.10).
            if (gate is { IsHeld: true }) return BusyAnswer();
            var success = await session.UnlockAsync(req.Password);
            if (!success)
                return Results.Json(new ErrorResponse("Invalid password"), statusCode: 401);

            // An old plain database encrypts itself after the unlock; one attempt per unlock, in the background.
            autoSeal?.Trigger();

            var migratedSynthetic = session.LastMigrationResult?.Migrated == true
                ? session.LastMigrationResult!.SyntheticAdminUsername
                : null;
            return Results.Ok(new UnlockResponse(true, migratedSynthetic));
        }).RequireNonAgent().WithMetadata(new SkipInternalKey());

        group.MapPost("/login", async (LoginRequest req, SessionService session, UserService userService, IUserRepository userRepo, RecoveryTriggers recovery,
            RecoveryAccessState recoveryAccess, IWhitelistRepository whitelistRepo, IEventLogger eventLogger, [FromServices] IVaultGate? gate,
            [FromServices] BeeMemoryBank.Api.Services.AutoSealService? autoSeal) =>
        {
            if (string.IsNullOrWhiteSpace(req.Username) || string.IsNullOrWhiteSpace(req.Password))
                return Results.Json(new ErrorResponse("Username and password are required"), statusCode: 400);

            // A sealed node whose database is closed has no user table to read (docs/design/step-b-spec.md 4.5): the password alone opens it,
            // and the user name is checked afterwards. A wrong password, a non-superadmin's password and an unknown user all get the same answer.
            var openedByThisLogin = false;
            int? openedSlotId = null;
            if (gate is { IsSealed: true, IsUsable: false })
            {
                if (gate.IsHeld) return BusyAnswer();
                await WaitForAnotherOpeningAsync(session);
            }
            if (gate is { IsSealed: true, IsUsable: false })
            {
                var openResult = await session.OpenSessionForLoginAsync(req.Password);
                if (!openResult.Unlocked) return SealedLoginRefusal();
                openedByThisLogin = true;
                openedSlotId = openResult.OpenedSlotId;
            }

            var allUsers = await userRepo.ListActiveAsync();
            if (allUsers.Count == 0)
            {
                // Legacy-node bootstrap path: nodes upgraded from before Phase A1/A2 have a legacy
                // "password" key slot but no users in tbl_user yet. Trying to Unlock with the
                // entered password triggers LegacyPasswordSlotMigrationService, which promotes
                // the legacy slot to a "user" slot bound to a freshly-created synthetic admin.
                // We then return a LoginResponse for that synthetic user.
                // Wrong password → unlock fails → generic 401 like normal failed login.
                var unlocked = await session.UnlockAsync(req.Password);
                if (!unlocked)
                    return Results.Json(new ErrorResponse("Invalid username or password"), statusCode: 401);

                var migration = session.LastMigrationResult;
                if (migration?.Migrated == true && migration.SyntheticAdminUsername != null)
                {
                    var synthUser = await userRepo.GetByUsernameAsync(migration.SyntheticAdminUsername);
                    if (synthUser != null)
                    {
                        autoSeal?.Trigger();
                        return Results.Ok(new LoginResponse(
                            synthUser.Id, synthUser.Username, synthUser.DisplayName,
                            synthUser.Role, true, migration.SyntheticAdminUsername, synthUser.SecurityStamp));
                    }
                }
                // Defensive: unlock succeeded but no user was created — fresh post-Setup nodes
                // never reach here (Setup creates a user), so this is the bare-disk-no-init case.
                return Results.Json(new ErrorResponse("Node not initialized. Complete setup first."), statusCode: 400);
            }

            User? user;
            byte[]? verifiedDoorDek = null;
            try
            {
                if (openedByThisLogin)
                {
                    var candidate = await userRepo.GetByUsernameAsync(req.Username);
                    if (candidate is { Replicated: true })
                    {
                        // A person a removal holds is refused here too (release 2.12.0): their mirror door may still open a shared node until S2.
                        if (openedSlotId is not null && candidate.KeySlotId == openedSlotId && !candidate.IsBeingRemoved)
                        {
                            await userService.RecordLoginAsync(candidate.Id);
                            user = candidate;
                        }
                        else
                        {
                            user = null;
                        }
                    }
                    else if (candidate == null)
                    {
                        // Sealed unlock already ran Argon2; don't burn a second KDF pass.
                        user = null;
                    }
                    else
                    {
                        user = await userService.AuthenticateAsync(req.Username, req.Password);
                    }
                }
                else
                {
                    (user, verifiedDoorDek) = await userService.AuthenticateWithDekAsync(req.Username, req.Password);
                }

                if (user == null)
                {
                    // The password opened the database, but it is not this user's: closed again, and the answer is the one a wrong password gets.
                    if (openedByThisLogin)
                    {
                        session.Lock();
                        return SealedLoginRefusal();
                    }
                    return Results.Json(new ErrorResponse("Invalid username or password"), statusCode: 401);
                }

                bool isUnlocked = session.IsUnlocked;

                if (user.Role == UserRoles.Superadmin)
                {
                    if (!isUnlocked)
                    {
                        if (verifiedDoorDek is not null)
                        {
                            session.UnlockWithDek(verifiedDoorDek);
                            verifiedDoorDek = null;
                            isUnlocked = session.IsUnlocked;
                        }
                        else
                        {
                            isUnlocked = await session.UnlockAsync(req.Password);
                        }
                    }

                    // A user promoted to superadmin has no key slot yet — building one needs the
                    // plaintext password, which the promoting admin never had. This login is the
                    // first moment it is available, so provision the slot now. No-op once they
                    // have one; skipped while the vault is locked (no master DEK to wrap), in
                    // which case the next login retries.
                    if (isUnlocked)
                    {
                        // A password reset with a recovery key done while the vault was locked could not
                        // be announced to the mesh then (the event is signed with a key under the master
                        // key). Now the vault is open and this very sign-in proves the new password.
                        if (recoveryAccess.TakePendingAnnouncement() is { } pendingChange)
                        {
                            if (!await RecoveryAccessState.TryAnnounceAsync(pendingChange, session, whitelistRepo, eventLogger))
                                recoveryAccess.MarkAnnouncementPending(pendingChange);
                        }

                        if (!user.Replicated)
                        {
                            await userService.ProvisionMissingKeySlotAsync(user, req.Password);
                            // ADR 0012: a v1 door of this superadmin becomes a sealed door at the first sign-in that proves its password.
                            await userService.UpgradeKeySlotDoorAsync(user, req.Password);
                        }
                        // The password is in memory: strong recovery box for the current key if this
                        // node has none, then cleanup of covered device boxes (plan 6.3). Background.
                        _ = recovery.OnSuperadminLogin(user, req.Password);
                    }
                }
                else
                {
                    if (!isUnlocked)
                        return Results.Json(
                            new ErrorResponse("Server is locked. Contact administrator.", ErrorCodes.SessionLocked),
                            statusCode: 403);
                }

                var migratedSynthetic = session.LastMigrationResult?.Migrated == true
                    ? session.LastMigrationResult!.SyntheticAdminUsername
                    : null;

                // An old plain database encrypts itself after the unlock; one attempt per unlock, in the background.
                if (isUnlocked) autoSeal?.Trigger();
                return Results.Ok(new LoginResponse(user.Id, user.Username, user.DisplayName, user.Role, isUnlocked, migratedSynthetic, user.SecurityStamp));
            }
            finally
            {
                if (verifiedDoorDek is not null)
                    Array.Clear(verifiedDoorDek);
            }
        }).WithMetadata(new SkipInternalKey());

        // POST /api/session/recover-access - "Forgot your password? Use a recovery key". The one way
        // back into a node whose only superadmin has forgotten the password: the Sign In page cannot
        // take a recovery key, and changing a password needs the old one or another superadmin.
        //
        // Called by the Web layer's /RecoverAccess page, never by a browser directly: unlike /login and
        // /unlock it does NOT skip the internal-key check, and it is not in PublicSurface, so a caller
        // without the key gets a 404 - this is a credential-guessing surface that has no business being
        // published. Anonymous from the user's point of view all the same (nobody is signed in), which
        // is why the throttle (RecoveryAccessState) and the "one generic refusal" rule matter:
        //   - every way of saying no (unknown name, deactivated user, not a superadmin, wrong key, a
        //     key from another node) is the same 401 with the same words, after the same Argon2id work;
        //   - it signs nobody in and leaves the vault exactly as locked or unlocked as it found it
        //     (UserService.ResetPasswordWithRecoveryKeyAsync never touches the session).
        group.MapPost("/recover-access", async (
            RecoverAccessRequest req,
            UserService userService,
            SessionService session,
            RecoveryAccessState recoveryAccess,
            IAuditLogRepository auditRepo,
            INodeIdentityRepository nodeRepo,
            IWhitelistRepository whitelistRepo,
            IEventLogger eventLogger,
            ILoggerFactory loggerFactory,
            [FromServices] IVaultGate? gate) =>
        {
            if (string.IsNullOrWhiteSpace(req.Username) || string.IsNullOrWhiteSpace(req.RecoveryKey)
                || string.IsNullOrWhiteSpace(req.NewPassword))
                return Results.Json(new ErrorResponse("Username, recovery key and new password are required"), statusCode: 400);

            // The password rules say nothing about the key or the account, so this answer is the same
            // for every caller - and a typo in the new password does not spend an attempt.
            try { UserService.ValidatePassword(req.NewPassword); }
            catch (ArgumentException ex) { return Results.Json(new ErrorResponse(ex.Message), statusCode: 400); }

            // This path replaces a password too, so it owes a hint. Checked before the throttle so a bad hint costs
            // no attempt; it says nothing about the key or the account.
            if (PasswordHintPolicy.Validate(req.PasswordHint, req.NewPassword, req.Username) is { } hintProblem)
                return Results.Json(new ErrorResponse(hintProblem), statusCode: 400);

            var ip = RecoveryAccessState.NormalizeClientIp(req.ClientIp);
            if (!recoveryAccess.TryAcquire(ip, req.Username))
                return Results.Json(new ErrorResponse("Too many attempts. Try again later."), statusCode: 429);

            // A closed sealed database is opened for this one reset by the recovery key's door and closed again at the end of the handler;
            // the session is not unlocked (spec 3.7, 5.7). No recovery slot accepts the key: the database stays closed and the refusal below is
            // the same as for any wrong key.
            var sealedClosed = gate is { IsSealed: true, IsUsable: false };
            if (sealedClosed && gate!.IsHeld) return BusyAnswer();
            await using var recoveryLease = sealedClosed ? await session.OpenForRecoveryAsync(req.RecoveryKey) : null;

            RecoveryResetResult result;
            try
            {
                // A closed database that no recovery door opened has no user table to look at: the answer is the generic refusal, without
                // touching the database (the door check above did the same Argon2id work as a right key).
                result = sealedClosed && recoveryLease is null
                    ? new RecoveryResetResult(RecoveryResetOutcome.WrongKey, null)
                    : await userService.ResetPasswordWithRecoveryKeyAsync(req.Username, req.RecoveryKey, req.NewPassword, req.PasswordHint);
            }
            catch (System.Security.SecurityException ex)
            {
                // A recovery slot with tampered KDF parameters is refused by the unlock too. Say no
                // like every other refusal; the operator reads the reason in the log (no secrets in it).
                loggerFactory.CreateLogger("BeeMemoryBank.Api.Endpoints.SessionEndpoints")
                    .LogWarning("Recovery-key password reset refused: {Reason}", ex.Message);
                result = new RecoveryResetResult(RecoveryResetOutcome.WrongKey, null);
            }

            if (!result.Succeeded)
            {
                if (result.Outcome == RecoveryResetOutcome.ReplicatedUser)
                {
                    var refusal = ReplicatedUserException.ForReplicatedUser(result.AccountsHomeName, result.AccountsHomeNodeId);
                    await auditRepo.LogAsync("user", result.UserId?.ToString() ?? "-", "user_password_recovery_refused", "web",
                        $"Password reset with a recovery key refused from {ip} (replicated)");
                    return Results.Json(new ErrorResponse(refusal.Message, "replicated_user"), statusCode: 409);
                }

                // Audit what the caller is not told, and never what they typed: no key, no password, and
                // no username that does not belong to an account. A closed database has no audit table to write: the log says it instead.
                var reason = result.Outcome == RecoveryResetOutcome.WrongKey ? "key" : "account";
                if (sealedClosed && recoveryLease is null)
                    loggerFactory.CreateLogger("BeeMemoryBank.Api.Endpoints.SessionEndpoints")
                        .LogWarning("Password reset with a recovery key refused from {Ip} ({Reason}); the encrypted database is closed, so no audit entry was written.", ip, reason);
                else
                    await auditRepo.LogAsync("user", result.UserId?.ToString() ?? "-", "user_password_recovery_refused", "web",
                        $"Password reset with a recovery key refused from {ip} ({reason})");
                return Results.Json(new ErrorResponse(RecoverAccessRefusal), statusCode: 401);
            }

            await auditRepo.LogAsync("user", result.UserId!.Value.ToString(), "user_password_recovery_reset", "web",
                $"Password reset with a recovery key for user #{result.UserId} from {ip}");

            // This node's own password changed, whoever typed it: the same bookkeeping as the Admin ->
            // Security card. The peers' key slots are their own, so tell them (when the vault is
            // open - the event is signed under the master key; see RecoveryAccessState).
            await nodeRepo.ClearMasterPasswordNoticeAsync();
            var changedAt = DateTime.UtcNow;
            await nodeRepo.SetMasterPasswordChangedLocallyAtAsync(changedAt);
            if (!await RecoveryAccessState.TryAnnounceAsync(changedAt, session, whitelistRepo, eventLogger))
                recoveryAccess.MarkAnnouncementPending(changedAt);

            recoveryAccess.Reset(ip, req.Username);
            return Results.Ok(new RecoverAccessResponse(true));
        }).RequireNonAgent();

        // POST /api/session/password-hint - the sign-in page's "Show my password hint". Anonymous by necessity: the person
        // forgot their password, which is also why the hint exists. While the database is open it reads tbl_user (the hint
        // is plaintext and node-local, like the username and the password hash). While a sealed node is closed - the case
        // after every restart, which is exactly when a password is forgotten - it reads ONLY the derived pre-unlock
        // mirror (PasswordHintFile), which the unlock-material mirror rewrites from tbl_user at every unlock and close;
        // no database connection is opened and no key is needed.
        //
        // Every answer about a user with no hint and about a name nobody holds is the same: same status, same JSON
        // shape, same words. It is still an oracle for "this username HAS a hint", which the product accepts: mandatory
        // hints are an explicit decision, and the throttle above bounds it.
        // The hint is returned as JSON and HTML-encoded by the page that renders it; it never reaches a log line.
        group.MapPost("/password-hint", async (PasswordHintRequest req, IUserRepository userRepo, PasswordHintState throttle,
            [FromServices] IVaultGate? gate = null, [FromServices] PasswordHintFile? hints = null) =>
        {
            var username = (req.Username ?? "").Trim();
            // A missing name is a client bug, not a lookup: refuse it before spending a bucket.
            if (username.Length == 0)
                return Results.Json(new ErrorResponse("Username is required."), statusCode: 400);

            var ip = RecoveryAccessState.NormalizeClientIp(req.ClientIp);
            if (!throttle.TryAcquire(ip))
                return Results.Json(new ErrorResponse("Too many attempts. Try again later."), statusCode: 429);

            // A closed, opening or closing sealed node must not be touched through tbl_user: the mirror is the only source
            // then (and a missing entry means the same generic answer as a user without a hint).
            var hint = gate is { IsSealed: true, IsUsable: false }
                ? hints is null ? null : await hints.FindAsync(username)
                : await userRepo.GetPasswordHintAsync(username);
            if (hint is null)
                return Results.Ok(new PasswordHintResponse(null, PasswordHintState.NoHintMessage));

            // A successful lookup forgives the address, like a good sign-in clears the login bucket. The Web layer's
            // own PasswordHint bucket is never reset, so an address that only ever gets hits is still bounded there.
            throttle.ResetIp(ip);
            return Results.Ok(new PasswordHintResponse(hint, null));
        }).RequireNonAgent();

        group.MapPost("/lock", (SessionService session) =>
        {
            session.Lock();
            return Results.Ok(new SessionStatusResponse(false));
        }).RequireSuperadmin().RequireNonAgent();

        group.MapGet("/status", (SessionService session, [FromServices] IVaultGate? gate) =>
            Results.Ok(new SessionStatusResponse(session.IsUnlocked, gate?.IsSealed ?? false, (gate?.State ?? VaultState.Plain).ToString()))).WithMetadata(new SkipInternalKey());

        // GET /api/session/lock-impact — what would undo the Lock above, for the UI to state
        // before the click. Lock is advisory (SECURITY.md, "Trust Model"): it wipes the master
        // DEK, but an agent key owned by a superadmin carries its own wrapped copy, and
        // AgentAuthMiddleware unwraps it and re-unlocks the whole process on that key's NEXT
        // request — with a live MCP client attached, seconds later. Nothing in the interface said
        // so, which made Lock look stronger than it is.
        //
        // OS auto-unlock is reported alongside but is a DIFFERENT mechanism, not a second flavour
        // of the same one: OsAutoUnlockService is attempted once, at API startup, so it undoes a
        // RESTART of a locked node rather than a Lock inside a running process. The two are
        // reported separately so the UI can keep them apart too.
        //
        // RequireNonAgent as well as RequireSuperadmin, matching /lock itself and /api/keys/*: a
        // superadmin's agent inherits its owner's IsSuperadmin flag by design (it is how an agent
        // reads what its owner can read), so the superadmin gate alone would let a leaked bee_ key
        // enumerate every other key that opens this vault, and who owns it — a shopping list, and
        // one this endpoint exists precisely to help revoke. The answer would also be stale on
        // arrival: reaching this handler over a bee_ token means the middleware already used that
        // token to unlock the session it is being asked about.
        group.MapGet("/lock-impact", async (HttpContext ctx, IAgentRepository agentRepo, IUserRepository userRepo) =>
        {
            var owners = (await userRepo.ListActiveAsync()).ToDictionary(u => u.Id);

            var agents = (await agentRepo.ListActiveAsync())
                .Where(a => a.CanAutoUnlock)
                // An agent whose owner has been deactivated or deleted is refused with 401 before
                // the unlock is even attempted, so it can no longer undo a Lock and must not be
                // counted here. OwnerUserId <= 0 is the pre-migration-004 legacy shape: that path
                // skips owner resolution entirely and still auto-unlocks, so it does count.
                .Where(a => a.OwnerUserId <= 0 || owners.ContainsKey(a.OwnerUserId))
                .OrderBy(a => a.Name, StringComparer.OrdinalIgnoreCase)
                .Select(a => new AutoUnlockAgentItem(
                    a.Id,
                    a.Name,
                    a.OwnerUserId,
                    owners.TryGetValue(a.OwnerUserId, out var owner)
                        ? owner.DisplayName ?? owner.Username
                        : null))
                .ToList();

            // Resolved from RequestServices rather than declared as a handler parameter for the
            // reason spelled out in AutoUnlockEndpoints: the service is only registered where the
            // OS has a secret store (Windows, macOS), and minimal-API binding would silently
            // infer [FromBody] for it elsewhere.
            var osEnabled = false;
            var osSvc = ctx.RequestServices.GetService<OsAutoUnlockService>();
            if (osSvc is { IsSupported: true })
            {
                try
                {
                    osEnabled = await osSvc.IsEnabledAsync();
                }
                catch (UserSecretStoreException ex)
                {
                    // A secret store that cannot answer (a locked Keychain) must not turn the lock warning into an error page: the answer
                    // stays "not enabled" (the state this endpoint can prove), and the reason is logged once, without any secret detail.
                    ctx.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger("BeeMemoryBank.Api.Endpoints.SessionEndpoints")
                        .LogWarning("The OS secret store could not tell whether auto-unlock is enabled ({FailureKind}); lock-impact reports it as not enabled.", ex.FailureKind);
                }
            }

            // Where the service is registered it knows whether its store works; where it is not (Linux,
            // Docker, a blind node) the answer stays the platform's: true only on Windows, as before.
            return Results.Ok(new LockImpactResponse(agents, osEnabled, osSvc?.IsSupported ?? OperatingSystem.IsWindows()));
        }).RequireSuperadmin().RequireNonAgent();

        // Admin-configurable web login cookie lifetime (Web project applies these to its
        // own CookieAuthenticationOptions — see BeeWebCookie config in Web's Program.cs).
        // Bearer-token (agent) access never touches this cookie at all, so it is intentionally
        // NOT part of this setting's scope — RequireNonAgent below just keeps write access to
        // human superadmins via the browser, same as /lock.
        group.MapGet("/settings", async (INodeIdentityRepository nodeRepo) =>
        {
            var (hours, sliding) = await nodeRepo.GetSessionSettingsAsync();
            return Results.Ok(new SessionSettingsResponse(hours, sliding));
        });

        group.MapPut("/settings", async (SessionSettingsRequest req, INodeIdentityRepository nodeRepo) =>
        {
            if (req.ExpireHours < 1 || req.ExpireHours > 24 * 30)
                return Results.Json(new ErrorResponse("expireHours must be between 1 and 720"), statusCode: 400);

            await nodeRepo.SetSessionSettingsAsync(req.ExpireHours, req.SlidingExpiration);
            return Results.Ok(new SessionSettingsResponse(req.ExpireHours, req.SlidingExpiration));
        }).RequireSuperadmin().RequireNonAgent();
    }
}
