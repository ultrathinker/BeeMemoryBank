using System.Data;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using BeeMemoryBank.Storage.Sqlite;
using Dapper;

namespace BeeMemoryBank.Storage.Tests.Squash;

/// <summary>
/// The oracle of the squash tests: one deterministic text that says everything about the SHAPE of a database (tables with their columns,
/// types, not-null, defaults and primary keys, foreign keys, indexes with their columns, triggers, views, FTS definitions and shadow tables,
/// the AUTOINCREMENT counters) and, separately, a digest of the ROWS of every ordinary table. Written against SQLite's pragmas and
/// <c>sqlite_master</c> on purpose, not against the product's own schema reader, so the test does not trust what it tests.
/// </summary>
internal static class SchemaDump
{
    // What the migrations AFTER the baseline add (041 and up). The squash tests compare a database with the schema the 39-file chain built, which is the
    // baseline's, so these objects and ledger rows stay out of every dump (PostBaselineTests checks them on their own).
    private const int FirstPostBaselineVersion = MigrationRunner.BaselineVersion + 1;
    private static readonly HashSet<string> PostBaselineTables = new(StringComparer.Ordinal) { "tbl_blind_invite", "tbl_peer_endpoint", "tbl_peer_channel", "tbl_node_state", "tbl_node_key_history", "tbl_node_key_conflict", "tbl_accounts_home", "tbl_shared_doors_state", "tbl_offboarding", "tbl_offboarding_node", "tbl_removed_person", "tbl_search_state", "tbl_folder_acl_path", "tbl_role_folder_acl_path", "tbl_removal_check", "tbl_recovery_box_covered", "tbl_sync_covered_event", "tbl_media_waiting_link", "tbl_name_operation", "tbl_article_tag_origin", "tbl_folder_use" };

    // Columns that migrations after the baseline ADD to tables the baseline already had (043, release 2.7.5: the password
    // hint and the node-level recovery-key flags; 045: the version of each concern of a whitelist row; 047: person_id and
    // whitelist ownership; 050: tbl_user.replicated; 054: tbl_article.changed_at and history_checked, tbl_article_version.replaced_kind). They stay out of the
    // dump for the same reason the whole table of 041 does: the oracle is the schema the 39-file chain built, and
    // PostBaselineTests checks these columns on their own.
    private static readonly Dictionary<string, HashSet<string>> PostBaselineColumns = new(StringComparer.Ordinal)
    {
        ["tbl_user"] = new(StringComparer.Ordinal)
        {
            "password_hint", "person_id", "replicated", "account_state", "access_mode", "password_set_by", "password_set_at"
        },
        ["tbl_role"] = new(StringComparer.Ordinal) { "access_mode" },
        ["tbl_node_identity"] = new(StringComparer.Ordinal)
        {
            "recovery_key_required", "recovery_key_acknowledged_at", "recovery_key_notice_dismissed_at"
        },
        ["tbl_whitelist"] = new(StringComparer.Ordinal)
        {
            "member_lamport_ts", "member_source_node_id", "superadmin_lamport_ts", "superadmin_source_node_id", "name_lamport_ts",
            "name_source_node_id", "address_lamport_ts", "address_source_node_id", "tls_lamport_ts", "tls_source_node_id", "undated_fields",
            "ownership", "owner_person_id", "owner_label", "ownership_lamport_ts", "ownership_source_node_id", "needs_review"
        },
        // 046: the sealed doors (door format, public key, DEK fingerprint, owner, maker, label).
        ["tbl_key_slot"] = new(StringComparer.Ordinal)
        {
            "door_version", "door_public_key", "dek_fp", "owner_user_id", "created_by_user_id", "label"
        },
        ["tbl_agent"] = new(StringComparer.Ordinal) { "door_public_key", "dek_fp", "created_by_user_id" },
        ["tbl_article"] = new(StringComparer.Ordinal) { "changed_at", "history_checked", "text_lamport_ts", "text_source_node_id", "trash_folder_id" },
        ["tbl_tombstone"] = new(StringComparer.Ordinal) { "folder_id", "tree_path" },
        ["tbl_article_version"] = new(StringComparer.Ordinal) { "replaced_kind" },
        ["tbl_recovery_box_pending_retire"] = new(StringComparer.Ordinal) { "same_door" },
        // 058: when this node got an attachment row.
        ["tbl_media"] = new(StringComparer.Ordinal) { "received_at" },
    };

    // Triggers that migrations after the baseline add to tables the baseline already had (046: the owner of a user door;
    // 054: when this node saw an article change).
    private static readonly HashSet<string> PostBaselineTriggers = new(StringComparer.Ordinal)
    {
        "trg_key_slot_owner_user_insert", "trg_key_slot_owner_user_update", "trg_article_changed_ai", "trg_article_changed_au", "trg_article_text_ai", "trg_article_text_au",
        // 059: a trashed article hangs on no folder.
        "trg_article_trash_ai", "trg_article_trash_au", "trg_article_trash_revived",
        // 053: the first allow rule makes a person or a role 'listed'.
        "trg_access_user_allow", "trg_access_role_allow",
        // 058: an attachment row gets its arrival time.
        "trg_media_received"
    };

