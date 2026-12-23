using System.Net.Http.Json;
using System.Text.Json;
using BeeMemoryBank.Api.Helpers;
using BeeMemoryBank.Api.Models;
using BeeMemoryBank.Core.Interfaces;
using BeeMemoryBank.Core.Models;
using BeeMemoryBank.Core.Services;
using BeeMemoryBank.Crypto;
using BeeMemoryBank.Storage.Sqlite;
using BeeMemoryBank.Vault.Sealed;

namespace BeeMemoryBank.Api.Endpoints;

public static class InitEndpoints
{
    private static readonly SemaphoreSlim _initLock = new(1, 1);

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    public static void MapInitEndpoints(this WebApplication app)
    {
        var group = app.MapGroup("/api/init").WithTags("Init").RequireInternalKey();

        // Intentionally anonymous: the Web startup middleware polls this before the node is
        // initialized (and before any user exists) to decide whether to redirect to /Setup.
        // Marked SkipInternalKey so the group filter does not gate it.
        group.MapGet("/status", async (InitializationService initSvc) =>
        {
            var initialized = await initSvc.IsInitializedAsync();
            return Results.Ok(new { initialized });
        }).WithMetadata(new SkipInternalKey());

        // POST /api/init/standalone — first-time node initialization (new network).
        // This endpoint is only callable from the Web UI server (localhost or X-Internal-Key).
        // It is NOT exposed to external clients. This prevents unauthorized initialization of the node
        // by external actors, while still allowing the setup flow before auth is configured.
        group.MapPost("/standalone", async (
            InitStandaloneRequest req,
            HttpContext ctx,
            InitializationService initSvc,
            NodeResetService resetService,
            ILoggerFactory loggerFactory) =>
        {
            using var flow = AppPaths.SealIntent.Flow.Enter();   // what a take-back may remove is what THIS request began
            await _initLock.WaitAsync();
            try
            {
                // IsClaimedAsync as well as IsInitializedAsync: this path
                // WRITES a new identity and a new master DEK, and a database that already carries
                // either is somebody's vault whatever its shape looks like. Without this, a vault
                // whose shape nobody recognizes gets a second identity row and a second DEK written
                // next to the data still sealed under the first one.
                if (await initSvc.IsClaimedAsync())
                    return Results.Conflict(new ErrorResponse(
                        "This database already holds a node (an identity row or a key slot); it cannot be initialized over. "
                        + "Unlock it with its password, or start from an empty data directory."));
                if (await initSvc.IsInitializedAsync())
                    return Results.Conflict(new ErrorResponse("Node is already initialized."));

                if (string.IsNullOrWhiteSpace(req.AdminUsername))
                    return Results.BadRequest(new ErrorResponse("Admin username is required."));

                if (string.IsNullOrWhiteSpace(req.DisplayName))
                    return Results.BadRequest(new ErrorResponse("Display name is required."));

                if (string.IsNullOrWhiteSpace(req.Password))
                    return Results.BadRequest(new ErrorResponse("Password is required."));

                // Use the same complexity rules as ChangePassword/CreateUser. Without
                // this, the very first admin could be set up with a weaker password
                // than the system would later allow them to change to.
                try { Core.Services.UserService.ValidatePassword(req.Password); }
                catch (ArgumentException ex) { return Results.BadRequest(new ErrorResponse(ex.Message)); }

                // Mandatory: there is no e-mail recovery, so the person must have written a hint the sign-in page
                // can show while the vault is still locked. The policy's sentence is safe to return verbatim.
                if (PasswordHintPolicy.Validate(req.PasswordHint, req.Password, req.AdminUsername) is { } hintProblem)
                    return Results.BadRequest(new ErrorResponse(hintProblem));

                if (CannotEncrypt(ctx.RequestServices) is { } cannot) return cannot;
                try
                {
                    // The seal intent begins inside, before the first write; SealNewNodeAsync ends it with the encrypted database.
                    await initSvc.InitializeAsync(req.AdminUsername, req.DisplayName, req.Password, passwordHint: req.PasswordHint);
                }
                catch
                {
                    await resetService.DiscardPendingSetupAsync("setup: the vault could not be written", CancellationToken.None);
                    throw;
                }
                return await SealNewNodeAsync(ctx.RequestServices, resetService, loggerFactory, req.Password, activateMetadata: true);
            }
            finally
            {
                _initLock.Release();
            }
        })
            .SingleFlight("node-init", "The setup of this node");

        // POST /api/init/join — first-time node initialization (join existing network).
        // This endpoint is only callable from the Web UI server (localhost or X-Internal-Key).
        // The master password is sent in the request body to derive the KEK and transfer the master DEK.
        // This is the same known limitation as POST /api/join — see JoinEndpoints.cs for rationale.
        group.MapPost("/join", async (
            InitJoinRequest req,
            HttpContext ctx,
            InitializationService initSvc,
            INodeIdentityRepository nodeRepo,
            IKeySlotRepository keySlotRepo,
            IUserRepository userRepo,
            IWhitelistRepository whitelistRepo,
            IHttpClientFactory httpClientFactory,
            ILoggerFactory loggerFactory,
            Services.SnapshotService snapshotService,
            ISyncPositionRepository syncPositionRepo,
            ILamportClock lamportClock,
            IDbConnectionFactory dbConnFactory,
            NodeResetService resetService) =>
        {
            using var flow = AppPaths.SealIntent.Flow.Enter();   // what a take-back may remove is what THIS request began
            var logger = loggerFactory.CreateLogger("BeeMemoryBank.Api.InitEndpoints");

            await _initLock.WaitAsync();
            try
            {
                // IsClaimedAsync as well as IsInitializedAsync: this path
                // WRITES a new identity and a new master DEK, and a database that already carries
                // either is somebody's vault whatever its shape looks like. Without this, a vault
                // whose shape nobody recognizes gets a second identity row and a second DEK written
                // next to the data still sealed under the first one.
                if (await initSvc.IsClaimedAsync())
                    return Results.Conflict(new ErrorResponse(
                        "This database already holds a node (an identity row or a key slot); it cannot be initialized over. "
                        + "Unlock it with its password, or start from an empty data directory."));
                if (await initSvc.IsInitializedAsync())
                    return Results.Conflict(new ErrorResponse("Node is already initialized."));

                if (string.IsNullOrWhiteSpace(req.AdminUsername))
                    return Results.BadRequest(new ErrorResponse("Admin username is required."));

                if (string.IsNullOrWhiteSpace(req.DisplayName))
                    return Results.BadRequest(new ErrorResponse("Display name is required."));

                // A join code from the other computer's "Connect a device" card replaces the address: it carries the address,
                // the one-time token and the pin of the key that computer must present.
                BeeMemoryBank.Core.Models.JoinCode? code = null;
                if (!string.IsNullOrWhiteSpace(req.JoinCode)
                    && !BeeMemoryBank.Core.Models.JoinCode.TryParse(req.JoinCode, out code))
                    return Results.BadRequest(new ErrorResponse(BeeMemoryBank.Core.Models.JoinCode.NotValidMessage));

                if (code == null && string.IsNullOrWhiteSpace(req.RemoteUrl))
                    return Results.BadRequest(new ErrorResponse("Remote URL is required."));

                if (string.IsNullOrWhiteSpace(req.Password))
                    return Results.BadRequest(new ErrorResponse("Password is required."));

                // Same complexity rules as the standalone-init path and as
                // ChangePassword — otherwise a node could join a network with
                // a weaker local KEK than the rest of the cluster requires.
                try { Core.Services.UserService.ValidatePassword(req.Password); }
                catch (ArgumentException ex) { return Results.BadRequest(new ErrorResponse(ex.Message)); }

                // A join also creates this node's first administrator, so it also owes a hint.
                if (PasswordHintPolicy.Validate(req.PasswordHint, req.Password, req.AdminUsername) is { } hintProblem)
                    return Results.BadRequest(new ErrorResponse(hintProblem));

                if (code == null
                    && (!Uri.TryCreate(req.RemoteUrl, UriKind.Absolute, out var uri) ||
                        (uri.Scheme != "http" && uri.Scheme != "https")))
                {
                    return Results.BadRequest(new ErrorResponse("Remote URL must be a valid HTTP(S) URL."));
                }

                // A host that cannot encrypt what it is about to receive does not start: nothing is asked of the other computer and nothing is written.
                if (CannotEncrypt(ctx.RequestServices) is { } cannotEncrypt) return cannotEncrypt;

                var (publicKey, privateKey) = Ed25519Signer.GenerateKeyPair();
                var nodeId = Guid.NewGuid();

                // Where every request of this join goes. With a code it is the code's address and nothing the caller typed.
                var remoteBase = code?.Address ?? req.RemoteUrl.TrimEnd('/');
                // What the person typed, or what a code carried, goes through the one policy for an address before a request is built from it.
                var target = BeeMemoryBank.Sync.PeerAddressPolicy.Canonicalize(remoteBase);
                if (!target.Ok) return Results.BadRequest(new ErrorResponse("This computer cannot be joined through that address: " + target.Refusal));
                remoteBase = target.Address!;

                // No redirects: this request carries the master password, and a 307/308 would resend it to
                // wherever the remote pointed. A 3xx then fails the join below like any non-success answer.
                // With a code the client also completes TLS only with the key the code pins (the other computer's certificate
                // is from its own local CA, which nothing here trusts), and it is used for the join, the challenge, the
                // authentication and the snapshot alike, so no step can go to an unpinned server.
                using var pinnedHttp = code != null ? JoinHttp.CreateClient(code.SpkiPin) : null;
                var http = pinnedHttp ?? httpClientFactory.CreateClient(SyncEndpoints.NoRedirectClientName);
                // No timeout of the client: each request of the key exchange is bounded below (30 s), and the snapshot request, whose first
                // header comes only after the host has built the whole snapshot, by its own 30-minute budget.
                http.Timeout = System.Threading.Timeout.InfiniteTimeSpan;

                // Where this node's LAN listener will serve its sync routes, and its TLS anchors (docs/design/lan-peer-sync.md 8): the host stores them
                // at once, so it can call this node from the first minute. Optional members an older host ignores.
                var lanDataPath = Services.Lan.LanJoinExchange.DataPath(ctx.RequestServices);
                var hostAddress = Uri.TryCreate(remoteBase, UriKind.Absolute, out var hostUri) && System.Net.IPAddress.TryParse(hostUri.Host.Trim('[', ']'), out var hostIp)
                    ? hostIp : null;
                var lanOffer = string.IsNullOrEmpty(lanDataPath) ? null : Services.Lan.LanJoinExchange.OwnOffer(lanDataPath, hostAddress);
                var joinRequest = new
                {
                    masterPassword = req.Password,
                    nodeId,
                    displayName = req.DisplayName,
                    ed25519PublicKeyB64 = Convert.ToBase64String(publicKey),
                    apiAddress = (string?)null,
                    // A fresh node has applied no activation: it declares 3 and says what it can read (docs/design/step-a-spec.md 5.1, 11).
                    protocolVersion = BeeMemoryBank.Sync.SyncProtocolVersion.Current,
                    capabilities = BeeMemoryBank.Sync.Metadata.MetadataCapabilities.Advertised,
                    endpoints = lanOffer?.Endpoints,
                    tlsLeafSpki = lanOffer?.TlsLeafSpki,
                    tlsCaKey = lanOffer?.TlsCaKey,
                    lanPort = lanOffer?.LanPort,
                    login = string.IsNullOrWhiteSpace(req.Login) ? null : req.Login.Trim(),
                    ownership = req.Shared ? OwnershipKinds.Shared : null,
                };

                // The host writes this node's row as soon as it accepts the join. From there on a failure leaves that row behind unless the host
                // is told (POST /api/join/abort). Best effort: a host or proxy that does not know the route, or does not answer, keeps the
                // sentence that names the row, and nothing here replaces the error that made the join fail. The sentence is returned to be
                // added to that error; rowCertain is false when the join never got an answer, so the host may or may not have written the row.
                var hostTold = false;
                async Task<string> AbortNoteAsync(bool rowCertain = true)
                {
                    hostTold = true;
                    var outcome = await BeeMemoryBank.Sync.JoinAbortClient.TryAbortAsync(http, remoteBase, req.Password, nodeId, publicKey, code?.Token);
                    if (BeeMemoryBank.Sync.JoinAbortClient.HostForgot(outcome))
                        return $"The other computer was told and no longer lists this node ('{req.DisplayName}').";
                    return rowCertain
                        ? $"The other computer still lists this node ('{req.DisplayName}') as a member that has never synced: revoke it there " +
                          "(Admin > Devices, this node's page, Revoke), or it holds back compaction of that computer's event log."
                        : $"If the other computer recorded this node ('{req.DisplayName}') before the connection failed, it lists it as a member that has never synced: " +
                          "revoke it there (Admin > Devices, this node's page, Revoke), or it holds back compaction of that computer's event log.";
                }

                HttpResponseMessage response;
                try
                {
                    using var joinMessage = new HttpRequestMessage(HttpMethod.Post, $"{remoteBase}/api/join")
                    {
                        Content = JsonContent.Create(joinRequest, options: JsonOptions)
                    };
                    // The one-time token of the code: without it the other computer's join door refuses before it looks at a password.
                    if (code?.Token != null) joinMessage.Headers.Add(BeeMemoryBank.Core.Models.JoinCode.TokenHeader, code.Token);
                    response = await JoinHttp.BoundAsync(t => http.SendAsync(joinMessage, t), ctx.RequestAborted);
                }
                catch (HttpRequestException ex) when (code != null)
                {
                    return Results.Json(
                        new ErrorResponse(BeeMemoryBank.Core.Models.JoinCode.DescribeConnectionFailure(ex)
                            + (BeeMemoryBank.Sync.JoinAbortClient.MayHaveReachedHost(ex) ? " " + await AbortNoteAsync(rowCertain: false) : "")),
                        statusCode: 502);
                }
                catch (HttpRequestException ex) when (ex.HttpRequestError == HttpRequestError.SecureConnectionError)
                {
                    // Typical for a desktop node on the local network: its certificate is from its own authority, which this
                    // computer does not trust. The code shown on that computer is the way in (it pins the key), not a bypass.
                    return Results.Json(
                        new ErrorResponse("This computer does not trust the other one's certificate. If it is a computer on your own network, " +
                            "paste its join code (Admin, then Connect a device, on that computer) instead of typing its address."),
                        statusCode: 502);
                }
                catch (Exception ex)
                {
                    return Results.Json(
                        new ErrorResponse($"Cannot reach remote node: {BeeMemoryBank.Sync.PeerContactLog.Describe(ex)}"
                            + (ex is HttpRequestException unanswered && BeeMemoryBank.Sync.JoinAbortClient.MayHaveReachedHost(unanswered)
                                ? " " + await AbortNoteAsync(rowCertain: false) : "")),
                        statusCode: 502);
                }

                if (!response.IsSuccessStatusCode)
                {
                    // The other computer's body is its own text: not read, not logged, not shown. Through a code its door says one of two things, told by the status
                    // (JoinCode.DescribeDoorAnswer); otherwise only the status.
                    logger.LogWarning("Remote node rejected join request (HTTP {Status}).", (int)response.StatusCode);
                    var doorSaid = code != null ? BeeMemoryBank.Core.Models.JoinCode.DescribeDoorAnswer((int)response.StatusCode) : null;
                    // A server-side failure (a proxy that gave up while the host went on) may have come after the host wrote the row.
                    var rejectedNote = (int)response.StatusCode >= 500 ? " " + await AbortNoteAsync(rowCertain: false) : "";
                    return Results.Json(
                        new ErrorResponse((doorSaid ?? $"Remote node rejected the join request (HTTP {(int)response.StatusCode})") + rejectedNote),
                        statusCode: 502);
                }

                // From the host's answer on, the host holds this node's row, so any failure before the snapshot step (an answer that
                // cannot be read or lacks a part, a field that is not base64, a local write that throws) must take that row back as well.
                // The checks inside that already told the host answer in their own words, and the busy-KDF one lets its 503 through.
                JoinResponseDto joinResponse;
                JoinRemoteNodeDto remote;
                byte[] masterDek = [];
                // The DEK the snapshot is opened with after activation (spec 11): a copy, kept from the unwrap to the end of the import.
                byte[] snapshotDek = [];
                try
                {
                    var answer = await response.Content.ReadFromJsonAsync<JoinResponseDto>(JsonOptions);
                    if (answer == null)
                        return Results.Json(new ErrorResponse("Empty response from remote node. " + await AbortNoteAsync()), statusCode: 502);
                    if (answer.RemoteNode == null || answer.KeySlot == null)
                        throw new InvalidOperationException("The answer of the remote node is incomplete.");
                    joinResponse = answer;

                    if (joinResponse.RemoteNode.ProtocolVersion > BeeMemoryBank.Sync.Metadata.EventClasses.SealedProtocol)
                    {
                        return Results.Json(
                            new ErrorResponse($"Cannot join: remote node protocol version ({joinResponse.RemoteNode.ProtocolVersion}) is higher than local version ({BeeMemoryBank.Sync.Metadata.EventClasses.SealedProtocol}). "
                                + await AbortNoteAsync()),
                            statusCode: 400);
                    }
                    // An older peer accepts events a blind node authored (SyncProtocolVersion.MinPeer),
                    // so its snapshot and log are no ground to build this node on.
                    if (!BeeMemoryBank.Sync.SyncProtocolVersion.IsCompatiblePeer(joinResponse.RemoteNode.ProtocolVersion))
                    {
                        return Results.Json(
                            new ErrorResponse($"Cannot join: remote node protocol version ({joinResponse.RemoteNode.ProtocolVersion}) is below {BeeMemoryBank.Sync.SyncProtocolVersion.MinPeer}; update it first. "
                                + await AbortNoteAsync()),
                            statusCode: 400);
                    }

                    // A new node joins only a node that encrypts its metadata (protocol 4): to an older one it is refused, with nothing written here.
                    if (BeeMemoryBank.Sync.SyncProtocolVersion.JoinRefusal(joinResponse.RemoteNode.ProtocolVersion) is { } notEncrypted)
                    {
                        return Results.Json(new ErrorResponse(notEncrypted + " " + await AbortNoteAsync()), statusCode: 400);
                    }

                    var slot = joinResponse.KeySlot;
                    var encryptedMasterDek = Convert.FromBase64String(slot.EncryptedMasterDekB64);
                    var remoteIv = Convert.FromBase64String(slot.IvB64);
                    var remoteSalt = Convert.FromBase64String(slot.SaltB64);

                    // The peer chose these numbers; a hostile or broken one must not make this node
                    // allocate gigabytes before the fake wrapped DEK can even be rejected.
                    try
                    {
                        KeyDerivation.ValidateUntrustedParameters(slot.ArgonMemory, slot.ArgonIterations, slot.ArgonParallelism);
                    }
                    catch (System.Security.Cryptography.CryptographicException ex)
                    {
                        return Results.Json(new ErrorResponse("Cannot join: the remote node sent a key slot with parameters this node does not accept. " + await AbortNoteAsync()), statusCode: 400);
                    }

                    try
                    {
                        var remoteKek = KeyDerivation.DeriveKek(req.Password, remoteSalt,
                            slot.ArgonMemory, slot.ArgonIterations, slot.ArgonParallelism);
                        masterDek = MasterKeyManager.UnwrapMasterDek(encryptedMasterDek, remoteIv, remoteKek);
                    }
                    catch (KdfBusyException)
                    {
                        await AbortNoteAsync();
                        throw; // "busy, retry" (503), not "wrong password"
                    }
                    catch
                    {
                        return Results.Json(
                            new ErrorResponse("Could not decrypt Master DEK — wrong password? " + await AbortNoteAsync()),
                            statusCode: 400);
                    }

                    var localSalt = KeyDerivation.GenerateSalt();
                    var localKek = KeyDerivation.DeriveKek(req.Password, localSalt);
                    // This node's first door is a sealed (v2) door (ADR 0012).
                    var localDoor = Doors.Seal(KeySlotTypes.User, localKek, localSalt, masterDek);
                    Array.Clear(localKek);
                    var (localEncryptedDek, localIv) = (localDoor.Box, localDoor.Iv);

                    var now = DateTime.UtcNow;

                    // Encrypt the Ed25519 seed with master DEK before persisting (v=1).
                    // Note: the raw privateKey is kept on the stack until the challenge-response
                    // handshake below is done; cleared at the end of the unlock try/finally.
                    var (wrappedPk, pkIv) = NodeIdentityVault.EncryptPrivateKey(privateKey, masterDek, nodeId);

                    var identity = new NodeIdentity
                    {
                        NodeId = nodeId,
                        DisplayName = req.DisplayName,
                        Ed25519PublicKey = publicKey,
                        Ed25519PrivateKey = wrappedPk,
                        Ed25519PrivateKeyIV = pkIv,
                        Ed25519PrivateKeyV = 1,
                        InitialSyncCompleted = false,
                        CreatedAt = now
                    };
                    // From the first row of this node to the encrypted database, a cut is a join the next start wipes (SealIntent), whatever the
                    // snapshot import or the error branches below did or did not get to.
                    ctx.RequestServices.GetRequiredService<ISealIntents>().Begin(AppPaths.SealIntent.KindJoin);
                    await nodeRepo.CreateAsync(identity);

                    var localSlot = new MasterKeyStore
                    {
                        SlotType = "user",
                        EncryptedMasterDek = localEncryptedDek,
                        IV = localIv,
                        Salt = localSalt,
                        DoorVersion = Doors.V2,
                        DoorPublicKey = localDoor.PublicKey,
                        DekFingerprint = localDoor.DekFingerprint,
                        ArgonMemory = CryptoConstants.DefaultArgonMemory,
                        ArgonIterations = CryptoConstants.DefaultArgonIterations,
                        ArgonParallelism = CryptoConstants.DefaultArgonParallelism,
                        CreatedAt = now
                    };
                    var localSlotId = await keySlotRepo.CreateAsync(localSlot);

                    var user = new User
                    {
                        Username = req.AdminUsername.Trim(),
                        DisplayName = req.AdminUsername.Trim(),
                        PasswordHash = UserService.HashPassword(req.Password),
                        PasswordHint = PasswordHintPolicy.NormalizeAndValidate(req.PasswordHint!, req.Password, req.AdminUsername),
                        Role = UserRoles.Superadmin,
                        AccessMode = AccessModes.Listed,
                        KeySlotId = localSlotId,
                        IsActive = true,
                        CreatedAt = now
                    };
                    await userRepo.CreateAsync(user);

                    var sentinel = MasterKeyManager.ComputeSentinel(masterDek);
                    await nodeRepo.StoreSentinelAsync(sentinel);

                    using (var conn = dbConnFactory.CreateConnection())
                    {
                        using var cmd = conn.CreateCommand();
                        cmd.CommandText = @"
                            INSERT OR IGNORE INTO tbl_migration_marker (key, value, set_at)
                            VALUES (@k, '1', @ts)";
                        var p1 = cmd.CreateParameter();
                        p1.ParameterName = "k";
                        p1.Value = "legacy_password_unified";
                        cmd.Parameters.Add(p1);
                        var p2 = cmd.CreateParameter();
                        p2.ParameterName = "ts";
                        p2.Value = DateTime.UtcNow.ToString("O");
                        cmd.Parameters.Add(p2);
                        cmd.ExecuteNonQuery();
                    }

                    snapshotDek = (byte[])masterDek.Clone();
                    Array.Clear(masterDek);

                    foreach (var entry in joinResponse.Whitelist ?? [])
                    {
                        if (entry.NodeId == nodeId) continue;
                        if (entry.NodeId == joinResponse.RemoteNode.NodeId) continue;

                        try
                        {
                            var existing = await whitelistRepo.GetByNodeIdAsync(entry.NodeId);
                            if (existing != null) continue;

                            // The key the host dials this peer by (see JoinTls); a pin that is not a pin leaves the peer out, not unpinned.
                            if (!BeeMemoryBank.Sync.JoinTls.TryInherit(entry.TlsTrust, entry.TlsSpki, out var tlsTrust, out var tlsSpki))
                            {
                                logger.LogWarning("Not importing peer {NodeId}: the host sent a TLS pin that is not a pin.", entry.NodeId);
                                continue;
                            }

                            var entryOwnership = OwnershipKinds.NormalizeOrNull(entry.Ownership);
                            var inherited = new WhitelistEntry
                            {
                                NodeId = entry.NodeId,
                                DisplayName = entry.DisplayName,
                                Ed25519PublicKey = Convert.FromBase64String(entry.Ed25519PublicKeyB64),
                                ApiAddress = BeeMemoryBank.Sync.PeerAddressPolicy.ForStorage(entry.ApiAddress),
                                Status = "A",
                                CreatedAt = now,
                                UpdatedAt = now,
                                // Propagate IsSuperadmin from the bootstrap node's whitelist so this
                                // new node knows which transitively-discovered peers are Superadmins.
                                // Without this, every other Superadmin in the cluster would be demoted
                                // to plain peer locally → their whitelist_*/hard_delete/restore_network
                                // events would be rejected once a 3rd node joins.
                                IsSuperadmin = JoinAuthority.ForInheritedPeer(entry.NodeId, entry.IsSuperadmin),
                                TlsTrust = tlsTrust,
                                TlsSpki = tlsSpki,
                                Ownership = entryOwnership ?? OwnershipKinds.Unknown,
                                OwnerPersonId = entryOwnership == OwnershipKinds.Personal ? entry.OwnerPersonId : null,
                                OwnerLabel = entryOwnership == OwnershipKinds.Personal ? entry.OwnerLabel : null,
                                NeedsReview = !OwnershipKinds.IsKnown(entryOwnership),
                            };
                            // The host's version of each field (none from a 2.7.5 host): later events are judged here as they are there.
                            BeeMemoryBank.Sync.JoinRevocations.Inherit(inherited, entry.Versions);
                            await whitelistRepo.CreateAsync(inherited);
                        }
                        catch (Exception ex)
                        {
                            logger.LogWarning(ex, "Failed to import whitelist entry for node {NodeId}", entry.NodeId);
                        }
                    }

                    remote = joinResponse.RemoteNode;
                    var remoteOwnership = OwnershipKinds.NormalizeOrNull(remote.Ownership);
                    var remoteEntry = new WhitelistEntry
                    {
                        NodeId = remote.NodeId,
                        DisplayName = remote.DisplayName,
                        Ed25519PublicKey = Convert.FromBase64String(remote.Ed25519PublicKeyB64),
                        ApiAddress = BeeMemoryBank.Sync.PeerAddressPolicy.ForStorage(remoteBase),
                        Status = "A",
                        CreatedAt = now,
                        UpdatedAt = now,
                        // The host just proved it holds the master password by handing over a slot it
                        // opens, and it records this node as a superadmin for the same reason
                        // (JoinAuthority, BMB-42).
                        IsSuperadmin = JoinAuthority.ForPasswordPeer(remote.NodeId),
                        // The key the code pinned is the key this node dials it by from now on (SpkiPinRegistry): its certificate comes
                        // from its own local CA, which no ordinary check here trusts, so the later sync would otherwise fail.
                        TlsSpki = code?.SpkiPin,
                        Ownership = remoteOwnership ?? OwnershipKinds.Unknown,
                        OwnerPersonId = remoteOwnership == OwnershipKinds.Personal ? remote.OwnerPersonId : null,
                        OwnerLabel = remoteOwnership == OwnershipKinds.Personal ? remote.OwnerLabel : null,
                        NeedsReview = !OwnershipKinds.IsKnown(remoteOwnership),
                    };
                    if (OwnershipKinds.IsKnown(remoteOwnership)
                        && remote.OwnershipVersion is { LamportTs: > 0 and < BeeMemoryBank.Sync.SnapshotJoin.MaxAcceptedLamport } ownVer)
                        remoteEntry.SetVersionOf(WhitelistConcerns.Ownership, RowVersion.Of(ownVer.LamportTs, ownVer.SourceNodeId));
                    await whitelistRepo.CreateAsync(remoteEntry);

                    // The peers the host has revoked (a host of 2.7.5 or older sends none): kept as revoked rows, so an old add for one of them
                    // that another node's log delivers later is refused here as it is on the host.
                    await BeeMemoryBank.Sync.JoinRevocations.ImportAsync(whitelistRepo, joinResponse.RevokedPeers, nodeId, remote.NodeId, logger);
                }
                catch (Exception ex) when (!hostTold)
                {
                    Array.Clear(privateKey);
                    Array.Clear(masterDek);
                    Array.Clear(snapshotDek);
                    logger.LogError(ex, "The answer of the remote node could not be used after the key exchange; what was written is being taken back.");
                    await resetService.DiscardPendingSetupAsync("join: the answer of the other computer could not be used", CancellationToken.None);
                    return Results.Json(
                        new ErrorResponse($"The join could not be completed ({BeeMemoryBank.Sync.FailureText.Say(ex)}). Nothing was kept on this node: run the join again. " + await AbortNoteAsync()),
                        statusCode: 500);
                }


                try
                {
                    var challengeResp = await JoinHttp.BoundAsync(
                        t => http.PostAsync($"{remoteBase}/api/sync/challenge", null, t), ctx.RequestAborted);
                    challengeResp.EnsureSuccessStatusCode();
                    var challenge = await challengeResp.Content.ReadFromJsonAsync<ChallengeResponseDto>(JsonOptions)
                        ?? throw new InvalidOperationException("No challenge from remote");

                    var challengeBytes = Convert.FromBase64String(challenge.Challenge);
                    // V2: bound to the audience node's id. /api/sync/authenticate verifies against
                    // its own recorded identity and no longer accepts the unbound V1 tag, so a V1
                    // signature here would simply 401. First contact, so the anchor is the id the
                    // remote just declared — trust-on-first-use, same as the operator typing this
                    // URL and master password. See SnapshotJoinClient for the same reasoning.
                    var domainTag = "BMB-CHALLENGE-V2\0"u8.ToArray();
                    var challengePayload = domainTag
                        .Concat(challenge.ServerNodeId.ToByteArray())
                        .Concat(challengeBytes)
                        .ToArray();
                    var challengeSig = Ed25519Signer.Sign(privateKey, challengePayload);
                    Array.Clear(privateKey);

                    var authResp = await JoinHttp.BoundAsync(t => http.PostAsJsonAsync(
                        $"{remoteBase}/api/sync/authenticate",
                        new
                        {
                            NodeId = nodeId,
                            ChallengeB64 = challenge.Challenge,
                            SignatureB64 = Convert.ToBase64String(challengeSig),
                            ProtocolVersion = BeeMemoryBank.Sync.SyncProtocolVersion.Current,
                            Capabilities = BeeMemoryBank.Sync.Metadata.MetadataCapabilities.Advertised
                        }, JsonOptions, t), ctx.RequestAborted);
                    authResp.EnsureSuccessStatusCode();
                    var authToken = (await authResp.Content.ReadFromJsonAsync<AuthTokenDto>(JsonOptions))?.Token
                        ?? throw new InvalidOperationException("No token from remote");

                    using var snapReq = new HttpRequestMessage(HttpMethod.Get,
                        $"{remoteBase}/api/sync/snapshot/for-join");
                    snapReq.Headers.Authorization =
                        new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", authToken);

                    // The host builds the whole snapshot before it sends the first header, which takes minutes on a big vault; the 30-minute
                    // budget covers that wait and the body (as in SnapshotJoinClient), and the headers are read first so it is not
                    // spent on the body twice over.
                    using var snapBudget = CancellationTokenSource.CreateLinkedTokenSource(ctx.RequestAborted);
                    snapBudget.CancelAfter(TimeSpan.FromMinutes(30));
                    var snapResp = await http.SendAsync(snapReq, HttpCompletionOption.ResponseHeadersRead, snapBudget.Token);
                    snapResp.EnsureSuccessStatusCode();

                    var signatureB64 = snapResp.Headers.GetValues("X-BMB-Snapshot-Signature").FirstOrDefault()
                        ?? throw new InvalidOperationException("Missing signature header");
                    var sigBytes = Convert.FromBase64String(signatureB64);

                    var cpSeqHeader = snapResp.Headers.GetValues("X-BMB-Snapshot-CP-Seq").FirstOrDefault();
                    logger.LogInformation("Downloading snapshot for join (CP={Cp})", cpSeqHeader);

                    // In the data folder and owner-only, not the OS temp folder: the archive is the vault as the host has it, database in clear.
                    var tempTarGz = BeeMemoryBank.Core.IO.SnapshotStaging.NewArchive(snapshotService.DataPath);
                    try
                    {
                        await using (var fs = File.Create(tempTarGz))
                            await snapResp.Content.CopyToAsync(fs, snapBudget.Token);

                        var producerPubKey = Convert.FromBase64String(remote.Ed25519PublicKeyB64);
                        // A host that encrypts its metadata (protocol 4) sends the database sealed under the DEK this node just unwrapped;
                        // a plain archive from it is refused.
                        var (cpSeq, lamportTs) = await snapshotService.RestoreForJoinAsync(
                            tempTarGz, sigBytes, producerPubKey, snapshotDek,
                            requireEncrypted: joinResponse.RemoteNode.ProtocolVersion >= BeeMemoryBank.Sync.Metadata.EventClasses.SealedProtocol);

                        // Pull position at the checkpoint, clock past the imported rows (durably), initial sync done:
                        // the same tail as bmb join.
                        var cappedLamport = await BeeMemoryBank.Sync.SnapshotJoin.CompleteAsync(
                            remote.NodeId, cpSeq, lamportTs, syncPositionRepo, lamportClock, nodeRepo, dbConnFactory, logger);

                        if (req.Shared)
                        {
                            var accountsHome = ctx.RequestServices.GetService<BeeMemoryBank.Vault.SharedDoors.AccountsHomeService>();
                            if (accountsHome is not null)
                                await accountsHome.RecordSelfOwnershipAtJoinAsync(OwnershipKinds.Shared);
                        }

                        logger.LogInformation("Snapshot join complete. CP={Cp}, Lamport={Lamport}",
                            cpSeq, cappedLamport);

                        // After the import (which replaces the replicated tables): what the host said about its LAN endpoints and anchors, and the
                        // network it was reached through, trusted from now on (decision D1). Both best effort.
                        await Services.Lan.LanJoinExchange.NoteOtherSideAsync(ctx.RequestServices, remote.NodeId, joinResponse.Endpoints,
                            joinResponse.TlsLeafSpki, joinResponse.TlsCaKey, joinResponse.LanPort, logger);
                        if (!string.IsNullOrEmpty(lanDataPath) && code != null)
                            Services.Lan.LanJoinExchange.TrustPairingNetwork(lanDataPath, hostAddress, logger);
                    }
                    finally
                    {
                        if (File.Exists(tempTarGz)) File.Delete(tempTarGz);
                    }
                }
                catch (Exception ex)
                {
                    logger.LogError(ex, "Snapshot join failed after key setup; what was written is being taken back.");
                    var takenBack = await resetService.DiscardPendingSetupAsync("join: the snapshot could not be imported", CancellationToken.None);
                    return Results.Json(
                        new ErrorResponse(
                            $"Key exchange succeeded but snapshot import failed ({BeeMemoryBank.Sync.FailureText.Say(ex)}). "
                            + (takenBack ? "Nothing was kept on this node: run the join again. "
                                         : "What was written could not be removed now; it is removed when this node starts again, and the join is then run again. ")
                            + await AbortNoteAsync()),
                        statusCode: 500);
                }
                finally
                {
                    Array.Clear(snapshotDek);
                }

                // The joined node is encrypted under the password it was given, like every node that is set up (BMB-306). It joined an activated node, so the
                // activation came with the snapshot and there is nothing to switch on. A node that cannot be encrypted is taken back, and the host is told.
                return await SealNewNodeAsync(ctx.RequestServices, resetService, loggerFactory, req.Password, activateMetadata: false, afterFailure: () => AbortNoteAsync());
            }
            finally
            {
                _initLock.Release();
            }
        })
            .SingleFlight("node-init", "The setup of this node");

        // Superadmin AND non-agent, on top of the group's internal-key gate. This is the most
        // destructive call in the product — the master password alone must never be enough to
        // reach it, or it becomes a public password oracle whose reward for a correct guess is
        // wiping the node. The wipe itself lives in NodeResetService
        // (shared with `bmb init reset`, the host-only path for when nobody can sign in any more).
        //
        // RequireNonAgent matters because a superadmin's MCP agent inherits its owner's
        // IsSuperadmin flag by design (see AgentAuthMiddleware). Destroying the node is not
        // something an agent should ever be able to do on its owner's behalf.
        group.MapPost("/reset", async (
            ResetRequest req,
            HttpContext ctx,
            NodeResetService resetService) =>
        {
            var initiatedBy = "api remote_ip=" + (ctx.Connection.RemoteIpAddress?.ToString() ?? "unknown");
            try
            {
                var result = await resetService.ResetAsync(req.MasterPassword, initiatedBy, ctx.RequestAborted);
                // A sealed node is a plain, empty node with no database file now (docs/design/step-b-spec.md 13.1): the schema is made again for Setup.
                if (result.Outcome == NodeResetOutcome.Done && result.WasSealed)
                {
                    await Startup.ApiStartWork.RunMigrationsAsync(ctx.RequestServices);
                    await Startup.ApiStartWork.InitializeChatAsync(ctx.RequestServices);
                }
                return result.Outcome switch
                {
                    NodeResetOutcome.NotInitialized =>
                        Results.BadRequest(new ErrorResponse("Node is not initialized — nothing to reset")),
                    NodeResetOutcome.InvalidPassword =>
                        Results.Json(new ErrorResponse("Invalid master password"), statusCode: 403),
                    _ => Results.Ok(new { success = true, message = "Node reset — go to /Setup to rejoin" }),
                };
            }
            catch (Exception ex)
            {
                ctx.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger("BeeMemoryBank.Api.InitEndpoints").LogError(ex, "Node reset failed ({Type})", ex.GetType().Name);
                return Results.Json(new ErrorResponse("Reset failed. The details are in this node's log."), statusCode: 500);
            }
        }).RequireSuperadmin().RequireNonAgent()
            .SingleFlight("node-init", "The setup of this node");
    }

