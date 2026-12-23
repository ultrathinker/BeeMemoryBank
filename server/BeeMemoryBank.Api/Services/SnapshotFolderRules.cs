using Microsoft.Data.Sqlite;

namespace BeeMemoryBank.Api.Services;

/// <summary>
/// The node's own folder rules (<c>tbl_folder_acl_entry</c>, <c>tbl_role_folder_acl_entry</c>) across a restore that replaces <c>tbl_folder</c>. A rule
/// says what somebody may see at a PATH; the folder id it points to differs from node to node (a folder made by saving an article has its own id on
/// each) and a restored content may not have the folder at all. So a rule is read with the path of its folder before the content is replaced, and put
/// back on the folder of that path afterwards; where the content has none, on a deleted folder row of that path, which the access checks count. No rule is
/// dropped, and none reaches a path it did not name before - except what forbids, which also goes with its folder when the content moved it to another
/// path: a deny as it is, a read-only mark only where reading is already given (<see cref="FollowContent"/>). An allow of a deleted folder gave
/// nothing, and is not moved onto another folder that has its path (the folder it was given for may itself come back live). The rules kept by path are not replaced by a restore; they follow the content too (<see cref="FollowKept"/>).
/// </summary>
internal static class SnapshotFolderRules
{
    /// <summary>The two rule tables and the column that names whom a rule is for.</summary>
    internal static readonly (string Table, string Subject)[] Tables =
        [("tbl_folder_acl_entry", "user_id"), ("tbl_role_folder_acl_entry", "role_name")];

    /// <summary>The two tables of rules kept by path, in the same order.</summary>
    internal static readonly (string Table, string Subject)[] KeptTables =
        [("tbl_folder_acl_path", "user_id"), ("tbl_role_folder_acl_path", "role_name")];

    /// <summary>A folder row as far as a rule needs it (to make a deleted row of the same path).</summary>
    internal sealed record Folder(string Path, string Name, string? ParentPath, long LamportTs, string? SourceNodeId, string CreatedAt, string Status);

    /// <summary>One rule with the folder it was on. <see cref="Subject"/> is the user id or the role name, as the column holds it.</summary>
    internal sealed record Rule(string Table, string SubjectColumn, object Subject, string FolderId, string Effect, long ReadOnly, string CreatedAt, Folder Folder)
    {
        /// <summary>An allow given for a folder that is deleted: it gives nothing where it is, and must not start to on another folder.</summary>
        public bool GivesNothing => Effect == "allow" && Folder.Status != "A";
    }

    /// <summary>
    /// The rules of the database with the path of each one's folder. A rule whose folder row is already missing has no path to keep and is not
    /// listed (it stays where it is).
    /// </summary>
    internal static List<Rule> Read(SqliteConnection conn, SqliteTransaction? tx)
    {
        var rules = new List<Rule>();
        foreach (var (table, subject) in Tables)
        {
            using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText =
                $@"SELECT a.{subject}, a.folder_id, a.effect, a.is_read_only, a.created_at,
                          f.path, f.name, f.parent_path, f.lamport_ts, f.source_node_id, f.created_at, f.status
                     FROM {table} a JOIN tbl_folder f ON f.id = a.folder_id";
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
                rules.Add(new Rule(table, subject, reader.GetValue(0), reader.GetString(1), reader.GetString(2), reader.GetInt64(3), reader.GetString(4),
                    new Folder(reader.GetString(5), reader.GetString(6), reader.IsDBNull(7) ? null : reader.GetString(7), reader.GetInt64(8),
                        reader.IsDBNull(9) ? null : reader.GetString(9), reader.GetString(10), reader.GetString(11))));
        }
        return rules;
    }

    /// <summary>Takes the given rules out and puts each back by its path, after the folder table was replaced.</summary>
    internal static void Reattach(SqliteConnection conn, SqliteTransaction tx, IReadOnlyList<Rule> rules)
    {
        // All of them first: two rules that end on one folder must merge with each other, never with a row that is about to move.
        foreach (var rule in rules)
            Execute(conn, tx, $"DELETE FROM {rule.Table} WHERE {rule.SubjectColumn} = @subject AND folder_id = @folder AND effect = @effect",
                ("subject", rule.Subject), ("folder", rule.FolderId), ("effect", rule.Effect));

        foreach (var rule in InPlacingOrder(rules))
            Place(conn, tx, rule);
        FollowContent(conn, tx, rules);
        FollowKept(conn, tx);
    }