    // Indexes that migrations after the baseline add to tables the baseline already had (052: the version columns of an
    // article; 054: the changed time; 055: event log lookup indexes).
    private static readonly HashSet<string> PostBaselineIndexes = new(StringComparer.Ordinal)
    {
        "idx_article_search_version", "idx_article_changed_at", "idx_article_protected_unchecked", "idx_event_article_seq", "idx_event_type_seq", "idx_event_id_nocase"
    };

    private static readonly Regex Blanks = new(@"\s+", RegexOptions.Compiled);
    private static readonly Regex Timestamp = new(@"\d{4}-\d{2}-\d{2}[T ]\d{2}:\d{2}:\d{2}(\.\d+)?Z?", RegexOptions.Compiled);

    public static string Normalize(string? sql) => sql is null ? "" : Blanks.Replace(sql, " ").Trim();

    /// <param name="withLedger">Whether the tbl_migration table's own definition is part of the text (its rows never are).</param>
    public static string Shape(IDbConnection conn, bool withLedger = true, bool withSequences = true)
    {
        var sb = new StringBuilder();
        var objects = conn.Query<(string Type, string Name, string TblName, string? Sql)>(
            "SELECT type, name, tbl_name, sql FROM sqlite_master WHERE name NOT LIKE 'sqlite_%' ORDER BY type, name").ToList();
        foreach (var (type, name, tblName, sql) in objects)
        {
            if (!withLedger && (name == "tbl_migration" || tblName == "tbl_migration")) continue;
            if (PostBaselineTables.Contains(name) || PostBaselineTables.Contains(tblName)) continue; // its indexes and triggers carry its name as tbl_name
            if (type == "trigger" && PostBaselineTriggers.Contains(name)) continue;
            if (type == "index" && PostBaselineIndexes.Contains(name)) continue;
            if (type == "table")
            {
                sb.Append("TABLE ").Append(name).Append(" | ").AppendLine(sql is not null && sql.StartsWith("CREATE VIRTUAL", StringComparison.OrdinalIgnoreCase) ? Normalize(sql) : "");
                foreach (var c in conn.Query<(long Cid, string Name, string Type, long NotNull, string? Default, long Pk, long Hidden)>(
                    $"SELECT cid, name, type, \"notnull\", dflt_value, pk, hidden FROM pragma_table_xinfo('{name.Replace("'", "''")}')"))
                {
                    if (PostBaselineColumns.TryGetValue(name, out var added) && added.Contains(c.Name)) continue;
                    sb.Append("  COL ").Append(c.Cid).Append(' ').Append(c.Name).Append(" type=").Append(c.Type.ToUpperInvariant())
                      .Append(" notnull=").Append(c.NotNull).Append(" default=").Append(c.Default ?? "<none>")
                      .Append(" pk=").Append(c.Pk).Append(" hidden=").AppendLine(c.Hidden.ToString());
                }
                foreach (var f in conn.Query<(long Id, long Seq, string Table, string From, string? To, string OnUpdate, string OnDelete, string Match)>(
                    $"SELECT id, seq, \"table\", \"from\", \"to\", on_update, on_delete, \"match\" FROM pragma_foreign_key_list('{name.Replace("'", "''")}') ORDER BY id, seq"))
                    sb.Append("  FK ").Append(f.Id).Append('.').Append(f.Seq).Append(' ').Append(f.From).Append(" -> ").Append(f.Table).Append('(').Append(f.To).Append(") upd=")
                      .Append(f.OnUpdate).Append(" del=").Append(f.OnDelete).Append(" match=").AppendLine(f.Match);
                foreach (var ix in conn.Query<(string Name, long Unique, string Origin, long Partial)>(
                    $"SELECT name, \"unique\", origin, partial FROM pragma_index_list('{name.Replace("'", "''")}')").OrderBy(i => i.Name, StringComparer.Ordinal))
                {
                    if (PostBaselineIndexes.Contains(ix.Name)) continue;
                    // An auto-index (UNIQUE or PRIMARY KEY inside CREATE TABLE) carries a name SQLite made up; its columns say what it is.
                    var label = ix.Name.StartsWith("sqlite_autoindex_", StringComparison.Ordinal) ? "<auto>" : ix.Name;
                    var cols = string.Join(",", conn.Query<(long Seq, long Cid, string? Name, long Desc, string Coll, long Key)>(
                        $"SELECT seqno, cid, name, \"desc\", coll, \"key\" FROM pragma_index_xinfo('{ix.Name.Replace("'", "''")}') ORDER BY seqno")
                        .Where(k => k.Key == 1).Select(k => $"{k.Name}/{k.Desc}/{k.Coll}"));
                    sb.Append("  IDX ").Append(label).Append(" unique=").Append(ix.Unique).Append(" origin=").Append(ix.Origin)
                      .Append(" partial=").Append(ix.Partial).Append(" cols=").AppendLine(cols);
                }
            }
            else
                sb.Append(type.ToUpperInvariant()).Append(' ').Append(name).Append(" ON ").Append(tblName).Append(" | ").AppendLine(Normalize(sql));
        }
        if (withSequences)
            foreach (var s in conn.Query<(string Name, long Seq)>("SELECT name, seq FROM sqlite_sequence WHERE name <> 'tbl_migration' ORDER BY name"))
                sb.Append("SEQ ").Append(s.Name).Append(' ').AppendLine(s.Seq.ToString());
        return sb.ToString();
    }

    /// <summary>The names of the ordinary tables whose rows <see cref="Rows"/> digests (no ledger, no FTS shadow tables, no SQLite tables).</summary>
    public static List<string> RowTables(IDbConnection conn) =>
        conn.Query<string>(
            @"SELECT name FROM sqlite_master WHERE type = 'table' AND name NOT LIKE 'sqlite_%' AND name NOT LIKE 'fts\_%' ESCAPE '\'
                AND name <> 'tbl_migration' AND name <> 'tbl_blind_invite' AND name <> 'tbl_peer_endpoint' AND name <> 'tbl_peer_channel' AND name <> 'tbl_node_state' AND name <> 'tbl_node_key_history' AND name <> 'tbl_node_key_conflict' AND name <> 'tbl_accounts_home' AND name <> 'tbl_shared_doors_state'
                AND name <> 'tbl_offboarding' AND name <> 'tbl_offboarding_node' AND name <> 'tbl_removed_person' AND name <> 'tbl_search_state'
                AND name <> 'tbl_folder_acl_path' AND name <> 'tbl_role_folder_acl_path' AND name <> 'tbl_removal_check'
                AND name <> 'tbl_recovery_box_covered' AND name <> 'tbl_sync_covered_event' AND name <> 'tbl_media_waiting_link' AND name <> 'tbl_name_operation' AND name <> 'tbl_article_tag_origin' AND name <> 'tbl_folder_use'
                AND (sql IS NULL OR sql NOT LIKE 'CREATE VIRTUAL%') ORDER BY name").ToList();

    /// <summary>Per table: the row count and a digest of every row (a row is its values, a blob as hex; rows sorted as text).</summary>
    public static SortedDictionary<string, (long Count, string Digest)> Rows(IDbConnection conn, bool maskTimestamps = false)
    {
        var result = new SortedDictionary<string, (long, string)>(StringComparer.Ordinal);
        foreach (var table in RowTables(conn))
        {
            var lines = new List<string>();
            var added = PostBaselineColumns.TryGetValue(table, out var addedColumns) ? addedColumns : null;
            using var cmd = conn.CreateCommand();
            cmd.CommandText = $"SELECT * FROM \"{table}\"";
            // The runner also marks that the folders were taken into the history, and from what version the clock goes on: no migration's rows.
            if (table == "tbl_migration_marker") cmd.CommandText += " WHERE key NOT IN ('folder_history', 'folder_inputs', 'lamport_floor')";
            using (var reader = cmd.ExecuteReader())
                while (reader.Read())
                {
                    var cells = new List<string>(reader.FieldCount);
                    for (var i = 0; i < reader.FieldCount; i++)
                    {
                        // A column a migration after the baseline added is not part of the shape this dump compares with the
                        // old chain: it is skipped here exactly as its COL line is skipped in Shape, so a row's digest
                        // survives 043 (and any later additive migration) unchanged.
                        if (added is not null && added.Contains(reader.GetName(i))) continue;
                        var v = reader.GetValue(i);
                        var cell = v switch { DBNull => "<null>", byte[] b => Convert.ToHexString(b), _ => $"{v.GetType().Name}:{v}" };
                        if (maskTimestamps) cell = Timestamp.Replace(cell, "<ts>");
                        cells.Add(cell);
                    }
                    lines.Add(string.Join("\u001f", cells));
                }
            lines.Sort(StringComparer.Ordinal);
            result[table] = (lines.Count, Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join("\n", lines)))));
        }
        return result;
    }

    public static string RowsText(IDbConnection conn, bool maskTimestamps = false) =>
        string.Join("\n", Rows(conn, maskTimestamps).Select(r => $"{r.Key} {r.Value.Count} {r.Value.Digest}"));

    public static List<(int Version, string Filename)> Ledger(IDbConnection conn) =>
        conn.Query<(int, string)>("SELECT version, filename FROM tbl_migration WHERE version < @first ORDER BY version", new { first = FirstPostBaselineVersion }).ToList();

    public static string FileDigest(string path) => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path)));
}