    /// <summary>
    /// A setup or a join writes in the open before it encrypts, so a host that cannot encrypt (it was composed without the encrypted-database services, or
    /// without the seal intent) refuses it before the first write, with the reason, instead of ending in a node that stays open.
    /// </summary>
    private static IResult? CannotEncrypt(IServiceProvider services) =>
        services.GetService<FreshNodeSealing>() is not null && services.GetService<ISealIntents>() is not null
            ? null
            : Results.Json(new ErrorResponse("This node was started without the encrypted-database services, so it cannot be set up."), statusCode: 500);

    /// <summary>
    /// The end of every setup (BMB-306): the new node's database is encrypted under the master password it was given - and, for a node that starts a
    /// network, metadata encryption is on - or the setup did not happen. A node that could not be encrypted is taken back to the empty node it was
    /// (it holds nothing yet but the identity it was just given), so that no installation ever runs with its database in the open; a node that is
    /// encrypted but kept locked (the migration says so) is left as it is.
    /// </summary>
    internal static async Task<IResult> SealNewNodeAsync(
        IServiceProvider services, NodeResetService resetService, ILoggerFactory loggerFactory, string masterPassword, bool activateMetadata,
        Func<Task<string>>? afterFailure = null)
    {
        var logger = loggerFactory.CreateLogger("BeeMemoryBank.Api.InitEndpoints");
        // Resolved here, not as a parameter of the route: a host that is composed without the encrypted-database services (AddSealedVault) still builds its
        // route table, and only a setup through it fails - closed, with the reason - instead of ending in an unencrypted node.
        var sealing = services.GetService<FreshNodeSealing>();

        try
        {
            if (sealing is null)
                throw new FreshNodeSealingException("This node was started without the encrypted-database services, so it cannot be encrypted.", nodeIsEncrypted: false);

            // From here on this node owes its first administrator the blocking recovery-key step (release 2.7.5). Written
            // before the seal, into the same database the seal encrypts; a setup that is taken back whole keeps nothing.
            await services.GetRequiredService<INodeIdentityRepository>().SetRecoveryKeyRequiredAsync(true);

            // Not cancelled by the caller going away: a setup that stops half-way is the one case that would leave a node in the open.
            await sealing.SealAsync(masterPassword, activateMetadata, CancellationToken.None);
            return Results.Ok(new { success = true });
        }
        catch (FreshNodeSealingException ex)
        {
            logger.LogError("The new node could not be set up encrypted: {Message}", ex.Message);
            // Encrypted, or a restart makes it so (the message says which): not a node to take back, and the host that was joined keeps its peer.
            if (ex.LeaveAsItIs)
                return Results.Json(new ErrorResponse(ex.RestartFinishes ? ex.Message
                    : ex.Message + " The node is encrypted and locked; unlock it with the master password."), statusCode: 500);

            var told = afterFailure is null ? "" : " " + await afterFailure();
            try
            {
                // The intent says this node is not a node yet: its rows go without asking for a password. When that cannot be done, the reset (which
                // does ask) is the second try; and a node that is neither taken back nor encrypted is wiped at its next start.
                if (!await resetService.DiscardPendingSetupAsync("setup: encrypting the new node failed", CancellationToken.None))
                    await resetService.ResetAsync(masterPassword, "setup: encrypting the new node failed", CancellationToken.None);
            }
            catch (Exception resetEx) when (resetEx is not OperationCanceledException)
            {
                logger.LogError(resetEx, "The new node could not be taken back after its encryption failed ({Type}).", resetEx.GetType().Name);
                return Results.Json(new ErrorResponse(ex.Message + " The setup could not be undone either: reset this node (bmb init reset) and set it up again." + told), statusCode: 500);
            }
            return Results.Json(new ErrorResponse(ex.Message + " Nothing was kept: run the setup again." + told), statusCode: 500);
        }
    }