    /// <summary>
    /// The rules kept by path, after the folder table was replaced: where the content holds a folder they were written for, or follow, under
    /// another path, they apply there as well. They only forbid, so one more path never gives anything. Run it once the new folders are in.
    /// </summary>
    internal static void FollowKept(SqliteConnection conn, SqliteTransaction tx)
    {
        foreach (var (table, subject) in KeptTables)
            foreach (var reference in new[] { "follows_id", "folder_id" })
                Execute(conn, tx,
                    $@"INSERT OR IGNORE INTO {table} ({subject}, folder_id, follows_id, folder_path, effect, is_read_only, created_at)
                       SELECT k.{subject}, k.folder_id, f.id, f.path, k.effect, k.is_read_only, k.created_at
                         FROM {table} k JOIN tbl_folder f ON f.id = k.{reference}
                        WHERE f.path <> k.folder_path");
    }

    /// <summary>The rules that give nothing last: where one of them may join depends on what the others have given by then.</summary>
    internal static IEnumerable<Rule> InPlacingOrder(IEnumerable<Rule> rules) => rules.OrderBy(rule => rule.GivesNothing);

    /// <summary>Writes one rule by its path (see the class summary).</summary>
    internal static void Place(SqliteConnection conn, SqliteTransaction tx, Rule rule) => Put(conn, tx, rule, FolderFor(conn, tx, rule));

    /// <summary>
    /// For the rules whose folder the restored content has under another path: what they forbid applies there too. Run it once every rule is in place,
    /// since where reading is given is read from the rules. A deny is written on that folder. Read-only exists only as a mark on an allow, so it is
    /// written only where an allow already gives reading: on the folder itself when one covers it, and on every permitted folder below it.
    /// </summary>
    internal static void FollowContent(SqliteConnection conn, SqliteTransaction tx, IReadOnlyList<Rule> rules)
    {
        foreach (var rule in rules)
        {
            if (PathOf(conn, tx, rule.FolderId) is not { } movedTo || movedTo == rule.Folder.Path) continue;
            if (rule.Effect == "deny") Put(conn, tx, rule, rule.FolderId);
            else if (rule.ReadOnly != 0) KeepReadOnly(conn, tx, rule, movedTo);
        }
    }

    private static void KeepReadOnly(SqliteConnection conn, SqliteTransaction tx, Rule rule, string path)
    {
        var (users, roles) = (Tables[0], Tables[1]);
        if (rule.SubjectColumn == users.Subject)
        {
            // What the person reads there, through their own rules or their role's, they may not write: a mark of their own.
            var role = Strings(conn, tx, "SELECT role FROM tbl_user WHERE id = @subject", rule.Subject).FirstOrDefault();
            var allowed = AllowedPaths(conn, tx, users, rule.Subject).Concat(role is null ? [] : AllowedPaths(conn, tx, roles, role));
            Mark(conn, tx, rule, users, rule.Subject, allowed, path);
            return;
        }

        // What the role gives, the mark goes on the role; what one of its people reads through an allow of their own, on that person only - a row
        // of the role would give reading to all the others.
        Mark(conn, tx, rule, roles, rule.Subject, AllowedPaths(conn, tx, roles, rule.Subject), path);
        foreach (var userId in Strings(conn, tx, "SELECT CAST(id AS TEXT) FROM tbl_user WHERE role = @subject", rule.Subject))
        {
            var subject = long.Parse(userId, System.Globalization.CultureInfo.InvariantCulture);
            Mark(conn, tx, rule, users, subject, AllowedPaths(conn, tx, users, subject), path);
        }
    }

    private static void Mark(SqliteConnection conn, SqliteTransaction tx, Rule like, (string Table, string Subject) table, object subject,
        IEnumerable<string> allowedPaths, string path)
    {
        foreach (var allowed in allowedPaths.Distinct().ToList())
        {
            var target = Covers(allowed, path) ? path : Covers(path, allowed) ? allowed : null;
            if (target is null) continue;
            var mark = like with { Table = table.Table, SubjectColumn = table.Subject, Subject = subject, Effect = "allow", ReadOnly = 1 };
            var folder = Strings(conn, tx,
                "SELECT id FROM tbl_folder WHERE path = @subject ORDER BY (status = 'A') DESC, updated_at DESC, id LIMIT 1", target).First();
            Put(conn, tx, mark, folder);
        }
    }

    // The same test the access checks make of a rule's path against a path.
    private static bool Covers(string rulePath, string path) =>
        rulePath == "/" || path == rulePath || path.StartsWith(rulePath + "/", StringComparison.Ordinal);

    private static List<string> AllowedPaths(SqliteConnection conn, SqliteTransaction tx, (string Table, string Subject) table, object subject) =>
        Strings(conn, tx,
            $"SELECT f.path FROM {table.Table} a JOIN tbl_folder f ON f.id = a.folder_id WHERE a.{table.Subject} = @subject AND a.effect = 'allow' AND f.status = 'A'",
            subject);

    private static List<string> Strings(SqliteConnection conn, SqliteTransaction tx, string sql, object subject)
    {
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = sql;
        cmd.Parameters.AddWithValue("subject", subject);
        using var reader = cmd.ExecuteReader();
        var values = new List<string>();
        while (reader.Read()) values.Add(reader.GetString(0));
        return values;
    }

    /// <summary>
    /// The folder of the rule's path: its own id when that still has the path, else the live folder there, else a deleted row, made if need be.
    /// A rule that gives nothing goes to a live folder of another id only where its subject already has an allow: there it can add a read-only
    /// mark and gives nothing new.
    /// </summary>
    private static string FolderFor(SqliteConnection conn, SqliteTransaction tx, Rule rule)
    {
        using (var find = conn.CreateCommand())
        {
            find.Transaction = tx;
            find.CommandText = $@"SELECT id FROM tbl_folder WHERE path = @path
                                     AND (id = @id OR @inert = 0 OR status <> 'A' OR EXISTS (SELECT 1 FROM {rule.Table} a
                                            WHERE a.folder_id = tbl_folder.id AND a.{rule.SubjectColumn} = @subject AND a.effect = 'allow'))
                                  ORDER BY (id = @id) DESC, (status = 'A') DESC, updated_at DESC, id LIMIT 1";
            find.Parameters.AddWithValue("path", rule.Folder.Path);
            find.Parameters.AddWithValue("id", rule.FolderId);
            find.Parameters.AddWithValue("inert", rule.GivesNothing ? 1 : 0);
            find.Parameters.AddWithValue("subject", rule.Subject);
            if (find.ExecuteScalar() is string found) return found;
        }

        var id = PathOf(conn, tx, rule.FolderId) is null ? rule.FolderId : Guid.NewGuid().ToString().ToUpperInvariant();
        var now = DateTime.UtcNow.ToString("O");
        Execute(conn, tx,
            @"INSERT INTO tbl_folder (id, path, name, parent_path, status, lamport_ts, source_node_id, created_at, updated_at, deleted_at)
              VALUES (@id, @path, @name, @parent, 'D', @ts, @source, @created, @now, @now)",
            ("id", id), ("path", rule.Folder.Path), ("name", rule.Folder.Name), ("parent", rule.Folder.ParentPath), ("ts", rule.Folder.LamportTs),
            ("source", rule.Folder.SourceNodeId), ("created", rule.Folder.CreatedAt), ("now", now));
        return id;
    }

    /// <summary>Writes the rule on <paramref name="folderId"/>; where one is there already, the stricter of the two stays.</summary>
    private static void Put(SqliteConnection conn, SqliteTransaction tx, Rule rule, string folderId) =>
        Execute(conn, tx,
            $@"INSERT INTO {rule.Table} ({rule.SubjectColumn}, folder_id, effect, is_read_only, created_at)
               VALUES (@subject, @folder, @effect, @readOnly, @created)
               ON CONFLICT({rule.SubjectColumn}, folder_id, effect) DO UPDATE SET is_read_only = MAX(is_read_only, excluded.is_read_only)",
            ("subject", rule.Subject), ("folder", folderId), ("effect", rule.Effect), ("readOnly", rule.ReadOnly), ("created", rule.CreatedAt));

    private static string? PathOf(SqliteConnection conn, SqliteTransaction tx, string folderId)
    {
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "SELECT path FROM tbl_folder WHERE id = @id";
        cmd.Parameters.AddWithValue("id", folderId);
        return cmd.ExecuteScalar() as string;
    }

    private static void Execute(SqliteConnection conn, SqliteTransaction tx, string sql, params (string Name, object? Value)[] parameters)
    {
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = sql;
        foreach (var (name, value) in parameters)
            cmd.Parameters.AddWithValue(name, value ?? DBNull.Value);
        cmd.ExecuteNonQuery();
    }
}
