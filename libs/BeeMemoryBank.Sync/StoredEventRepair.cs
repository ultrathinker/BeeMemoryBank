using System.Data;
using System.Data.Common;
using System.Globalization;
using BeeMemoryBank.Core.Interfaces;
using BeeMemoryBank.Storage.Sqlite;
using BeeMemoryBank.Sync.Blind;
using Dapper;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace BeeMemoryBank.Sync;

/// <summary>
/// Takes out of the event log what <see cref="EventInvariants"/> forbids but a build before those
/// checks may already have stored: an event authored by a blind node, or a DEK rotation carrying an
/// envelope for one. Everything in <c>tbl_event</c> is served to peers and pushed to them, so such a
/// row keeps spreading for as long as it sits there.
///
/// <para>Removed, not hidden, and physically: the envelope case is the reason. A rotation event
/// naming a blind node carries the master DEK sealed to that node's key, and the blind node's key
/// sits in a plain file next to the log. So the removal runs with <c>secure_delete</c> (the freed
/// cells are zeroed), in one transaction with its quarantine record, and is followed by a WAL
/// truncate, so neither a free cell nor an old WAL frame keeps the payload. A node whose database is
/// plain also rebuilds the file (VACUUM) later, from the sync loop, at most once a day and only when
/// there is room for it; an encrypted one does not: its file is ciphertext, and an in-place VACUUM
/// would build the whole database in memory. Not
/// silently: each row gets a permanent entry in <c>tbl_sync_quarantine</c> (id, type, origin, why)
/// and a warning, and a redelivered copy is refused by the applier before its idempotency check.</para>
///
/// <para>Physical erasure here cannot reach copies made while the row existed (backups, restic,
/// packages). A node that held such an envelope therefore records <see cref="BlindState.DekExposureKey"/>:
/// the master DEK must be treated as exposed and rotated (see REPORT, stage-1 review #2).</para>
/// </summary>
public static class StoredEventRepair
{
    /// <returns>The number of events removed.</returns>
    public static async Task<int> RunAsync(IServiceScopeFactory scopes, ILogger logger)
    {
        var removed = await RemoveForbiddenEventsAsync(scopes, logger);

        // Then, once, the whitelist rows an older build left wrong when their events arrived out of order (a revoke before its add): over the
        // log as it stands after the removal above. Its failure stops nothing else; it is tried again at the next start.
        try { await WhitelistOrderRepair.RunAsync(scopes, logger); }
        catch (Exception ex) { logger.LogError(ex, "The whitelist repair failed; it runs again at the next start"); }
        // Replays ownership members from stored whitelist events once when upgrading to 2.12+.
        try { await WhitelistOwnershipRepair.RunAsync(scopes, logger); }
        catch (Exception ex) { logger.LogError(ex, "The whitelist ownership repair failed; it runs again at the next start"); }
        // Then the events an older build stored without applying them (their type was unknown to it), in log order: after the ownership repair,
        // since an accounts_home_set names a node the whitelist must already hold as shared.
        try { await LateEventReplay.RunAsync(scopes, logger); }
        catch (Exception ex) { logger.LogError(ex, "The replay of stored events failed; it runs again at the next start"); }
        return removed;
    }