    private sealed record JoinResponseDto(
        JoinRemoteNodeDto RemoteNode,
        JoinKeySlotDto KeySlot,
        List<JoinWhitelistEntryDto>? Whitelist,
        List<BeeMemoryBank.Sync.NodeEndpointEntry>? Endpoints = null,
        string? TlsLeafSpki = null,
        string? TlsCaKey = null,
        int? LanPort = null,
        List<BeeMemoryBank.Sync.JoinRevokedPeer>? RevokedPeers = null,
        string? JoinedAsDisplayName = null);

    private sealed record JoinRemoteNodeDto(Guid NodeId, string DisplayName, string Ed25519PublicKeyB64, int ProtocolVersion,
        string? Ownership = null, Guid? OwnerPersonId = null, string? OwnerLabel = null, BeeMemoryBank.Sync.JoinVersion? OwnershipVersion = null);

    private sealed record JoinWhitelistEntryDto(
        Guid NodeId,
        string DisplayName,
        string Ed25519PublicKeyB64,
        string? ApiAddress,
        bool IsSuperadmin = false,
        string? TlsTrust = null,
        string? TlsSpki = null,
        BeeMemoryBank.Sync.JoinPeerVersions? Versions = null,
        string? Ownership = null,
        Guid? OwnerPersonId = null,
        string? OwnerLabel = null);

    private sealed record JoinKeySlotDto(
        string EncryptedMasterDekB64,
        string IvB64,
        string SaltB64,
        int ArgonMemory,
        int ArgonIterations,
        int ArgonParallelism);

    private sealed record ChallengeResponseDto(string Challenge, Guid ServerNodeId);
    private sealed record AuthTokenDto(string Token);
}
