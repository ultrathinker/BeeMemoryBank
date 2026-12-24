using System.Data;
using Dapper;

namespace BeeMemoryBank.Integration.Tests;

/// <summary>
/// A bank as release 2.13.0 kept it: the schema without the folder history, folders nobody created by name, deleted folders
/// and a trash.
/// </summary>
internal static class PreHistoryBank
{
    private static readonly Guid Work = new("10000000-0000-0000-0000-000000000001");
    private static readonly Guid Notes = new("10000000-0000-0000-0000-000000000002");
    private static readonly Guid OldDeleted = new("10000000-0000-0000-0000-000000000003");
    private static readonly Guid OldAgain = new("10000000-0000-0000-0000-000000000004");
    private static readonly Guid Orphan = new("10000000-0000-0000-0000-000000000005");
    private static readonly Guid Peer = new("20000000-0000-0000-0000-000000000001");

    /// <summary>What migration 059 adds, taken away again. The ledger still names it.</summary>
    public const string WithoutTheHistory =
        """
        DROP TRIGGER trg_article_text_ai; DROP TRIGGER trg_article_text_au;
        DROP TRIGGER trg_article_trash_ai; DROP TRIGGER trg_article_trash_au; DROP TRIGGER trg_article_trash_revived;
        DROP TABLE tbl_folder_use; DROP TABLE tbl_article_tag_origin; DROP TABLE tbl_name_operation;
        ALTER TABLE tbl_article DROP COLUMN trash_folder_id;
        ALTER TABLE tbl_article DROP COLUMN text_lamport_ts;
        ALTER TABLE tbl_article DROP COLUMN text_source_node_id;
        ALTER TABLE tbl_tombstone DROP COLUMN folder_id;
        ALTER TABLE tbl_tombstone DROP COLUMN tree_path;
        DELETE FROM tbl_migration_marker WHERE key IN ('folder_history', 'folder_inputs');
        """;

    /// <summary>And the ledger of 2.13.0, so that the next open runs the migration. It refuses deletions; that open puts its guard back.</summary>
    public const string TheLedgerToo =
        """
        DROP TRIGGER trg_migration_ledger_guard;
        DELETE FROM tbl_migration WHERE version = 59;
        """;

    public const string Folders =
        """
        SELECT upper(id) || ' ' || path || ' ' || name || ' ' || ifnull(parent_path, '') || ' ' || status || ' ' || lamport_ts
               || ' ' || upper(ifnull(source_node_id, '')) || ' ' || ifnull(deleted_at, '')
          FROM tbl_folder ORDER BY id
        """;

    /// <summary>The articles, with the folder a trashed one was deleted from: in 2.13 it was still its folder.</summary>
    public static string ArticlesBefore => Articles("CASE WHEN status = 'D' THEN folder_id END");

    public static string ArticlesAfter => Articles("trash_folder_id");

    private static string Articles(string trashFolder) =>
        $"""
        SELECT title || ' ' || status || ' ' || tree_path || ' ' || upper(ifnull({trashFolder}, '-')) || ' ' || lamport_ts
          FROM tbl_article ORDER BY title
        """;

    /// <summary>The rules on folders, by the folder's path: what a restore has to keep.</summary>
    public const string Rules =
        """
        SELECT a.role_name || ' ' || a.effect || ' ' || a.is_read_only || ' ' || f.path || ' ' || f.status
          FROM tbl_role_folder_acl_entry a JOIN tbl_folder f ON f.id = a.folder_id
        UNION ALL SELECT role_name || ' ' || effect || ' ' || is_read_only || ' ' || folder_path || ' kept' FROM tbl_role_folder_acl_path
        ORDER BY 1
        """;

    public static async Task FillAsync(IDbConnection conn)
    {
        var at = "2026-11-01T10:00:00Z";
        async Task Folder(Guid id, string path, long lamport, bool deleted = false) =>
            await conn.ExecuteAsync(
                @"INSERT INTO tbl_folder (id, path, name, parent_path, status, lamport_ts, source_node_id, created_at, updated_at, deleted_at)
                  VALUES (@id, @path, @name, @parent, @status, @lamport, @node, @at, @at, @deletedAt)",
                new
                {
                    id, path, name = path[(path.LastIndexOf('/') + 1)..],
                    parent = path.LastIndexOf('/') == 0 ? null : path[..path.LastIndexOf('/')], status = deleted ? "D" : "A",
                    lamport, node = Peer, at, deletedAt = deleted ? at : null,
                });

        // Made by name; made by a write; deleted; made again on the same path by a write; deleted with its parent gone.
        await Folder(Work, "/Work", 5);
        await Folder(Notes, "/Work/Notes", 0);
        await Folder(OldDeleted, "/Old", 7, deleted: true);
        await Folder(OldAgain, "/Old", 0);
        await Folder(Orphan, "/Gone/Sub", 9, deleted: true);

        async Task Article(string title, string path, Guid? folder, long lamport, bool deleted = false) =>
            await conn.ExecuteAsync(
                @"INSERT INTO tbl_article (id, title, tree_path, folder_id, status, lamport_ts, source_node_id, created_at, updated_at, deleted_at)
                  VALUES (@id, @title, @path, @folder, @status, @lamport, @node, @at, @at, @deletedAt)",
                new { id = Guid.NewGuid(), title, path, folder, status = deleted ? "D" : "A", lamport, node = Peer, at, deletedAt = deleted ? at : null });

        await Article("kept", "/Work/Notes", Notes, 3);
        await Article("older than its folder's last change", "/Work", Work, 4);
        await Article("on the path used again", "/Old", OldAgain, 8);
        await Article("at the root", "/", null, 2);
        await Article("trashed from a live folder", "/Work", Work, 11, deleted: true);
        await Article("trashed before its folder was renamed", "/Work/Notes", Notes, 2, deleted: true);
        // A folder deletion left the article in the trash with its path and no folder.
        await Article("trashed with its folder", "/Old", null, 6, deleted: true);

        await conn.ExecuteAsync(
            @"INSERT INTO tbl_role_folder_acl_entry (role_name, folder_id, effect, is_read_only, created_at)
              VALUES ('user', @Notes, 'deny', 0, @at), ('user', @OldDeleted, 'deny', 0, @at)", new { Notes, OldDeleted, at });
    }
}
