using System.Text.Json;
using BeeMemoryBank.Core.Models;
using Microsoft.Data.Sqlite;

namespace BeeMemoryBank.Storage.Sqlite;

/// <summary>
/// Copies tables from a snapshot database ATTACHed as <c>snap</c> into the live schema. Shared by
/// the three restore paths (SnapshotService.RestoreForJoinAsync, ApplyNetworkRestoreAsync, and
/// the mobile SnapshotJoinClient) so they cannot drift on the one rule that matters here:
///
/// <b>copy by column NAME, never by position.</b> <c>INSERT INTO t SELECT * FROM snap.t</c> maps
/// columns positionally, which is only correct while both databases have the exact same column
/// order. Migration 017 dropped <c>ciphertext</c> from tbl_article_body and tbl_article_version,
/// so a snapshot written at 016 has one more column (loud failure: "table has 5 columns but 6
/// values were supplied") and a snapshot written before 016 has the SAME count with different
/// meaning — ciphertext would land in <c>iv</c>, iv in <c>encrypted_dek</c>, and every article
/// would be silently destroyed. Name-matching on the intersection of both tables' columns makes
/// either snapshot import correctly; <see cref="AdoptLegacyInlineCiphertext"/> then folds a
/// pre-016 snapshot's inline bodies into tbl_blob so they stay readable.
/// </summary>
public static class SnapshotTableImport
{
    /// <summary>
    /// Columns of replicated tables that only mean something on the node that wrote them and must never travel in a
    /// snapshot; the importing node keeps the live default. <c>docs/replicated-columns.golden.txt</c> lists every column of
    /// those tables as replicated or local, and a test compares it with this list and the schema.
    ///
    /// <para>tbl_media.uploaded_by holds a LOCAL owner key ("u{userId}"): user ids are per-node, so on the importing node
    /// the same key can name a different person, who would then pass the uploader check for someone else's unlinked
    /// file. The one value that does travel is the mark of an attachment waiting for its article
    /// (<see cref="Media.AwaitingPrefix"/>), which names an article: see <see cref="CopyTable"/>.</para>
    ///
    /// <para>tbl_article.index_pending and embedding_pending are the search flags of releases before
    /// <c>tbl_search_state</c>: what another node indexed or embedded says nothing about this one.</para>
    ///
    /// <para>tbl_media.received_at is when this node got the row; the importing node's trigger sets its own.</para>
    ///
    /// <para>tbl_article.changed_at is when this node saw the article change (the importing node's trigger sets its own);
    /// history_checked says this node has checked the article's earlier texts.</para>
    /// </summary>
    public static IReadOnlyDictionary<string, IReadOnlySet<string>> NodeLocalColumns { get; } =
        new Dictionary<string, IReadOnlySet<string>>(StringComparer.OrdinalIgnoreCase)
        {
            ["tbl_article"] = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "index_pending", "embedding_pending", "changed_at", "history_checked" },
            ["tbl_media"] = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "uploaded_by", "received_at" },
            ["tbl_node_key_history"] = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "reason" },
        };

    /// <summary>
    /// What a join snapshot carries beside the replicated tables, so that the joiner knows what its data already reflects:
    /// the purge trace, the replay shield of a restore, the events whose effect the data holds, and the attachment links that
    /// wait for their attachment or were refused.
    /// </summary>
    public static readonly string[] JoinState =
        ["tbl_hard_delete_audit", "tbl_restore_replay_shield", "tbl_sync_covered_event", "tbl_media_waiting_link"];

    /// <summary>
    /// Takes over the join state of a snapshot: <see cref="JoinState"/>, and the host's pull positions from the signed
    /// manifest, as positions this node has not pulled from itself. A snapshot of an older host has none of it.
    /// </summary>
    public static void ImportJoinState(SqliteConnection conn, SqliteTransaction? tx, JsonElement manifest)
    {
        foreach (var table in JoinState)
            if (SnapshotHasTable(conn, tx, table))
                CopyTable(conn, tx, table, orIgnore: true);

        if (!manifest.TryGetProperty("positions", out var positions) || positions.ValueKind != JsonValueKind.Array) return;
        foreach (var position in positions.EnumerateArray())
        {
            var node = position.GetProperty("node").GetGuid();
            var sequence = position.GetProperty("sequence").GetInt64();
            if (node == Guid.Empty || sequence < 0)
                throw new InvalidOperationException("Snapshot manifest holds a pull position that cannot be one.");
            using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = @"INSERT OR IGNORE INTO tbl_sync_position (remote_node_id, last_sequence_num, updated_at)
                                VALUES (@node, @sequence, @never)";
            cmd.Parameters.AddWithValue("node", node);
            cmd.Parameters.AddWithValue("sequence", sequence);
            cmd.Parameters.AddWithValue("never", SyncPosition.NeverPulled);
            cmd.ExecuteNonQuery();
        }
    }

    /// <summary>Whether <c>snap</c> has a table of this name.</summary>
    public static bool SnapshotHasTable(SqliteConnection conn, SqliteTransaction? tx, string table)
    {
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "SELECT COUNT(*) FROM snap.sqlite_master WHERE type = 'table' AND name = @t";
        cmd.Parameters.AddWithValue("t", table);
        return Convert.ToInt64(cmd.ExecuteScalar()) > 0;
    }

    /// <summary>The attached database keeps the folder history: it is of a release that records it.</summary>
    public static bool SnapshotHasHistory(SqliteConnection conn, SqliteTransaction? tx) => SnapshotHasTable(conn, tx, "tbl_folder_use");

    /// <summary>
    /// <c>INSERT [OR IGNORE] INTO [table] (cols) SELECT cols FROM snap.[table]</c> over the columns
    /// the two schemas share. Columns only the live table has are left to their defaults (NULL);
    /// columns only the snapshot has are dropped. Returns the shared column list so callers can
    /// react to what was actually copied.
    ///
    /// <para>A row of tbl_media that waits for its article keeps its mark, so the article still finds it here, and its wait
    /// starts again: this node has not had its own chance to receive the article before the orphan cleanup counts it
    /// out. Once the article or the row is imported, what has both is linked, in the same transaction.</para>
    /// </summary>
    public static IReadOnlyList<string> CopyTable(SqliteConnection conn, SqliteTransaction? tx, string table, bool orIgnore)
    {
        var live = ColumnsOf(conn, tx, "main", table);
        var snap = ColumnsOf(conn, tx, "snap", table);
        var shared = live.Where(snap.Contains)
            .Where(c => !NodeLocalColumns.TryGetValue(table, out var local) || !local.Contains(c))
            .ToList();
        if (shared.Count == 0)
            throw new InvalidOperationException($"Snapshot table [{table}] shares no columns with the local schema.");

        var into = shared.Select(c => $"[{c}]").ToList();
        var from = into.ToList();
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        if (table.Equals("tbl_media", StringComparison.OrdinalIgnoreCase) && live.Contains("uploaded_by") && snap.Contains("uploaded_by"))
        {
            var waiting = $"[uploaded_by] LIKE '{Media.AwaitingPrefix}%'";
            var createdAt = shared.FindIndex(c => c.Equals("created_at", StringComparison.OrdinalIgnoreCase));
            if (createdAt >= 0)
            {
                from[createdAt] = $"CASE WHEN {waiting} THEN @now ELSE [created_at] END";
                // Bound as a DateTime, like every other writer of this column: the orphan cleanup compares the text.
                cmd.Parameters.AddWithValue("now", DateTime.UtcNow);
            }
            into.Add("[uploaded_by]");
            from.Add($"CASE WHEN {waiting} THEN [uploaded_by] END");
        }
        cmd.CommandText = $"INSERT {(orIgnore ? "OR IGNORE " : "")}INTO [{table}] ({string.Join(", ", into)}) "
            + $"SELECT {string.Join(", ", from)} FROM snap.[{table}]";
        cmd.ExecuteNonQuery();
        // Either table can bring the second half: the waiting row, or the article it waits for.
        if (table.Equals("tbl_media", StringComparison.OrdinalIgnoreCase) || table.Equals("tbl_article", StringComparison.OrdinalIgnoreCase))
            AttachWaitingMedia(conn, tx);
        return shared;
    }

    private static void AttachWaitingMedia(SqliteConnection conn, SqliteTransaction? tx)
    {
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = WaitingAttachments.AttachSql;
        cmd.ExecuteNonQuery();
    }

    /// <summary>
    /// For a snapshot written before migration 016, whose tbl_article_body / tbl_article_version
    /// still carry the ciphertext inline: store those bytes in tbl_blob and point the freshly
    /// imported rows at them. Without this, such rows import with a NULL hash and every one of
    /// those articles opens as "blob missing". Requires the connection's <c>sha256()</c>
    /// function (DbConnectionFactory registers it). No-op for snapshots at 016 or later.
    /// </summary>
    public static void AdoptLegacyInlineCiphertext(SqliteConnection conn, SqliteTransaction? tx)
    {
        var now = DateTime.UtcNow.ToString("o");
        foreach (var (table, key) in new[] { ("tbl_article_body", "article_id"), ("tbl_article_version", "id") })
        {
            if (!SnapshotHasTable(conn, tx, table)) continue;
            if (!ColumnsOf(conn, tx, "snap", table).Contains("ciphertext")) continue;

            using var blobs = conn.CreateCommand();
            blobs.Transaction = tx;
            blobs.CommandText =
                $@"INSERT OR IGNORE INTO tbl_blob (hash, data, size, created_at)
                   SELECT sha256(s.ciphertext), s.ciphertext, length(s.ciphertext), @now
                   FROM snap.[{table}] s WHERE s.ciphertext IS NOT NULL";
            blobs.Parameters.AddWithValue("now", now);
            blobs.ExecuteNonQuery();

            using var link = conn.CreateCommand();
            link.Transaction = tx;
            link.CommandText =
                $@"UPDATE [{table}] SET ciphertext_hash =
                     (SELECT sha256(s.ciphertext) FROM snap.[{table}] s WHERE s.[{key}] = [{table}].[{key}])
                   WHERE ciphertext_hash IS NULL
                     AND EXISTS (SELECT 1 FROM snap.[{table}] s WHERE s.[{key}] = [{table}].[{key}] AND s.ciphertext IS NOT NULL)";
            link.ExecuteNonQuery();
        }
    }

    private static HashSet<string> ColumnsOf(SqliteConnection conn, SqliteTransaction? tx, string schema, string table)
    {
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        // Table-valued form of PRAGMA table_info, which takes the schema as its second argument;
        // the statement form (PRAGMA snap.table_info(...)) cannot be parameterized at all.
        cmd.CommandText = "SELECT name FROM pragma_table_info(@t, @s)";
        cmd.Parameters.AddWithValue("t", table);
        cmd.Parameters.AddWithValue("s", schema);
        var cols = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        using var r = cmd.ExecuteReader();
        while (r.Read()) cols.Add(r.GetString(0));
        return cols;
    }
}
