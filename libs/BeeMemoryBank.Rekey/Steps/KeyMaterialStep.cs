using BeeMemoryBank.Storage.Sqlite;
using System.Security.Cryptography;
using BeeMemoryBank.Core.Interfaces;
using BeeMemoryBank.Core.Models;
using BeeMemoryBank.Core.Services;
using BeeMemoryBank.Crypto;
using BeeMemoryBank.Vault.Metadata;
using Dapper;

namespace BeeMemoryBank.Rekey.Steps;

/// <summary>
/// The key material of the copy (rekey-offline.md §2 step 3, §8.2; L). In one transaction:
/// <list type="bullet">
/// <item>D_c becomes the sentinel, and <c>dek_epoch</c> moves on;</item>
/// <item>the node's identity seed is sealed under D_c (a v=1 row is opened with the old key first; a legacy
///   plaintext v=0 row is sealed for the first time). Its public key and node id do not change;</item>
/// <item>the owner's slot is written again: D_c under the owner's password, with a fresh salt;</item>
/// <item>every other slot is removed (other users, recovery codes, the OS auto-unlock, update hand-offs);</item>
/// <item>every other user keeps its row (folder rules, authorship) but cannot sign in until the owner resets its
///   password: the hash is one of a secret nobody holds, and the slot link and sign-in stamp go, as with an admin
///   reset;</item>
/// <item>every remote API token is revoked, the owner's included;</item>
/// <item>every agent is revoked and its wrapped master key cleared, so no old agent key works at all;</item>
/// <item>the chain material of past rotations and the <c>retired-master-dek:*</c> rows are removed;</item>
/// <item>recovery boxes, their bookkeeping and the rotation links are removed. The owner's device box for D_c is
///   written at the first login after the re-key.</item>
/// <item>the metadata keys (docs/design/step-a-spec.md 4.1) are removed, all of them wrapped under old keys; an activated
///   vault gets one new generation-1 key under D_c. Nothing is logged: the re-keyed node is alone.</item>
/// </list>
/// After the transaction, a fresh <c>.internal-key</c> is written into the new vault. The chat key
/// (<c>tbl_node_data_key</c> row <c>chat</c>) is ChatRekeyStep's. Notes name what was cleared, for the
/// report page: <c>cleared-slot:&lt;slot&gt; &lt;user or kind&gt;</c>, <c>cleared-agent:&lt;id&gt; &lt;name&gt;</c> and
/// <c>reset-user:&lt;id&gt; &lt;username&gt;</c>. A vault whose owner slot belongs to no user (a legacy slot) is refused.
/// </summary>
public sealed class KeyMaterialStep : IRekeyStep, IRekeyOwnerCredentialConsumer
{
    private int? _ownerSlot;
    private string? _ownerPassword;

    public string Name => "KeyMaterial";

    private static readonly string[] RecoveryTables =
        ["tbl_recovery_box", "tbl_recovery_box_check", "tbl_recovery_box_pending_retire", "tbl_recovery_box_covered", "tbl_dek_retired_link"];

    public void SetOwnerCredential(int ownerSlotId, string ownerPassword) => (_ownerSlot, _ownerPassword) = (ownerSlotId, ownerPassword);