    private static async Task<int> RemoveForbiddenEventsAsync(IServiceScopeFactory scopes, ILogger logger)
    {
        using var scope = scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<IDbConnectionFactory>();

        // Key material of inactive recovery boxes that an older build kept. It marks the scrub below
        // as owed when it removes anything.
        var purged = await Recovery.RecoveryBoxMaterialPurge.RunAsync(db);
        if (purged > 0)
            logger.LogWarning("Removed the key material of {Count} inactive recovery box row(s) and event(s)", purged);

        List<(string EventId, string NodeId, string EventType, string Payload)> candidates;
        using (var conn = db.CreateConnection())
            candidates = (await conn.QueryAsync<(string, string, string, string)>(
                @"SELECT event_id, node_id, event_type, payload FROM tbl_event
                  WHERE lower(substr(node_id, 1, 4)) = 'b11d' OR event_type IN (@Proposed, @Commit)",
                new { Proposed = EventTypes.DekRotationProposed, Commit = EventTypes.DekRotationCommit })).ToList();

        var violations = candidates
            .Select(c => (c.EventId, c.NodeId, c.EventType, c.Payload,
                Reason: Guid.TryParse(c.NodeId, out var origin) ? EventInvariants.Violation(origin, c.EventType, c.Payload) : null))
            .Where(v => v.Reason != null)
            .ToList();
        if (violations.Count == 0)
        {
            // A previous run removed rows but died before scrubbing the file: the rows are gone, the
            // bytes may not be. The marker, written with the delete, is what says so.
            if (await CleanupPendingAsync(db)) await ScrubAsync(db, logger, mayRebuild: false);
            return 0;
        }

        var sealsForBlind = violations.Where(v => EventInvariants.BlindEnvelopeRecipient(v.EventType, v.Payload) != null)
            .Select(v => v.EventId).ToList();
        var now = DateTime.UtcNow;
        using (var conn = db.CreateConnection())
        {
            await conn.ExecuteAsync("PRAGMA secure_delete = ON");
            using (var tx = conn.BeginWriteTransaction())
            {
                foreach (var v in violations)
                {
                    await conn.ExecuteAsync(
                        @"INSERT INTO tbl_sync_quarantine
                              (event_id, event_type, origin_node_id, failure_count, deferred_failure_count,
                               first_failed_at_utc, last_failed_at_utc, last_error, last_failure_kind)
                          VALUES (@EventId, @EventType, @NodeId, 1, 0, @Now, @Now, @Error, 'permanent')
                          ON CONFLICT(event_id) DO UPDATE SET
                              failure_count = failure_count + 1, last_failed_at_utc = @Now,
                              last_error = @Error, last_failure_kind = 'permanent'",
                        new { v.EventId, v.EventType, v.NodeId, Now = now, Error = "Removed from the event log at startup: " + v.Reason },
                        tx);
                    await conn.ExecuteAsync("DELETE FROM tbl_event WHERE event_id = @EventId", new { v.EventId }, tx);
                }
                // Durable "the file still has to be scrubbed": cleared only after the scrub succeeded.
                await conn.ExecuteAsync(
                    @"INSERT INTO tbl_blind_state (key, value, updated_at) VALUES (@key, @now, @now)
                      ON CONFLICT(key) DO UPDATE SET value = excluded.value, updated_at = excluded.updated_at",
                    new { key = CleanupPendingKey, now = now.ToString("O") }, tx);
                if (sealsForBlind.Count > 0)
                    await conn.ExecuteAsync(
                        @"INSERT INTO tbl_blind_state (key, value, updated_at) VALUES (@key, @value, @now)
                          ON CONFLICT(key) DO UPDATE SET value = excluded.value, updated_at = excluded.updated_at",
                        new
                        {
                            key = BlindState.DekExposureKey,
                            value = $"{now:O}: removed rotation event(s) {string.Join(", ", sealsForBlind)} that sealed the master DEK for a blind node",
                            now = now.ToString("O")
                        },
                        tx);
                tx.Commit();
            }
        }
        await ScrubAsync(db, logger, mayRebuild: false);

        foreach (var v in violations)
            logger.LogWarning("Stored event {EventId} ({Type}) from {NodeId} removed from the event log and quarantined: {Reason}",
                v.EventId, v.EventType, v.NodeId, v.Reason);
        if (sealsForBlind.Count > 0)
            logger.LogError(
                "This node held {Count} rotation event(s) that sealed the master DEK for a blind node. Treat the master DEK as " +
                "exposed: rotate it from a superadmin node (the new rotation leaves blind nodes out). Copies of this database " +
                "made before now still hold the envelope.", sealsForBlind.Count);
        return violations.Count;
    }

    /// <summary>
    /// Only the scrub, and only if the marker says one is owed — a single-row lookup, cheap enough for
    /// every sync cycle. A scrub the start could not finish (a reader held its checkpoint back) is thus
    /// retried while the node runs, instead of leaving the removed bytes on disk until a restart.
    /// </summary>
    public static async Task RetryPendingScrubAsync(IServiceScopeFactory scopes, ILogger logger)
    {
        using var scope = scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<IDbConnectionFactory>();
        if (await CleanupPendingAsync(db)) await ScrubAsync(db, logger, mayRebuild: true);
    }

    /// <summary>The tbl_blind_state key that says when the file was last rebuilt, or a rebuild was started.</summary>
    public const string RebuildAttemptKey = "repair_vacuum_attempted_at";

    /// <summary>How often a plain node rebuilds its file for the scrub, a rebuild that failed or was cut short included.</summary>
    public static readonly TimeSpan RebuildPeriod = TimeSpan.FromHours(24);

    /// <summary>The free memory a rebuild asks for: the engine's copy goes to files, this is its page cache and room to spare.</summary>
    private const long RebuildMemory = 128L * 1024 * 1024;

    /// <summary>Test seam: the free memory and disk space the rebuild works from, in place of the machine's.</summary>
    internal static readonly AsyncLocal<(long Memory, long Disk)?> ResourcesForTests = new();

    /// <summary>The tbl_blind_state key that says removed rows have not been scrubbed from the file yet.</summary>
    public const string CleanupPendingKey = "repair_cleanup_pending";

    private static async Task<bool> CleanupPendingAsync(IDbConnectionFactory db)
    {
        using var conn = db.CreateConnection();
        return await conn.ExecuteScalarAsync<long>(
            "SELECT COUNT(*) FROM tbl_blind_state WHERE key = @key", new { key = CleanupPendingKey }) > 0;
    }

