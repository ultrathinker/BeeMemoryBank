using BeeMemoryBank.Api.Services;
using BeeMemoryBank.Api.Services.BlindBackup;
using BeeMemoryBank.Api.Startup;
using BeeMemoryBank.Core.Interfaces;
using BeeMemoryBank.Core.Models;
using BeeMemoryBank.Core.Services;
using BeeMemoryBank.Crypto;
using BeeMemoryBank.Storage.Sqlite;
using BeeMemoryBank.Sync;
using Microsoft.Extensions.Logging;

namespace BeeMemoryBank.Api.Services.BlindConsole;

/// <summary>
/// "Disconnect and wipe" (plan §9): the blind node leaves the mesh and everything it stored for
/// it is destroyed locally — the vault tables, media files, blob rows, and the blind node's own
/// backup settings (including the locally-held restic password). The restic REPOSITORY is not
/// touched, wherever it lives: it may be a mounted folder owned by the operator or an S3 bucket
/// the node merely writes to, and destroying the last backup as part of "decommission this node"
/// is not a side effect anyone expects from that button.
///
/// <para>The wipe clears tables in place instead of deleting the database file (the Api holds an
/// open SQLite handle, and the point is a node that comes back empty, not a process that dies) —
/// the same shape as <see cref="NodeResetService"/> minus its master-password proof, which a
/// blind node cannot present. The caller (endpoint/CLI) owns the double confirmation: console
/// password re-entry plus typing the node's display name.</para>
/// </summary>
/// <summary>The wipe could not get the node quiet; nothing was deleted.</summary>
public sealed class BlindWipeRefusedException(string message) : InvalidOperationException(message);

/// <summary>The database could not be cleared completely; the transaction was rolled back.</summary>
public sealed class BlindWipeFailedException(string message, Exception? inner = null)
    : InvalidOperationException(message, inner);

