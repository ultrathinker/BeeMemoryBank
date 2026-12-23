using BeeMemoryBank.Vault.Sealed;
using System.Data;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using BeeMemoryBank.Core.Interfaces;
using BeeMemoryBank.Core.Models;
using BeeMemoryBank.Core.Services;
using BeeMemoryBank.Crypto;
using BeeMemoryBank.Storage.Sqlite;
using BeeMemoryBank.Sync;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace BeeMemoryBank.Cli.Commands;

public static class JoinCommand
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    public static async Task<int> HandleAsync(
        string dataPath,
        string remoteUrl,
        string password,
        string displayName,
        bool allowInsecureHttp = false,
        TextWriter? output = null,
        string? joinCode = null,
        TimeSpan? requestTimeout = null,
        TimeSpan? abortTimeout = null,
        string? passwordHint = null,
        bool iSavedTheKey = false,
        string? login = null,
        bool shared = false)
    {
        output ??= Console.Out;
        using var flow = BeeMemoryBank.AppPaths.SealIntent.Flow.Enter();   // what a take-back may remove is what THIS command began

        // A join creates this node's first administrator, so it also owes the mandatory hint. The command line
        // (Program) always supplies one; this layer still accepts null for tests and internal callers, like
        // UserService does.
        if (passwordHint != null && PasswordHintPolicy.Validate(passwordHint, password, displayName) is { } hintProblem)
        {
            await output.WriteLineAsync($"Error: {hintProblem}");
            return 2;
        }

        // A join code from the other computer's Connect a device card (address, one-time token, certificate pin) replaces the
        // address: the join goes only to the computer whose key the code pins, and /api/join carries the code's token.
        JoinCode? code = null;
        if (!string.IsNullOrWhiteSpace(joinCode))
        {
            if (!JoinCode.TryParse(joinCode, out code))
            {
                await output.WriteLineAsync($"Error: {JoinCode.NotValidMessage}");
                return 2;
            }
            remoteUrl = code.Address;
        }
        else if (string.IsNullOrWhiteSpace(remoteUrl))
        {
            await output.WriteLineAsync("Error: give the other node's address (--remote) or the join code it shows (--code).");
            return 2;
        }

        // Reject plain http:// for non-loopback unless operator explicitly opts in.
        // Threat: a network attacker can MITM a plain-HTTP join, swap pubkeys in the
        // JoinResponse.Whitelist, and have us add their key with status='A'. They
        // can't forge events from real cluster nodes (don't have the private keys),
        // but they can DoS our sync (real events fail signature verify against
        // attacker pubkeys) and could later exfiltrate signed challenges if their
        // injected URL becomes a seeder. Forcing HTTPS closes the join-time MITM.
        // Local LAN deployments can opt in via --allow-insecure-http.
        if (Uri.TryCreate(remoteUrl, UriKind.Absolute, out var parsedUrl)
            && parsedUrl.Scheme == Uri.UriSchemeHttp
            && !allowInsecureHttp
            && !IsLoopbackOrPrivateLan(parsedUrl.Host))
        {
            await output.WriteLineAsync($"Error: refusing to join over plain HTTP to non-loopback/non-LAN host '{parsedUrl.Host}'.");
            await output.WriteLineAsync("Reasons: plain HTTP allows a network attacker to MITM the JoinResponse, including the");
            await output.WriteLineAsync("inherited peer pubkeys. Use https:// (TLS) for any join over an untrusted network.");
            await output.WriteLineAsync("If you really want to join over plain HTTP (e.g. trusted lab/LAN), pass --allow-insecure-http.");
            return 2;
        }

        // What was typed, or what the code carried, goes through the one policy for an address before a request is built from it.
        var target = BeeMemoryBank.Sync.PeerAddressPolicy.Canonicalize(remoteUrl);
        if (!target.Ok)
        {
            await output.WriteLineAsync($"Error: this computer cannot be joined through that address: {target.Refusal}");
            return 2;
        }
        remoteUrl = target.Address!;

        await using var services = await CliServiceProvider.CreateAsync(dataPath, forFreshSeal: true);
        using var scope = services.CreateScope();

        var nodeRepo = scope.ServiceProvider.GetRequiredService<INodeIdentityRepository>();
        var keySlotRepo = scope.ServiceProvider.GetRequiredService<IKeySlotRepository>();
        var whitelistRepo = scope.ServiceProvider.GetRequiredService<IWhitelistRepository>();
        var userRepo = scope.ServiceProvider.GetRequiredService<IUserRepository>();
        var dbFactory = scope.ServiceProvider.GetRequiredService<IDbConnectionFactory>();
        var syncPositionRepo = scope.ServiceProvider.GetRequiredService<ISyncPositionRepository>();
        var clock = scope.ServiceProvider.GetRequiredService<ILamportClock>();
        var loggerFactory = scope.ServiceProvider.GetRequiredService<ILoggerFactory>();

        if (await nodeRepo.GetAsync() != null)
        {
            await output.WriteLineAsync("Error: node is already initialized. Delete the DB to re-join.");
            return 1;
        }

        // A process that cannot encrypt what it is about to receive does not start the join: nothing is asked of the other computer and nothing is
        // written (a composition without the sealing service used to finish the join without encrypting it).
        var sealing = scope.ServiceProvider.GetRequiredService<FreshNodeSealing>();
        var intents = scope.ServiceProvider.GetRequiredService<ISealIntents>();
        var reset = scope.ServiceProvider.GetRequiredService<NodeResetService>();

        // What an earlier join killed half-way left in the staging folder (the downloaded archive, the extracted database).
        BeeMemoryBank.Core.IO.SnapshotStaging.Sweep(DataDirOf(scope.ServiceProvider));

        var (publicKey, privateKey) = Ed25519Signer.GenerateKeyPair();
        var nodeId = Guid.NewGuid();

        await output.WriteLineAsync($"Generated nodeId: {nodeId}");
        await output.WriteLineAsync($"Connecting to {remoteUrl}...");

        // No redirects: the join carries the master password, and a 307/308 would resend it elsewhere.
        // With a code, TLS completes only with the key the code pins (the other computer's certificate is from its own local
        // authority, which nothing here trusts).
        // The client has no timeout of its own: each request of the key exchange is bounded below, and the snapshot request, whose first header
        // comes only after the host has built the whole snapshot, by the snapshot client's own 30-minute budget.
        using var http = JoinHttp.CreateClient(code?.SpkiPin);
        var joinRequest = new
        {
            masterPassword = password,
            nodeId = nodeId,
            displayName = displayName,
            ed25519PublicKeyB64 = Convert.ToBase64String(publicKey),
            apiAddress = (string?)null,
            // A fresh node has applied no activation: it declares 3 and says what it can read (docs/design/step-a-spec.md 5.1, 11).
            protocolVersion = SyncProtocolVersion.Current,
            capabilities = BeeMemoryBank.Sync.Metadata.MetadataCapabilities.Advertised,
            login = string.IsNullOrWhiteSpace(login) ? null : login.Trim(),
            ownership = shared ? OwnershipKinds.Shared : null
        };

        // The host writes this node's row as soon as it accepts the join. From there on a failure leaves that row behind unless the host
        // is told (POST /api/join/abort). Best effort: a host or proxy that does not know the route, or does not answer, keeps today's
        // sentence that names the row, and nothing here replaces the error that made the join fail.
        var hostTold = false;
        async Task TellHostAsync(bool rowCertain = true)
        {
            if (hostTold) return;
            hostTold = true;
            var outcome = await JoinAbortClient.TryAbortAsync(http, remoteUrl, password, nodeId, publicKey, code?.Token, abortTimeout ?? requestTimeout);
            await output.WriteLineAsync(outcome.HostForgot()
                ? $"The other computer was told and no longer lists this node ('{displayName}', {nodeId})."
                : StillListsSentence(displayName, nodeId, rowCertain));
        }

        HttpResponseMessage response;
        try
        {
            using var joinMessage = new HttpRequestMessage(HttpMethod.Post, $"{remoteUrl.TrimEnd('/')}/api/join")
            {
                Content = JsonContent.Create(joinRequest, options: JsonOptions)
            };
            if (code?.Token != null) joinMessage.Headers.Add(JoinCode.TokenHeader, code.Token);
            response = await JoinHttp.BoundAsync(t => http.SendAsync(joinMessage, t), limit: requestTimeout);
        }
        catch (HttpRequestException ex) when (code != null)
        {
            await output.WriteLineAsync($"Error: {JoinCode.DescribeConnectionFailure(ex)}");
            if (JoinAbortClient.MayHaveReachedHost(ex)) await TellHostAsync(rowCertain: false);
            return 1;
        }
        catch (Exception ex)
        {
            await output.WriteLineAsync($"Connection error: {BeeMemoryBank.Sync.PeerContactLog.Describe(ex)}");
            if (ex is HttpRequestException unanswered && JoinAbortClient.MayHaveReachedHost(unanswered)) await TellHostAsync(rowCertain: false);
            return 1;
        }

        if (!response.IsSuccessStatusCode)
        {
            // A blind node has no join door at all (only its sync and pairing surface is mapped): say what to do instead
            // of showing a bare 404.
            if (response.StatusCode == System.Net.HttpStatusCode.NotFound && await IsBlindNodeAsync(http, remoteUrl, requestTimeout))
            {
                await output.WriteLineAsync(
                    "Error: the remote node is a blind node. It keeps only encrypted data and cannot give a new node the vault's key " +
                    "or its notes. Join a node that holds the data (a full node) instead.");
                return 1;
            }
            // The other computer's answer is told by its STATUS: through a code its door says one of two things (JoinCode.DescribeDoorAnswer); what its body
            // says is its own text and is never shown.
            var doorSaid = code != null ? JoinCode.DescribeDoorAnswer((int)response.StatusCode) : null;
            await output.WriteLineAsync($"Error from remote node ({(int)response.StatusCode}){(doorSaid != null ? ": " + doorSaid : "")}");
            // A server-side failure (a proxy that gave up while the host went on) may have come after the host wrote the row.
            if ((int)response.StatusCode >= 500) await TellHostAsync(rowCertain: false);
            return 1;
        }

        // From the host's answer on, the host holds this node's row, so any failure before the first local write (an answer that
        // cannot be read or lacks a part, a field that is not base64, keys that cannot be wrapped) must take that row back as well.
        // The checks inside do it themselves and return; the catch is for what they do not name.
        JoinResponseDto joinResponse;
        byte[] masterDek = [];
        // The DEK the snapshot is opened with after activation (docs/design/step-a-spec.md 11): a copy, kept from the unwrap to the end of the import.
        byte[] snapshotDek = [];
        byte[] localSalt, localEncryptedDek, localIv, localDoorPublicKey;
        string localDekFingerprint;
        DateTime now;
        NodeIdentity identity;
        try
        {
            var answer = await response.Content.ReadFromJsonAsync<JoinResponseDto>(JsonOptions);
            if (answer == null)
            {
                await output.WriteLineAsync("Error: empty response from remote node");
                await TellHostAsync();
                return 1;
            }
            joinResponse = answer;
            if (joinResponse.RemoteNode == null || joinResponse.KeySlot == null)
                throw new InvalidOperationException("the answer of the remote node is incomplete");

            await output.WriteLineAsync($"Received response from node '{joinResponse.RemoteNode.DisplayName}'");
            if (!string.IsNullOrWhiteSpace(joinResponse.JoinedAsDisplayName))
                await output.WriteLineAsync($"Joined as {joinResponse.JoinedAsDisplayName}");

            // The same gates as the Setup page's join (InitEndpoints), before anything is written here: this node starts
            // from the host's snapshot and log, so the host must speak this node's sync protocol.
            var hostProtocol = joinResponse.RemoteNode.ProtocolVersion;
            if (hostProtocol > BeeMemoryBank.Sync.Metadata.EventClasses.SealedProtocol)
            {
                await output.WriteLineAsync(
                    $"Error: cannot join: remote node protocol version ({hostProtocol}) is higher than local version ({BeeMemoryBank.Sync.Metadata.EventClasses.SealedProtocol}). Update this node first.");
                await TellHostAsync();
                return 1;
            }
            if (!SyncProtocolVersion.IsCompatiblePeer(hostProtocol))
            {
                await output.WriteLineAsync(
                    $"Error: cannot join: remote node protocol version ({hostProtocol}) is below {SyncProtocolVersion.MinPeer}; update it first.");
                await TellHostAsync();
                return 1;
            }

            // A new node joins only a node that encrypts its metadata (protocol 4): to an older one it is refused, with nothing written here.
            if (SyncProtocolVersion.JoinRefusal(hostProtocol) is { } notEncrypted)
            {
                await output.WriteLineAsync("Error: " + notEncrypted);
                await TellHostAsync();
                return 1;
            }

            var slot = joinResponse.KeySlot;
            var encryptedMasterDek = Convert.FromBase64String(slot.EncryptedMasterDekB64);
            var iv = Convert.FromBase64String(slot.IvB64);
            var remoteSalt = Convert.FromBase64String(slot.SaltB64);

            // The peer chose these numbers; refuse hostile ones before committing memory to them.
            try
            {
                KeyDerivation.ValidateUntrustedParameters(slot.ArgonMemory, slot.ArgonIterations, slot.ArgonParallelism);
            }
            catch (System.Security.Cryptography.CryptographicException ex)
            {
                await output.WriteLineAsync("Error: the remote node sent a key slot with parameters this node does not accept.");
                await TellHostAsync();
                return 1;
            }

            try
            {
                var kek = KeyDerivation.DeriveKek(password, remoteSalt,
                    slot.ArgonMemory, slot.ArgonIterations, slot.ArgonParallelism);
                masterDek = MasterKeyManager.UnwrapMasterDek(encryptedMasterDek, iv, kek);
            }
            catch (KdfBusyException)
            {
                await output.WriteLineAsync("Error: too many password checks in progress, try again in a moment");
                await TellHostAsync();
                return 1;
            }
            catch
            {
                await output.WriteLineAsync("Error: failed to decrypt Master DEK (incorrect password?)");
                await TellHostAsync();
                return 1;
            }

            await output.WriteLineAsync("Master DEK received and decrypted");

            localSalt = KeyDerivation.GenerateSalt();
            var localKek = KeyDerivation.DeriveKek(password, localSalt);
            // This node's first door is a sealed (v2) door (ADR 0012).
            var localDoor = Doors.Seal(KeySlotTypes.User, localKek, localSalt, masterDek);
            Array.Clear(localKek);
            (localEncryptedDek, localIv, localDoorPublicKey, localDekFingerprint) = (localDoor.Box, localDoor.Iv, localDoor.PublicKey, localDoor.DekFingerprint);

            now = DateTime.UtcNow;

            // The raw private key stays in memory until the snapshot is downloaded: the host's challenge is signed with it.
            // Cleared in the finally below.
            var (wrappedPk, pkIv) = NodeIdentityVault.EncryptPrivateKey(privateKey, masterDek, nodeId);

            identity = new NodeIdentity
            {
                NodeId = nodeId,
                DisplayName = displayName,
                Ed25519PublicKey = publicKey,
                Ed25519PrivateKey = wrappedPk,
                Ed25519PrivateKeyIV = pkIv,
                Ed25519PrivateKeyV = 1,
                // Set once the snapshot is in (SnapshotJoin.CompleteAsync).
                InitialSyncCompleted = false,
                CreatedAt = now
            };
        }
        catch (Exception ex)
        {
            Array.Clear(privateKey);
            Array.Clear(masterDek);
            await output.WriteLineAsync($"Error: the join could not be completed ({BeeMemoryBank.Sync.FailureText.Say(ex)}).");
            await TellHostAsync();
            return 1;
        }


        // From the first row written here to the end of the snapshot step, any failure takes the node back to "not
        // joined" (NodeResetService.DiscardPendingSetupAsync: every table and the media files go), and a process that is cut
        // here is wiped by the next start (SealIntent): a retry then starts clean instead of hitting "already initialized",
        // and nothing half-made is left that says it joined.
        var remote = joinResponse.RemoteNode;
        long cpSeq;
        long articleCount;
        var step = "writing this node's own records";
        try
        {
            // From the first row of this node to the encrypted database, a cut is a join the next start wipes (SealIntent).
            intents.Begin(BeeMemoryBank.AppPaths.SealIntent.KindJoin);
            await nodeRepo.CreateAsync(identity);

            var localSlot = new MasterKeyStore
            {
                SlotType = "user",
                EncryptedMasterDek = localEncryptedDek,
                IV = localIv,
                Salt = localSalt,
                DoorVersion = Doors.V2,
                DoorPublicKey = localDoorPublicKey,
                DekFingerprint = localDekFingerprint,
                ArgonMemory = CryptoConstants.DefaultArgonMemory,
                ArgonIterations = CryptoConstants.DefaultArgonIterations,
                ArgonParallelism = CryptoConstants.DefaultArgonParallelism,
                CreatedAt = now
            };
            var localSlotId = await keySlotRepo.CreateAsync(localSlot);

            var user = new User
            {
                Username = displayName,
                DisplayName = displayName,
                PasswordHash = UserService.HashPassword(password),
                PasswordHint = passwordHint == null ? null : PasswordHintPolicy.NormalizeAndValidate(passwordHint, password, displayName),
                Role = UserRoles.Superadmin,
                AccessMode = AccessModes.Listed,
                KeySlotId = localSlotId,
                IsActive = true,
                CreatedAt = now
            };
            await userRepo.CreateAsync(user);

            var sentinel = MasterKeyManager.ComputeSentinel(masterDek);
            await nodeRepo.StoreSentinelAsync(sentinel);

            using (var conn = dbFactory.CreateConnection())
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

            var selfEntry = new WhitelistEntry
            {
                NodeId = nodeId,
                DisplayName = displayName,
                Ed25519PublicKey = publicKey,
                Status = "A",
                CreatedAt = now,
                UpdatedAt = now
            };
            await whitelistRepo.CreateAsync(selfEntry);

            var (remoteOwnership, remoteOwnerPid, remoteOwnerLabel) =
                OwnershipKinds.Resolve(remote.Ownership, remote.OwnerPersonId, remote.OwnerLabel);
            var remoteEntry = new WhitelistEntry
            {
                NodeId = remote.NodeId,
                DisplayName = remote.DisplayName,
                Ed25519PublicKey = Convert.FromBase64String(remote.Ed25519PublicKeyB64),
                ApiAddress = BeeMemoryBank.Sync.PeerAddressPolicy.ForStorage(remoteUrl),
                Status = "A",
                CreatedAt = now,
                UpdatedAt = now,
                // The host just proved it holds the master password by handing over a slot it opens,
                // and it records this node as a superadmin for the same reason (JoinAuthority, BMB-42).
                IsSuperadmin = JoinAuthority.ForPasswordPeer(remote.NodeId),
                // The key the code pinned is the key this node dials it by from now on (SpkiPinRegistry).
                TlsSpki = code?.SpkiPin,
                Ownership = remoteOwnership,
                OwnerPersonId = remoteOwnerPid,
                OwnerLabel = remoteOwnerLabel,
                NeedsReview = !OwnershipKinds.IsKnown(remoteOwnership),
            };
            if (OwnershipKinds.IsKnown(remoteOwnership)
                && remote.OwnershipVersion is { LamportTs: > 0 and < SnapshotJoin.MaxAcceptedLamport } ownVer)
                remoteEntry.SetVersionOf(WhitelistConcerns.Ownership, RowVersion.Of(ownVer.LamportTs, ownVer.SourceNodeId));
            await whitelistRepo.CreateAsync(remoteEntry);

            // Inherit other peers from the remote's whitelist (for transitive trust in
            // multi-hop topologies: when joining B, get A's pubkey too so events relayed
            // by B can be signature-verified). Mirrors mobile NodeSetupService behaviour.
            if (joinResponse.Whitelist != null)
            {
                foreach (var entry in joinResponse.Whitelist)
                {
                    if (entry.NodeId == nodeId) continue;
                    if (entry.NodeId == remote.NodeId) continue;
                    if (await whitelistRepo.GetByNodeIdAsync(entry.NodeId) != null) continue;
                    // The key the host dials this peer by (see JoinTls); a pin that is not a pin leaves the peer out, not unpinned.
                    if (!JoinTls.TryInherit(entry.TlsTrust, entry.TlsSpki, out var tlsTrust, out var tlsSpki))
                    {
                        await output.WriteLineAsync($"  Skipping peer {entry.DisplayName} ({entry.NodeId}): the host sent a TLS pin that is not a pin");
                        continue;
                    }
                    try
                    {
                        var (entryOwnership, entryOwnerPid, entryOwnerLabel) =
                            OwnershipKinds.Resolve(entry.Ownership, entry.OwnerPersonId, entry.OwnerLabel);
                        var inherited = new WhitelistEntry
                        {
                            NodeId = entry.NodeId,
                            DisplayName = entry.DisplayName,
                            Ed25519PublicKey = Convert.FromBase64String(entry.Ed25519PublicKeyB64),
                            ApiAddress = BeeMemoryBank.Sync.PeerAddressPolicy.ForStorage(entry.ApiAddress),
                            Status = "A",
                            CreatedAt = now,
                            UpdatedAt = now,
                            // Without it every other superadmin of the mesh is a plain peer here, and
                            // their whitelist/hard-delete/restore events are refused on this node only.
                            IsSuperadmin = JoinAuthority.ForInheritedPeer(entry.NodeId, entry.IsSuperadmin),
                            TlsTrust = tlsTrust,
                            TlsSpki = tlsSpki,
                            Ownership = entryOwnership,
                            OwnerPersonId = entryOwnerPid,
                            OwnerLabel = entryOwnerLabel,
                            NeedsReview = !OwnershipKinds.IsKnown(entryOwnership),
                        };
                        // The host's version of each field (none from a 2.7.5 host): later events are judged here as they are there.
                        JoinRevocations.Inherit(inherited, entry.Versions);
                        await whitelistRepo.CreateAsync(inherited);
                    }
                    catch (Microsoft.Data.Sqlite.SqliteException ex)
                    {
                        // SQLITE_CONSTRAINT (19) — duplicate node_id from a prior partial join.
                        // Tolerate; everything else surfaces so a malformed pubkey or schema drift
                        // doesn't silently produce a peer with garbled key (events would later fail
                        // signature verification with no visible root cause).
                        if (ex.SqliteErrorCode != 19)
                            await output.WriteLineAsync($"  Skipping peer {entry.DisplayName} ({entry.NodeId}): SQLite error {ex.SqliteErrorCode}");
                    }
                    catch (FormatException ex)
                    {
                        await output.WriteLineAsync($"  Skipping peer {entry.DisplayName} ({entry.NodeId}): bad base64 pubkey");
                    }
                    catch (Exception ex)
                    {
                        await output.WriteLineAsync($"  Skipping peer {entry.DisplayName} ({entry.NodeId}): {ex.GetType().Name}");
                    }
                }
            }

            // The peers the host has revoked (a host of 2.7.5 or older sends none): kept as revoked rows, so an old add for one of them that another
            // node's log delivers later is refused here as it is on the host.
            await JoinRevocations.ImportAsync(whitelistRepo, joinResponse.RevokedPeers, nodeId, remote.NodeId, loggerFactory.CreateLogger("BeeMemoryBank.Cli.Join"));

            // The snapshot (BMB-81): the vault as the host has it, signed by the host. Without it this node would start its
            // sync from sequence 0, which a host that ever compacted its log (or was re-keyed) answers with 410 forever: an
            // empty node that said it had joined. Same client as the phone's join, over the same http client, so a join
            // code's pin covers the challenge, the authentication and the download too. Its download is bounded by its own
            // 30-minute budget (ResponseHeadersRead), not by the 30-second limit of the requests above.
            step = "taking the snapshot";
            await output.WriteLineAsync("Downloading the snapshot from the remote node...");
            var snapshotClient = new SnapshotJoinClient(
                http,
                scope.ServiceProvider.GetRequiredService<DbConnectionFactory>(),
                DataDirOf(scope.ServiceProvider),
                loggerFactory.CreateLogger<SnapshotJoinClient>(),
                requestTimeout,
                scope.ServiceProvider.GetRequiredService<BeeMemoryBank.Sync.Metadata.ISyncProtocolPolicy>());
            // A host that encrypts its metadata (protocol 4) sends the database sealed under the DEK this node just unwrapped; a plain
            // archive from it is refused.
            (cpSeq, var lamportTs) = await snapshotClient.DownloadAndImportAsync(
                remoteUrl, nodeId, privateKey, Convert.FromBase64String(remote.Ed25519PublicKeyB64),
                masterDek: snapshotDek,
                requireEncrypted: joinResponse.RemoteNode.ProtocolVersion >= BeeMemoryBank.Sync.Metadata.EventClasses.SealedProtocol);

            await SnapshotJoin.CompleteAsync(
                remote.NodeId, cpSeq, lamportTs, syncPositionRepo, clock, nodeRepo, dbFactory,
                loggerFactory.CreateLogger("BeeMemoryBank.Cli.Join"));

            if (shared)
            {
                var accountsHome = scope.ServiceProvider.GetService<BeeMemoryBank.Vault.SharedDoors.AccountsHomeService>();
                if (accountsHome is not null)
                    await accountsHome.RecordSelfOwnershipAtJoinAsync(OwnershipKinds.Shared);
            }

            using var countConn = dbFactory.CreateConnection();
            using var count = countConn.CreateCommand();
            count.CommandText = "SELECT COUNT(*) FROM tbl_article WHERE status = 'A'";
            articleCount = Convert.ToInt64(count.ExecuteScalar());
        }
        catch (Exception ex)
        {
            await output.WriteLineAsync($"Error: the key exchange succeeded, but the join failed while {step} ({BeeMemoryBank.Sync.FailureText.Say(ex)})");
            // Everything the join wrote goes - the identity and keys and the notes copied from the snapshot - so that no readable half of a node stays.
            // A join whose own begin was refused (another operation of this node is pending or running) wrote nothing, and takes nothing of that one back.
            if (ex is BeeMemoryBank.AppPaths.SealIntentException)
                await output.WriteLineAsync("Nothing was written on this node. Run `bmb join` again once the other operation has ended.");
            else if (await reset.DiscardPendingSetupAsync($"cli join: failed while {step}"))
                await output.WriteLineAsync("This node is not joined (everything the join wrote is gone), and `bmb join` can be run again.");
            else
                await output.WriteLineAsync(
                    "What the join wrote could not be removed now; it is removed when this node starts again (the next command), and `bmb join` can be run again then.");
            // The host recorded this node when the key exchange succeeded: ask it to take the row back.
            await TellHostAsync();
            return 1;
        }
        finally
        {
            Array.Clear(privateKey);
            Array.Clear(masterDek);
            Array.Clear(snapshotDek);
        }

        // A joined node owes the blocking recovery-key step. Written while the database is still plain: after the seal
        // it is encrypted and closed, and only an unlock could write to it.
        await nodeRepo.SetRecoveryKeyRequiredAsync(true);

        // The recovery key is minted while the database is still plain, so the seal below encrypts its slot with
        // everything else. Failure is not fatal: the web sign-in then shows the recovery-key step.
        string? recoveryKey = null;
        try
        {
            var session = scope.ServiceProvider.GetRequiredService<SessionService>();
            if (await session.UnlockAsync(password))
            {
                // The key belongs to the local superadmin this join created (release 2.12: a recovery key is personal).
                var localAdmin = await userRepo.GetByUsernameAsync(displayName);
                recoveryKey = await scope.ServiceProvider.GetRequiredService<KeyManagementService>().AddRecoveryKeyAsync(localAdmin?.Id);
                session.Lock();
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            await output.WriteLineAsync($"Note: no recovery key could be issued now ({ex.Message}). Sign in to the web UI to issue one.");
        }

        // The joined node is encrypted under the password it was given, like every node that is set up (BMB-306). It joined an activated node, so the
        // activation came with the snapshot and there is nothing to switch on.
        try
        {
            await sealing.SealAsync(password, activateMetadata: false);
        }
        catch (FreshNodeSealingException ex)
        {
            await output.WriteLineAsync($"Error: the key exchange and the snapshot succeeded, but {ex.Message}");
            if (!ex.LeaveAsItIs)
            {
                if (await reset.DiscardPendingSetupAsync("cli join: encrypting the joined node failed"))
                    await output.WriteLineAsync("This node is not joined (everything the join wrote is gone), and `bmb join` can be run again.");
                else
                    await output.WriteLineAsync("What the join wrote could not be removed now; it is removed when this node starts again, and `bmb join` can be run again then.");
                // The host keeps the peer of a node that is (or becomes, at its restart) joined and encrypted; it is told only of one that is gone.
                await TellHostAsync();
            }
            return 1;
        }

        await output.WriteLineAsync($"Node '{displayName}' successfully joined the network.");
        await output.WriteLineAsync($"Remote node: '{remote.DisplayName}' ({remote.NodeId})");
        if (joinResponse.Whitelist != null && joinResponse.Whitelist.Count > 0)
            await output.WriteLineAsync($"Inherited {joinResponse.Whitelist.Count} peer(s) from remote's whitelist.");
        await output.WriteLineAsync($"Imported {articleCount} note(s) from the snapshot (checkpoint {cpSeq}).");
        await output.WriteLineAsync("Start the services — synchronization continues from the snapshot automatically.");

        // The recovery-key step a new node owes (release 2.7.5), finished here when the command holds the key.
        if (recoveryKey is null)
        {
            await output.WriteLineAsync("No recovery key was issued. Sign in to the web UI: it will show one and ask you to save it.");
            return 0;
        }

        await output.WriteLineAsync("");
        await output.WriteLineAsync("Recovery key (write it down; it is shown only this once):");
        await output.WriteLineAsync("  " + recoveryKey);
        await output.WriteLineAsync("Without e-mail recovery, this key is the way back in if the master password is forgotten.");

        var acknowledged = iSavedTheKey || ConfirmKeyWasSaved();
        if (acknowledged)
        {
            // The node is sealed and closed now: open it for this one write, then lock it again.
            var session = scope.ServiceProvider.GetRequiredService<SessionService>();
            if (await session.UnlockAsync(password))
            {
                await nodeRepo.SetRecoveryKeyAcknowledgedAtAsync(DateTime.UtcNow);
                session.Lock();
                await output.WriteLineAsync("Recorded that you saved the recovery key.");
            }
            else
            {
                await output.WriteLineAsync("The confirmation could not be recorded; sign in to the web UI, where the recovery-key step will appear.");
            }
        }
        else
        {
            await output.WriteLineAsync("Not confirmed. The node will ask for the key again in the web app. Sign in to the web UI: the recovery-key step will appear and you can save a key there.");
        }
        return 0;
    }

    /// <summary>Asks for the confirmation when a person is at the terminal; a redirected stdin is never read.</summary>
    private static bool ConfirmKeyWasSaved()
    {
        if (Console.IsInputRedirected) return false;
        Console.Error.Write("Type 'yes' once you have written down the recovery key: ");
        return string.Equals(Console.ReadLine()?.Trim(), "yes", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// What the person has to do when the host could not be told to take the joiner's row back. <paramref name="rowCertain"/> is false
    /// when the join never got an answer, so the host may or may not have written the row.
    /// </summary>
    private static string StillListsSentence(string displayName, Guid nodeId, bool rowCertain) =>
        (rowCertain
            ? $"The other computer still lists this node ('{displayName}', {nodeId}) as a member that has never synced: revoke it "
            : $"If the other computer recorded this node ('{displayName}', {nodeId}) before the connection failed, it lists it as a member that has never synced: revoke it ")
        + "there (Admin > Devices, this node's page, Revoke), or it holds back compaction of that computer's event log.";

    /// <summary>The node's data folder as the provider resolved it (a re-key swap can redirect it): where media goes.</summary>
    private static string DataDirOf(IServiceProvider services) =>
        Path.GetDirectoryName(services.GetRequiredService<MediaStorageOptions>().MediaDir)!;

    /// <summary>
    /// Whether the node at <paramref name="remoteUrl"/> is a blind node: its sync challenge (mapped in that role) names
    /// it, and a blind node's id carries the mark (BlindNodeId). Any failure means "cannot tell", never "blind".
    /// </summary>
    private static async Task<bool> IsBlindNodeAsync(HttpClient http, string remoteUrl, TimeSpan? requestTimeout)
    {
        try
        {
            using var resp = await JoinHttp.BoundAsync(t => http.PostAsync($"{remoteUrl.TrimEnd('/')}/api/sync/challenge", null, t), limit: requestTimeout);
            if (!resp.IsSuccessStatusCode) return false;
            using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync());
            return doc.RootElement.TryGetProperty("serverNodeId", out var id)
                && id.TryGetGuid(out var serverNodeId)
                && BlindNodeId.IsBlind(serverNodeId);
        }
        catch
        {
            return false;
        }
    }

    private record JoinResponseDto(
        JoinRemoteNodeDto RemoteNode,
        JoinKeySlotDto KeySlot,
        List<JoinWhitelistEntryDto>? Whitelist,
        List<JoinRevokedPeer>? RevokedPeers = null,
        string? JoinedAsDisplayName = null);

    private record JoinWhitelistEntryDto(
        Guid NodeId,
        string DisplayName,
        string Ed25519PublicKeyB64,
        string? ApiAddress,
        bool IsSuperadmin = false,
        string? TlsTrust = null,
        string? TlsSpki = null,
        JoinPeerVersions? Versions = null,
        string? Ownership = null,
        Guid? OwnerPersonId = null,
        string? OwnerLabel = null);

    // ProtocolVersion: a host too old to send one is below every version this node can sync with (0).
    private record JoinRemoteNodeDto(Guid NodeId, string DisplayName, string Ed25519PublicKeyB64, int ProtocolVersion = 0,
        string? Ownership = null, Guid? OwnerPersonId = null, string? OwnerLabel = null, JoinVersion? OwnershipVersion = null);

    private record JoinKeySlotDto(
        string EncryptedMasterDekB64,
        string IvB64,
        string SaltB64,
        int ArgonMemory,
        int ArgonIterations,
        int ArgonParallelism);

    private static bool IsLoopbackOrPrivateLan(string host)
    {
        if (string.Equals(host, "localhost", StringComparison.OrdinalIgnoreCase)) return true;
        if (!System.Net.IPAddress.TryParse(host, out var ip)) return false;
        if (System.Net.IPAddress.IsLoopback(ip)) return true;
        var bytes = ip.GetAddressBytes();
        if (bytes.Length != 4) return false;  // IPv6 LAN ranges not handled here; explicit opt-in required
        if (bytes[0] == 10) return true;
        if (bytes[0] == 172 && bytes[1] >= 16 && bytes[1] <= 31) return true;
        if (bytes[0] == 192 && bytes[1] == 168) return true;
        return false;
    }
}