    public async Task<RekeyStepResult> RunAsync(RekeyContext ctx)
    {
        if (_ownerSlot is not { } ownerSlot || _ownerPassword is not { } password)
            throw new InvalidOperationException("The key-material step needs the owner's slot and password.");

        var db = ctx.Main;
        var dc = ctx.Keys.CampaignDek;
        var counts = new Dictionary<string, long>();
        var notes = new List<string>();

        // The owner is the user of the owner's slot. A legacy password slot belongs to no user; the start-up migration
        // gives it one, so such a vault is re-keyed after one start, not guessed at here.
        var ownerUser = await db.ExecuteScalarAsync<long?>(
            "SELECT id FROM tbl_user WHERE key_slot_id = @ownerSlot LIMIT 1", new { ownerSlot })
            ?? throw new InvalidOperationException(
                $"The owner's key slot {ownerSlot} belongs to no user (a legacy slot): start the node once, then re-key.");

        // The Argon2id work comes first, outside the transaction: every other user gets a password hash of a secret
        // nobody holds. Their old password fails at sign-in exactly as a wrong one does, same work and same answer,
        // and the owner's usual reset (Admin -> Users) sets a new one.
        var others = (await db.QueryAsync<(long Id, string Username)>(
            "SELECT id, username FROM tbl_user WHERE id <> @ownerUser ORDER BY id", new { ownerUser })).ToList();
        var lockedHashes = others.Select(_ => UserService.HashPassword(Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)))).ToList();
        var salt = KeyDerivation.GenerateSalt();
        var kek = KeyDerivation.DeriveKek(password, salt,
            CryptoConstants.DefaultArgonMemory, CryptoConstants.DefaultArgonIterations, CryptoConstants.DefaultArgonParallelism);
        // The owner's new door is a sealed (v2) door (ADR 0012) when the copy has the door columns of migration 046; a database from before
        // it keeps the v1 wrap of every earlier release (the next start migrates it, and the owner's first sign-in seals it again).
        var hasDoorColumns = await db.ExecuteScalarAsync<long>(
            "SELECT COUNT(*) FROM pragma_table_info('tbl_key_slot') WHERE name = 'door_public_key'") > 0;
        var ownerType = await db.ExecuteScalarAsync<string?>("SELECT slot_type FROM tbl_key_slot WHERE slot_id = @ownerSlot", new { ownerSlot })
            ?? KeySlotTypes.User;
        byte[] ownerWrapped, ownerIv;
        byte[]? ownerDoorPublicKey = null;
        try
        {
            if (hasDoorColumns && ownerType != KeySlotTypes.Password)
            {
                var door = Doors.Seal(ownerType, kek, salt, dc);
                (ownerWrapped, ownerIv, ownerDoorPublicKey) = (door.Box, door.Iv, door.PublicKey);
            }
            else
            {
                (ownerWrapped, ownerIv) = MasterKeyManager.WrapMasterDek(dc, kek);
            }
        }
        finally { CryptographicOperations.ZeroMemory(kek); }

        using var tx = db.BeginWriteTransaction();

        // The identity seed: sealed under D_c, whatever it was sealed under before.
        var id = await db.QuerySingleAsync<(string NodeId, byte[] Pk, byte[]? Iv, long V, byte[] Pub)>(
            @"SELECT node_id, ed25519_private_key, ed25519_private_key_iv, ed25519_private_key_v, ed25519_public_key
              FROM tbl_node_identity LIMIT 1", transaction: tx);
        var nodeId = Guid.Parse(id.NodeId);
        var seed = OpenSeed(id.Pk, id.Iv, (int)id.V, nodeId, ctx.Keys.OldCandidates);
        try
        {
            if (!NodeIdentityCrypto.PublicKeyOf(seed).AsSpan().SequenceEqual(id.Pub))
                throw new InvalidOperationException("The node's identity seed does not match its public key.");
            var (pk, pkIv) = NodeIdentityVault.EncryptPrivateKey(seed, dc, nodeId);
            await db.ExecuteAsync(
                @"UPDATE tbl_node_identity
                  SET ed25519_private_key = @pk, ed25519_private_key_iv = @pkIv, ed25519_private_key_v = 1,
                      sentinel_value = @sentinel, dek_epoch = dek_epoch + 1",
                new { pk, pkIv, sentinel = MasterKeyManager.ComputeSentinel(dc) }, tx);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(seed);
        }

        // The owner's slot, then every other one.
        var doorColumns = hasDoorColumns
            ? ", door_version = @version, door_public_key = @ownerDoorPublicKey, dek_fp = @fp"
            : "";
        if (await db.ExecuteAsync(
                $@"UPDATE tbl_key_slot SET encrypted_master_dek = @ownerWrapped, iv = @ownerIv, salt = @salt,
                         argon_memory = @mem, argon_iterations = @it, argon_parallelism = @par{doorColumns}
                  WHERE slot_id = @ownerSlot",
                new
                {
                    ownerWrapped, ownerIv, salt, ownerSlot, mem = CryptoConstants.DefaultArgonMemory,
                    it = CryptoConstants.DefaultArgonIterations, par = CryptoConstants.DefaultArgonParallelism,
                    version = ownerDoorPublicKey is null ? 1 : 2, ownerDoorPublicKey, fp = DekFingerprint.Of(dc),
                }, tx) != 1)
            throw new InvalidOperationException($"The owner's key slot {ownerSlot} is not in the copy.");

        foreach (var s in await db.QueryAsync<(long SlotId, string Type, string? User)>(
                     @"SELECT s.slot_id, s.slot_type, (SELECT u.username FROM tbl_user u WHERE u.key_slot_id = s.slot_id LIMIT 1)
                       FROM tbl_key_slot s WHERE s.slot_id <> @ownerSlot ORDER BY s.slot_id", new { ownerSlot }, tx))
            notes.Add($"cleared-slot:{s.SlotId} {s.User ?? s.Type}");
        counts["tbl_key_slot"] = await db.ExecuteAsync("DELETE FROM tbl_key_slot WHERE slot_id <> @ownerSlot", new { ownerSlot }, tx);

        // Every other user: no sign-in until the owner resets them. The rows stay (folder rules, authorship), and what
        // an admin reset also takes goes too: the slot link, the sign-in stamp (old cookies) and remote API tokens.
        // Who set the password is kept from migration 057 on.
        var setBy = await db.ExecuteScalarAsync<long>("SELECT COUNT(*) FROM pragma_table_info('tbl_user') WHERE name = 'password_set_by'", transaction: tx) > 0
            ? ", password_set_by = '', password_set_at = strftime('%Y-%m-%dT%H:%M:%fZ', 'now')"
            : "";
        for (var i = 0; i < others.Count; i++)
        {
            await db.ExecuteAsync(
                $@"UPDATE tbl_user SET password_hash = @hash, key_slot_id = NULL, security_stamp = lower(hex(randomblob(16))){setBy}
                  WHERE id = @id", new { hash = lockedHashes[i], id = others[i].Id }, tx);
            notes.Add($"reset-user:{others[i].Id} {others[i].Username}");
        }
        counts["tbl_user"] = others.Count;

        // Every remote API token, the owner's included: a bmbrt_ token is a bearer credential another
        // node holds, and only the owner's password may open the new vault. Each node that read the vault with one is
        // given a new token by the owner; the report lists them.
        foreach (var t in await db.QueryAsync<(string Id, string? User, string? Label)>(
                     @"SELECT t.id, (SELECT u.username FROM tbl_user u WHERE u.id = t.user_id), t.label
                       FROM tbl_remote_api_token t ORDER BY t.created_at, t.id", transaction: tx))
            notes.Add($"revoked-token:{t.Id} {t.User ?? "?"} {t.Label ?? "unlabelled"}");
        counts["tbl_remote_api_token"] = await db.ExecuteAsync("DELETE FROM tbl_remote_api_token", transaction: tx);

        // Every agent is revoked, the owner's included: a re-key is what an owner does after a key leaks, and an agent
        // key is a credential. The wrapped master keys go with them. Deleted agents ('D') stay as they are.
        foreach (var a in await db.QueryAsync<(long Id, string Name)>(
                     "SELECT id, name FROM tbl_agent WHERE status = 'A' ORDER BY id", transaction: tx))
            notes.Add($"cleared-agent:{a.Id} {a.Name}");
        counts["tbl_agent"] = await db.ExecuteAsync(
            @"UPDATE tbl_agent SET status = CASE WHEN status = 'A' THEN 'R' ELSE status END, encrypted_dek = NULL, dek_iv = NULL
              WHERE status = 'A' OR encrypted_dek IS NOT NULL OR dek_iv IS NOT NULL",
            transaction: tx);

        counts["tbl_node_data_key"] = await db.ExecuteAsync(
            "DELETE FROM tbl_node_data_key WHERE key_name LIKE @prefix",
            new { prefix = IRetiredMasterDekStore.KeyNamePrefix + "%" }, tx);
        counts["tbl_dek_rotation_state"] = await db.ExecuteAsync(
            @"UPDATE tbl_dek_rotation_state SET chain_encrypted_new_dek = NULL, chain_iv = NULL
              WHERE chain_encrypted_new_dek IS NOT NULL OR chain_iv IS NOT NULL", transaction: tx);
        foreach (var table in RecoveryTables)
            if (await PeerRevokeStep.TableExistsAsync(db, table, tx))
                counts[table] = await db.ExecuteAsync($"DELETE FROM {table}", transaction: tx);

        // The metadata keys: every row is wrapped under an old DEK. An activated vault stays activated (its activation
        // record is kept) and seals with one new generation-1 key under D_c from its first write.
        counts["tbl_metadata_key"] = await db.ExecuteAsync("DELETE FROM tbl_metadata_key", transaction: tx);
        if (await db.ExecuteScalarAsync<long>("SELECT COUNT(*) FROM tbl_metadata_activation", transaction: tx) > 0)
        {
            var (mek, row) = MetadataKeyCrypto.Create(1, dc);
            CryptographicOperations.ZeroMemory(mek);
            await db.ExecuteAsync(
                @"INSERT INTO tbl_metadata_key (key_id, generation, dek_fingerprint, epoch_hint, wrapped, iv, author_node_id, created_at, lamport_ts, event_id)
                  VALUES (@KeyId, @Generation, @DekFingerprint, (SELECT dek_epoch FROM tbl_node_identity LIMIT 1), @Wrapped, @Iv, @Author, @Now, 0, @EventId)",
                new
                {
                    row.KeyId, row.Generation, row.DekFingerprint, row.Wrapped, row.Iv, Author = nodeId.ToString("D"),
                    Now = DateTime.UtcNow.ToString("O"), EventId = Guid.NewGuid().ToString("D")
                }, tx);
            notes.Add($"metadata-key:{row.KeyId} generation 1");
        }

        tx.Commit();

        // A fresh Web-to-Api key in the new vault. A Docker or dev node reads D/.internal-key and
        // trusts forwarded identity headers behind it; the old vault's key must not open the new one. The swap does not
        // carry the old file over.
        WriteInternalKey(Path.Combine(ctx.WorkDir, InternalKeyFile));
        counts[InternalKeyFile] = 1;

        ctx.Progress.Report(Name, 1, 1);
        return new RekeyStepResult(Name, counts, notes);
    }

    public async Task<IReadOnlyList<RekeyProblem>> VerifyAsync(RekeyContext ctx)
    {
        var db = ctx.Main;
        var dc = ctx.Keys.CampaignDek;
        var problems = new List<RekeyProblem>();

        var id = await db.QuerySingleAsync<(string NodeId, byte[] Pk, byte[]? Iv, long V, byte[] Pub, byte[]? Sentinel)>(
            @"SELECT node_id, ed25519_private_key, ed25519_private_key_iv, ed25519_private_key_v, ed25519_public_key, sentinel_value
              FROM tbl_node_identity LIMIT 1");
        if (BeeMemoryBank.Core.Services.NodeSentinel.IsMissing(id.Sentinel) || !MasterKeyManager.VerifySentinel(id.Sentinel!, dc))
            problems.Add(new("tbl_node_identity", "sentinel_value", "the sentinel does not name D_c"));
        if (id.V != 1)
            problems.Add(new("tbl_node_identity", "ed25519_private_key", $"the identity seed is at v={id.V}, not sealed under D_c"));
        else
        {
            byte[]? seed = null;
            try
            {
                seed = NodeIdentityVault.GetDecryptedPrivateKey(id.Pk, id.Iv, 1, Guid.Parse(id.NodeId), dc);
                if (!NodeIdentityCrypto.PublicKeyOf(seed).AsSpan().SequenceEqual(id.Pub))
                    problems.Add(new("tbl_node_identity", "ed25519_private_key", "the seed under D_c does not match the public key"));
            }
            catch (CryptographicException)
            {
                problems.Add(new("tbl_node_identity", "ed25519_private_key", "the identity seed does not open under D_c"));
            }
            finally
            {
                if (seed != null) CryptographicOperations.ZeroMemory(seed);
            }
        }

        var slots = (await db.QueryAsync<(long SlotId, byte[] W, byte[] Iv, byte[]? Salt, long? Mem, long? It, long? Par, string Type)>(
            "SELECT slot_id, encrypted_master_dek, iv, salt, argon_memory, argon_iterations, argon_parallelism, slot_type FROM tbl_key_slot")).ToList();
        if (slots.Count != 1 || slots[0].SlotId != _ownerSlot)
            problems.Add(new("tbl_key_slot", "*", $"{slots.Count} slot(s) left; only the owner's slot {_ownerSlot} may remain"));
        foreach (var s in slots.Where(s => s.SlotId == _ownerSlot))
        {
            if (_ownerPassword == null || s.Salt == null || s.Mem == null || s.It == null || s.Par == null)
            {
                problems.Add(new("tbl_key_slot", s.SlotId.ToString(), "the owner's slot is incomplete"));
                continue;
            }
            var kek = KeyDerivation.DeriveKek(_ownerPassword, s.Salt, (int)s.Mem, (int)s.It, (int)s.Par);
            try
            {
                var opened = Doors.OpenByShape(s.Type, s.W, s.Iv, kek, s.Salt);
                if (!CryptographicOperations.FixedTimeEquals(opened, dc))
                    problems.Add(new("tbl_key_slot", s.SlotId.ToString(), "the owner's password opens the slot to another key"));
                CryptographicOperations.ZeroMemory(opened);
            }
            catch (CryptographicException)
            {
                problems.Add(new("tbl_key_slot", s.SlotId.ToString(), "the owner's password does not open the slot"));
            }
            finally
            {
                CryptographicOperations.ZeroMemory(kek);
            }
        }

        if (await db.ExecuteScalarAsync<long>(
                "SELECT COUNT(*) FROM tbl_user WHERE key_slot_id IS NOT NULL AND key_slot_id <> @o", new { o = _ownerSlot }) is var u and > 0)
            problems.Add(new("tbl_user", "*", $"{u} user(s) still point at a removed slot"));
        if (await db.ExecuteScalarAsync<long>(
                "SELECT COUNT(*) FROM tbl_agent WHERE encrypted_dek IS NOT NULL OR dek_iv IS NOT NULL") is var a and > 0)
            problems.Add(new("tbl_agent", "*", $"{a} agent(s) still carry a wrapped master key"));
        if (await db.ExecuteScalarAsync<long>("SELECT COUNT(*) FROM tbl_agent WHERE status = 'A'") is var active and > 0)
            problems.Add(new("tbl_agent", "*", $"{active} agent(s) still active"));
        if (await db.ExecuteScalarAsync<long>("SELECT COUNT(*) FROM tbl_remote_api_token") is var t and > 0)
            problems.Add(new("tbl_remote_api_token", "*", $"{t} remote API token(s) left"));

        var newKeyFile = Path.Combine(ctx.WorkDir, InternalKeyFile);
        var newKey = File.Exists(newKeyFile) ? File.ReadAllText(newKeyFile).Trim() : null;
        var oldKeyFile = Path.Combine(ctx.SourceDir, InternalKeyFile);
        if (newKey is not { Length: 64 })
            problems.Add(new(InternalKeyFile, ctx.WorkDir, "the new vault has no fresh internal key"));
        else if (File.Exists(oldKeyFile) && File.ReadAllText(oldKeyFile).Trim() == newKey)
            problems.Add(new(InternalKeyFile, ctx.WorkDir, "the new vault's internal key is the old vault's"));
        if (await db.ExecuteScalarAsync<long>(
                "SELECT COUNT(*) FROM tbl_node_data_key WHERE key_name LIKE @p", new { p = IRetiredMasterDekStore.KeyNamePrefix + "%" }) is var r and > 0)
            problems.Add(new("tbl_node_data_key", "retired-master-dek:*", $"{r} retired key row(s) left"));
        if (await db.ExecuteScalarAsync<long>(
                "SELECT COUNT(*) FROM tbl_dek_rotation_state WHERE chain_encrypted_new_dek IS NOT NULL OR chain_iv IS NOT NULL") is var c and > 0)
            problems.Add(new("tbl_dek_rotation_state", "*", $"{c} rotation(s) keep chain material"));
        foreach (var table in RecoveryTables)
            if (await PeerRevokeStep.TableExistsAsync(db, table, null)
                && await db.ExecuteScalarAsync<long>($"SELECT COUNT(*) FROM {table}") is var n and > 0)
                problems.Add(new(table, "*", $"{n} row(s) left"));

        var activated = await db.ExecuteScalarAsync<long>("SELECT COUNT(*) FROM tbl_metadata_activation") > 0;
        var keys = (await db.QueryAsync<(string KeyId, long Generation, string Fp, byte[] Wrapped, byte[] Iv)>(
            "SELECT key_id, generation, dek_fingerprint, wrapped, iv FROM tbl_metadata_key")).ToList();
        if (keys.Count != (activated ? 1 : 0))
            problems.Add(new("tbl_metadata_key", "*", $"{keys.Count} metadata key(s); an {(activated ? "activated" : "unactivated")} vault keeps {(activated ? 1 : 0)}"));
        foreach (var k in keys)
        {
            var mek = MetadataKeyCrypto.TryUnwrap(new MetadataKeyRow(k.KeyId, (int)k.Generation, k.Fp, k.Wrapped, k.Iv), [dc]);
            if (mek is null) problems.Add(new("tbl_metadata_key", k.KeyId, "the metadata key does not open under D_c"));
            else CryptographicOperations.ZeroMemory(mek);
        }
        return problems;
    }

    /// <summary>The Web-to-Api key file of a data directory.</summary>
    public const string InternalKeyFile = ".internal-key";

    /// <summary>A new random key, as the Api generates one (64 hex digits), readable by the owner only on Unix.</summary>
    private static void WriteInternalKey(string path)
    {
        var key = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write };
        if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        using (var fs = new FileStream(path, options))
        using (var w = new StreamWriter(fs))
        {
            w.Write(key);
            w.Flush();
            fs.Flush(flushToDisk: true);
        }
    }

    /// <summary>The seed in the clear: a v=1 row under whichever old key seals it, a legacy v=0 row as it is.</summary>
    private static byte[] OpenSeed(byte[] stored, byte[]? iv, int version, Guid nodeId, IReadOnlyList<byte[]> oldKeys)
    {
        if (version == 0) return NodeIdentityVault.GetDecryptedPrivateKey(stored, iv, 0, nodeId, []);
        if (version != 1)
            throw new InvalidOperationException(
                $"The node's identity key is at v={version}: it is kept outside the database (a blind node), and this vault cannot be re-keyed.");
        foreach (var key in oldKeys)
        {
            try { return NodeIdentityVault.GetDecryptedPrivateKey(stored, iv, 1, nodeId, key); }
            catch (CryptographicException) { }
        }
        throw new InvalidOperationException("The node's identity seed opens under none of the vault's keys.");
    }
}