public sealed class BlindWipeService(
    // The concrete factory: the quiesce/drain barrier this wipe takes (BeginQuiesce/WaitDrainedAsync)
    // is on it, not on IDbConnectionFactory — a connection that stays open across the deletes is
    // exactly what makes the wipe race a reader.
    DbConnectionFactory connFactory,
    INodeIdentityRepository nodeRepo,
    MaintenanceModeService maintenance,
    SyncTokenStore tokens,
    BlindJobManager jobs,
    BlindBackupSettingsStore settings,
    FileNodeKey identityKey,
    SyncScheduler syncScheduler,
    string dataPath,
    ILogger<BlindWipeService> logger,
    // Optional: the join service is part of the blind role only. A wipe takes it like the other quiesced writers (see the barrier below).
    BlindJoinService? join = null,
    BlindSeedService? seeds = null)
{
    // restic gets SIGKILL on cancel and a 10 s bounded wait; a minute covers that with margin.
    private static readonly TimeSpan DrainTimeout = TimeSpan.FromSeconds(60);

    public async Task WipeAsync(string initiatedBy, CancellationToken ct)
    {
        var identity = await nodeRepo.GetAsync();
        if (identity == null)
            throw new InvalidOperationException("node is not initialized — nothing to wipe");

        // AUDIT: the wipe deletes tbl_audit_log along with everything else, so the trail must
        // live outside the database file (same reasoning as NodeResetService).
        var at = DateTime.UtcNow;
        try
        {
            File.AppendAllText(Path.Combine(dataPath, "wipe-audit.log"),
                $"{at:O} blind_wipe node_id={identity.NodeId} name=\"{identity.DisplayName}\" initiated_by={initiatedBy}{Environment.NewLine}");
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Failed to write wipe-audit.log (continuing with the wipe)");
        }
        logger.LogWarning("BLIND WIPE initiated: node {NodeId} \"{Name}\" by {By}", identity.NodeId, identity.DisplayName, initiatedBy);

        // A seed that is being received is stopped and one that is being applied is awaited, before anything else is quiesced (the apply needs the event gate and the heavy-operation
        // lock, which this wipe takes next): its authority was checked before this wipe and it must not adopt into the emptied node. None starts until the wipe is over.
        IDisposable? seedBarrier = null;
        if (seeds is not null)
        {
            try
            {
                seedBarrier = await seeds.QuiesceAsync(DrainTimeout, ct);
            }
            catch (TimeoutException)
            {
                throw new BlindWipeRefusedException(
                    $"a seed is being applied and did not finish within {DrainTimeout.TotalSeconds:0} s — nothing was wiped; try again when it is done");
            }
        }
        try
        {
            await WipeBehindSeedBarrierAsync(identity, ct);
        }
        finally
        {
            seedBarrier?.Dispose();
        }
    }

    private async Task WipeBehindSeedBarrierAsync(NodeIdentity identity, CancellationToken ct)
    {

        // Closed and drained before anything is touched; a job that will not stop fails the
        // wipe instead of racing it (it may still be reading the settings or the database).
        if (!await jobs.BeginWipeAsync(DrainTimeout))
            throw new BlindWipeRefusedException(
                $"a backup job did not stop within {DrainTimeout.TotalSeconds:0} s — nothing was wiped; try again");
        tokens.Clear();

        // One barrier for every OTHER writer, taken in the one order of ExclusiveVault. Maintenance stops HTTP callers only, so:
        //
        //   1. the heavy-operation lock: the other flows that bulk-rewrite tbl_event take it (compaction, snapshot restore, DEK
        //      rotation) and must not be inside this database;
        //   2. the sync loop is paused and every sync session finished: a pull writes sync positions outside the event gate (one
        //      landing after the wipe would resurrect mesh state on a node the operator just disconnected), and a cycle in the middle
        //      of a page needs that gate for its next event;
        //   3. the authoring barrier (a blind node authors nothing), then the event-write gate, which holds new event writes off
        //      (EventApplier, the log trimmer) and waits for the ones already running; this flow is the owner, so its own writes pass;
        //   4. the database connections themselves — new ones wait, open ones are waited for, and a
        //      connection still open after the wait fails the wipe before anything is deleted
        //      instead of racing the deletes (the same gate the reseed cutover uses).
        IDisposable? joinBarrier = null;
        ExclusiveVaultHold? exclusive = null;
        var inMaintenance = false;
        try
        {
            maintenance.Enter("Wiping the blind node…");
            inMaintenance = true;
            // (No session to lock: a blind node never holds a master key, so there is no session to clear.)
            try
            {
                exclusive = await ExclusiveVault.EnterAsync(new ExclusiveVaultOptions { Scheduler = syncScheduler, Wait = DrainTimeout }, ct);
            }
            catch (ExclusiveVaultBusyException ex)
            {
                throw new BlindWipeRefusedException($"{ex.Step} did not finish within {DrainTimeout.TotalSeconds:0} s — nothing was wiped; try again");
            }
            using var ownerFlow = EventWriteGate.EnterOwnerFlow();

            // 0. a join that waits for a full node (a probe, a redemption, a status question) is cancelled and awaited, and no new one starts until the wipe is over: it would
            //    otherwise come back from the full node after the deletes and write its record and its pairing state into the node the wipe has just emptied.
            if (join is not null)
            {
                try
                {
                    joinBarrier = await join.QuiesceAsync(DrainTimeout, ct);
                }
                catch (TimeoutException)
                {
                    throw new BlindWipeRefusedException(
                        $"a join did not stop within {DrainTimeout.TotalSeconds:0} s — nothing was wiped; try again");
                }
            }
            using var drained = connFactory.BeginQuiesce();
            try
            {
                await connFactory.WaitDrainedAsync(DrainTimeout, ct);
            }
            catch (TimeoutException)
            {
                throw new BlindWipeRefusedException(
                    $"a database connection stayed in use for {DrainTimeout.TotalSeconds:0} s — nothing was wiped; try again");
            }

            WipeVaultDatabase();
            DeleteBlindFiles();
            FolderAccessService.InvalidateAll();
            await RecreateIdentityAsync(identity.DisplayName);
        }
        finally
        {
            joinBarrier?.Dispose();
            jobs.EndWipe();
            exclusive?.Dispose();
            if (inMaintenance) maintenance.Exit();
        }
    }

    /// <summary>
    /// A wiped node gets its identity back before the wipe answers 200.
    ///
    /// <para>tbl_node_identity is cleared with every other table, and nothing used to recreate it
    /// until the next process start (<see cref="BlindRoleStartup"/>): in between, the node was
    /// unusable — the pair code and the status endpoint both answer "Node is not initialized", so
    /// the operator who wipes and then re-pairs the node, in the same console session the wipe
    /// deliberately keeps alive (console.json survives), hit a dead node and had to restart a
    /// container to get a code. That is the brick this method removes.</para>
    ///
    /// <para>The key is the one thing that outlives the wipe, because it never was in the database
    /// (identity key file, v=2). The fresh row takes a new NodeId — the mesh has just been told to
    /// forget this node, and a new id is what a re-pairing PC whitelists; the display name is kept
    /// so the operator recognises the box they are pairing.</para>
    ///
    /// <para>Verified before it counts, like the wipe itself: a row that is not a valid blind v=2
    /// identity, or that does not match the key on disk, is exactly the broken state this exists to
    /// prevent — better to fail the request loudly than to hand out a node that will refuse its own
    /// pair code.</para>
    /// </summary>
    private async Task RecreateIdentityAsync(string? displayName)
    {
        await BlindRoleStartup.EnsureIdentityAsync(nodeRepo, identityKey, displayName, logger);

        var identity = await nodeRepo.GetAsync();
        if (identity is null
            || identity.Ed25519PrivateKeyV != NodeIdentityCrypto.ExternalKeyVersion
            || !BlindNodeId.IsBlind(identity.NodeId)
            || !identityKey.Matches(identity.Ed25519PublicKey))
            throw new BlindWipeFailedException(
                "the node's data was wiped, but its identity could not be recreated — the node would "
                + "refuse its own pair code; restart it to finish");

        logger.LogInformation(
            "Blind wipe: identity recreated from the surviving key file; the node can be paired again ({NodeId})",
            identity.NodeId);
    }

    private void WipeVaultDatabase()
    {
        using var conn = connFactory.CreateConnection();
        if (conn.State != System.Data.ConnectionState.Open) conn.Open();

        Exec(conn, "PRAGMA foreign_keys = OFF");
        try
        {
            using (var tx = conn.BeginWriteTransaction())
            {
                // Live schema, not a hand list — same reasoning as NodeResetService: a hand list
                // can omit a table a later migration adds, and the omitted table is exactly what
                // a wipe must not leave behind. The fts_ tables follow their base tables through
                // triggers.
                var tables = Query(conn, tx, @"
                    SELECT name FROM sqlite_master
                    WHERE type = 'table'
                      AND name NOT LIKE 'sqlite_%'
                      AND name NOT LIKE 'fts_%'
                      AND name <> 'tbl_migration'
                    ORDER BY name");

                // All or nothing: any table that refuses (a lock, a trigger, a constraint) aborts
                // the whole wipe and the transaction rolls back when it is disposed uncommitted.
                // A wipe that reports success over a table it could not clear is worse than one
                // that fails and says so.
                foreach (var table in tables)
                    Exec(conn, table == "tbl_role"
                        ? "DELETE FROM tbl_role WHERE is_system = 0"
                        : $"DELETE FROM [{table}]", tx);

                // Verified before it counts: every cleared table, and the full-text indexes of
                // the metadata (titles, paths, tags), must be empty.
                var fts = Query(conn, tx, @"
                    SELECT name FROM sqlite_master
                    WHERE type = 'table' AND name LIKE 'fts_%' AND sql LIKE 'CREATE VIRTUAL TABLE%'");
                foreach (var table in tables.Concat(fts))
                {
                    var where = table == "tbl_role" ? " WHERE is_system = 0" : "";
                    if (Count(conn, tx, $"SELECT COUNT(*) FROM [{table}]{where}") > 0)
                        throw new BlindWipeFailedException($"table {table} still holds rows after the wipe");
                }
                tx.Commit();
            }
        }
        catch (Exception ex) when (ex is not BlindWipeFailedException)
        {
            throw new BlindWipeFailedException($"the database could not be cleared ({ex.Message}); nothing was wiped", ex);
        }
        finally
        {
            Exec(conn, "PRAGMA foreign_keys = ON");
        }
        Exec(conn, "VACUUM");
    }

    private static List<string> Query(System.Data.IDbConnection conn, System.Data.IDbTransaction tx, string sql)
    {
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = sql;
        using var reader = cmd.ExecuteReader();
        var names = new List<string>();
        while (reader.Read()) names.Add(reader.GetString(0));
        return names;
    }

    private static long Count(System.Data.IDbConnection conn, System.Data.IDbTransaction tx, string sql)
    {
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = sql;
        return Convert.ToInt64(cmd.ExecuteScalar());
    }

    private void DeleteBlindFiles()
    {
        // Media ciphertext, then the blind node's own state. The restic CACHE is deleted but the
        // repository is deliberately absent from this list — see the class comment.
        TryDeleteFiles(Path.Combine(dataPath, "media"), "*.enc");
        var blindDir = Path.Combine(dataPath, "blind");
        using var closed = settings.CloseAndDelete();
        // Every temp file of an interrupted save (settings, job history, console): a torn
        // settings save leaves the restic and S3 secrets in settings.json.tmp.
        foreach (var name in new[] { "jobs.json", "cpu-mode", "join.json" })
            TryDeleteOne(Path.Combine(blindDir, name));
        TryDeleteFiles(blindDir, "*.tmp");
        TryDeleteDirContents(Path.Combine(blindDir, "stage"));
        TryDeleteDirContents(Path.Combine(blindDir, "restic-cache"));
        // What a peer made the node stage - a seed that was arriving in parts, an unpacked package, a replica package - is disposable (every start empties it) and, since the stored
        // cap counts it, a wiped node must not stay paused by it. blind-cutover is NOT touched: its old database is the way back from an interrupted switch.
        TryDeleteDirContents(BlindRoleStartup.TempDir(dataPath));

        // console.json survives on purpose: the console password is local to this box (never mesh
        // data) and keeping it means the operator who just wiped the node can still log in to
        // re-pair it instead of reaching for the CLI first.
    }

    private void TryDeleteFiles(string dir, string pattern)
    {
        if (!Directory.Exists(dir)) return;
        foreach (var f in Directory.GetFiles(dir, pattern))
            TryDeleteOne(f);
    }

    // Recursive: restic keeps its cache in <repo-id>/{index,snapshots,data}/ subdirectories, and a
    // top-level-only sweep leaves every one of them behind.
    private void TryDeleteDirContents(string dir)
    {
        if (!Directory.Exists(dir)) return;
        foreach (var f in Directory.EnumerateFiles(dir))
            TryDeleteOne(f);
        foreach (var sub in Directory.EnumerateDirectories(dir))
        {
            try { Directory.Delete(sub, recursive: true); }
            catch (Exception ex) { logger.LogWarning(ex, "Wipe: could not delete {Dir}", sub); }
        }
    }

    private void TryDeleteOne(string file)
    {
        try { if (File.Exists(file)) File.Delete(file); }
        catch (Exception ex) { logger.LogWarning(ex, "Wipe: could not delete {File}", file); }
    }

    private static void Exec(System.Data.IDbConnection conn, string sql, System.Data.IDbTransaction? tx = null)
    {
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }
}