    /// <summary>
    /// secure_delete zeroed the freed cells in the pages it wrote; an older frame of those pages may
    /// still sit in the WAL, so the WAL is folded into the main file and truncated. That checkpoint has to
    /// have COMPLETED, not just been issued: one a reader holds back reports SQLITE_BUSY in its result
    /// instead of failing, so the result is checked, and anything short of complete leaves the marker
    /// for the next run.
    ///
    /// <para>On an encrypted database that is all: the marker goes. A plain one is also rebuilt (VACUUM),
    /// which leaves no free page behind, but not at the start of the node (<paramref name="mayRebuild"/>
    /// false: nothing waits for a long rebuild before the node is up) and not more than once in
    /// <see cref="RebuildPeriod"/>; the marker stays until a rebuild has finished.</para>
    /// </summary>
    private static async Task ScrubAsync(IDbConnectionFactory db, ILogger logger, bool mayRebuild)
    {
        try
        {
            var encrypted = db is DbConnectionFactory { IsSealed: true };
            using var conn = db.CreateConnection();
            await conn.ExecuteAsync("PRAGMA secure_delete = ON");
            if (!await CheckpointCompletedAsync(conn))
            {
                logger.LogWarning("Stored event repair: the WAL could not be checkpointed (busy); the scrub runs again later");
                return;
            }
            if (!encrypted)
            {
                if (!mayRebuild || !await RebuildDueAsync(conn, db, logger)) return;
                await conn.ExecuteAsync("VACUUM");
                // tbl_article and tbl_folder use TEXT PRIMARY KEY, so VACUUM may renumber
                // implicit rowids that external-content FTS5 tables join against.
                await Fts5IndexVerifier.VerifyAndRebuildAsync(conn);
                if (!await CheckpointCompletedAsync(conn))
                {
                    logger.LogWarning("Stored event repair: the rebuilt file could not be checkpointed (busy); the scrub runs again later");
                    return;
                }
            }
            await conn.ExecuteAsync("DELETE FROM tbl_blind_state WHERE key = @key", new { key = CleanupPendingKey });
            await CheckpointCompletedAsync(conn);
            logger.LogInformation("Stored event repair: database file scrubbed");
        }
        catch (DbException ex)
        {
            logger.LogWarning(ex, "Stored event repair: scrubbing the database file failed; it runs again later");
        }
    }

    /// <summary>
    /// Whether to start a rebuild now: not within a day of the last one, and only with room for it. The time is written before the
    /// rebuild starts, so one that is killed or fails is not started again every cycle.
    /// </summary>
    private static async Task<bool> RebuildDueAsync(IDbConnection conn, IDbConnectionFactory db, ILogger logger)
    {
        var last = await conn.ExecuteScalarAsync<string?>(
            "SELECT value FROM tbl_blind_state WHERE key = @key", new { key = RebuildAttemptKey });
        var now = DateTime.UtcNow;
        if (DateTime.TryParse(last, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var at)
            && now - at.ToUniversalTime() < RebuildPeriod && at.ToUniversalTime() <= now)
            return false;

        var (memory, disk) = ResourcesForTests.Value ?? Resources(db);
        // The rebuild writes a copy of the database and then the same again through the WAL.
        var needed = 2 * DatabaseSize(db) + RebuildMemory;
        if (memory < RebuildMemory || disk < needed)
        {
            logger.LogDebug("Stored event repair: not enough free memory or disk space to rebuild the file now");
            return false;
        }

        await conn.ExecuteAsync(
            @"INSERT INTO tbl_blind_state (key, value, updated_at) VALUES (@key, @now, @now)
              ON CONFLICT(key) DO UPDATE SET value = excluded.value, updated_at = excluded.updated_at",
            new { key = RebuildAttemptKey, now = now.ToString("O", CultureInfo.InvariantCulture) });
        return true;
    }

    private static long DatabaseSize(IDbConnectionFactory db)
    {
        if (db is not DbConnectionFactory { FilePath: var path }) return 0;
        return new[] { path, path + "-wal" }.Sum(f => File.Exists(f) ? new FileInfo(f).Length : 0);
    }

    private static (long Memory, long Disk) Resources(IDbConnectionFactory db)
    {
        var gc = GC.GetGCMemoryInfo();
        var memory = gc.TotalAvailableMemoryBytes - gc.MemoryLoadBytes;
        var disk = long.MaxValue;
        try
        {
            if (db is DbConnectionFactory { FilePath: var path })
                disk = new DriveInfo(Path.GetFullPath(path)).AvailableFreeSpace;
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException)
        {
            // A share or an unusual path: its free space cannot be asked, and a rebuild that does not fit fails on its own.
        }
        return (memory, disk);
    }

    /// <summary>
    /// <c>wal_checkpoint(TRUNCATE)</c> returns (busy, frames in the WAL, frames checkpointed); it is complete
    /// only when nothing held it back and every frame reached the main file (-1/-1 outside WAL mode).
    /// </summary>
    private static async Task<bool> CheckpointCompletedAsync(IDbConnection conn)
    {
        var (busy, log, checkpointed) = await conn.QuerySingleAsync<(long, long, long)>("PRAGMA wal_checkpoint(TRUNCATE)");
        return busy == 0 && log == checkpointed;
    }
}
