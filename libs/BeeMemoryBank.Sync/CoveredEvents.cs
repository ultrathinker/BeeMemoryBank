using System.Data;
using BeeMemoryBank.Core.Interfaces;
using BeeMemoryBank.Sync.Metadata;
using Dapper;

namespace BeeMemoryBank.Sync;

/// <summary>
/// The content events whose effect this database holds although its log has no row of them (tbl_sync_covered_event,
/// migration 058): a node joined from a snapshot has the host's data but none of its log, and compaction removes rows
/// from a log. Folder, tag and purge events carry no version a late replay could be judged by, so such an event, sent
/// again by a peer that still has it, must not be applied again over newer state.
/// <para>Only content events: what a control event changes (the whitelist, keys, restores) is not all in a snapshot.</para>
/// <para>An exact list of ids, not a version per author: an event that was still on its way when the snapshot was made is
/// not in it, whatever later events of the same author are.</para>
/// </summary>
public static class CoveredEvents
{
    /// <summary>
    /// Records the applied content events of the log, all of them or those at <paramref name="upToSequence"/> and below,
    /// before their rows go (compaction) or before the log is left out of what is handed on (a join snapshot).
    /// </summary>
    public static Task RecordAsync(IDbConnection conn, IDbTransaction? tx, long? upToSequence = null) =>
        conn.ExecuteAsync(
            @"INSERT OR IGNORE INTO tbl_sync_covered_event (event_id)
              SELECT event_id FROM tbl_event
              WHERE apply_state = 0 AND COALESCE(local_type, event_type) IN @types
                AND (@upToSequence IS NULL OR sequence_num <= @upToSequence)",
            // A sealed row with no clear type of its own (a network restore imports the wire form) is content too.
            new { types = EventClasses.Sealable.Append(EventTypes.Sealed).ToArray(), upToSequence }, tx);

    public static async Task<bool> ContainsAsync(IDbConnectionFactory db, Guid eventId)
    {
        using var conn = db.CreateConnection();
        return await conn.ExecuteScalarAsync<long>(
            "SELECT EXISTS (SELECT 1 FROM tbl_sync_covered_event WHERE event_id = @eventId)",
            new { eventId = eventId.ToString() }) == 1;
    }
}
