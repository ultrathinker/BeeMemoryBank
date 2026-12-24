using System.Data;
using System.Globalization;
using BeeMemoryBank.Storage.Folders;
using Dapper;

namespace BeeMemoryBank.Storage.Sqlite;

/// <summary>
/// Folders and articles that have no inputs (a database of a release before the folder history, or a copy taken from one)
/// are taken into the history as they stand, so that computing them from it changes nothing.
/// </summary>
public partial class FolderRepository
{
    private const string AdoptedMarker = "folder_history";

    /// <summary>Once for a database, after its migrations.</summary>
    internal static async Task AdoptOnceAsync(IDbConnection conn)
    {
        const string done = "SELECT EXISTS (SELECT 1 FROM tbl_migration_marker WHERE key = @key)";
        if (await conn.ExecuteScalarAsync<long>(done, new { key = AdoptedMarker }) != 0) return;
        using var tx = conn.BeginWriteTransaction();
        if (await conn.ExecuteScalarAsync<long>(done, new { key = AdoptedMarker }, tx) == 0)
        {
            await AdoptAsync(conn, tx);
            // The clock starts from the log and this floor, and a database may hold rows above its log (one restored by an
            // older release), in the history or not: what is done next has to be above all of them.
            var held = SnapshotTables.HighestLamport(conn, tx, withEventLog: true, below: LamportFloor.TooHigh);
            if (held > 0) LamportFloor.Raise(conn, tx, held);
            await conn.ExecuteAsync("INSERT INTO tbl_migration_marker (key, value, set_at) VALUES (@key, '1', @now)",
                new { key = AdoptedMarker, now = DateTime.UtcNow.ToString("o", CultureInfo.InvariantCulture) }, tx);
        }
        tx.Commit();
    }

    /// <summary>
    /// After the content of a database was replaced or filled from a snapshot: what came without inputs is taken into the
    /// history, and the rows and articles are brought to what all inputs say. In the transaction of the import.
    /// </summary>
    /// <param name="withHistory">The imported database keeps the folder history (<see cref="SnapshotTableImport.SnapshotHasHistory"/>).</param>
    public static async Task TakeInImportedAsync(IDbConnection conn, IDbTransaction tx, bool withHistory)
    {
        await AdoptAsync(conn, tx, withHistory);
        var state = await LoadAsync(conn, tx, complete: true);
        await ProjectAsync(conn, tx, state.History, true, Changed.Everything, DateTime.UtcNow);
        await TouchAsync(conn, tx);
    }

    /// <summary>
    /// For tests: every id a folder is known by here, with all the ids of that folder and the path of its live row. Reads
    /// only.
    /// </summary>
    internal static async Task<Dictionary<Guid, (string? Path, Guid[] Ids)>> FolderIdentitiesAsync(IDbConnection conn)
    {
        using var tx = conn.BeginWriteTransaction();
        var state = await LoadAsync(conn, tx, complete: true);
        var live = (await conn.QueryAsync<(string Id, string Path)>(
                "SELECT id, path FROM tbl_folder WHERE status = 'A' AND remote_subscription_id IS NULL", transaction: tx))
            .ToDictionary(row => Guid.Parse(row.Id), row => row.Path);
        var result = new Dictionary<Guid, (string?, Guid[])>();
        foreach (var folder in state.History.Tree.Folders)
        {
            var path = folder.Ids.Where(live.ContainsKey).Select(id => live[id]).FirstOrDefault();
            var ids = folder.Ids.ToArray();
            foreach (var id in ids) result[id] = (folder.IsAlive ? path : null, ids);
        }
        tx.Rollback();
        return result;
    }

    private sealed class AdoptedArticle
    {
        public string Id { get; set; } = "";
        public string Status { get; set; } = "";
        public string? FolderId { get; set; }
        public string? TrashFolderId { get; set; }
        public string TreePath { get; set; } = "";
        public long LamportTs { get; set; }
        public string? SourceNodeId { get; set; }
    }

    /// <summary>
    /// Adds the inputs that are missing: for a row no folder of the history has, a live article no write is known of, and a
    /// trashed one whose folder is known. Run again it adds nothing. Also run after the content of a database was replaced.
    /// </summary>
    /// <param name="withHistory">
    /// The rows come from a database that keeps the history: a row of it that only stands above a mirror, a deleted one
    /// included, is that node's own stand-in and no folder. A database from before the history had no stand-ins, so there such a row is a folder.
    /// </param>
    public static async Task AdoptAsync(IDbConnection conn, IDbTransaction tx, bool withHistory = false)
    {
        var uses = await UsesAsync(conn, tx, "", null);
        var history = FolderHistory.Build((await OperationsAsync(conn, tx)).Concat(uses.Select(u => u.Op)));
        var known = history.Tree.Folders.SelectMany(f => f.Ids).ToHashSet();
        var rows = (await conn.QueryAsync<StoredRow>(
            @"SELECT id AS Id, path AS Path, name AS Name, status AS Status, lamport_ts AS LamportTs, source_node_id AS SourceNodeId,
                     remote_subscription_id AS RemoteSubscriptionId
                FROM tbl_folder WHERE remote_subscription_id IS NULL", transaction: tx)).ToDictionary(r => r.Key);

        var mirrors = withHistory
            ? (await conn.QueryAsync<string>(
                "SELECT path FROM tbl_folder WHERE remote_subscription_id IS NOT NULL", transaction: tx)).ToList()
            : [];
        bool StandsIn(StoredRow row) => row.Alive && mirrors.Any(m => m.StartsWith(row.Path + "/", StringComparison.Ordinal));

        foreach (var row in rows.Values.Where(r => !known.Contains(r.Key) && !StandsIn(r)))
            await InsertOperationAsync(conn, tx, FolderRow,
                FolderOp.Row(row.Key, row.Path, Version(row.LamportTs, row.SourceNodeId), deleted: !row.Alive));

        var written = uses.Where(u => u.Op.Kind == FolderOpKind.Write).Select(u => u.Op.ArticleId).ToHashSet();
        var trashed = uses.Where(u => u.Op.Kind == FolderOpKind.Lookup).Select(u => u.Op.ArticleId).ToHashSet();
        var articles = await conn.QueryAsync<AdoptedArticle>(
            @"SELECT id AS Id, status AS Status, folder_id AS FolderId, trash_folder_id AS TrashFolderId, tree_path AS TreePath,
                     lamport_ts AS LamportTs, source_node_id AS SourceNodeId
                FROM tbl_article WHERE remote_subscription_id IS NULL AND (folder_id IS NOT NULL OR trash_folder_id IS NOT NULL)",
            transaction: tx);
        foreach (var article in articles)
        {
            if (Core.Services.TreePathCanonicalizer.IsIllegal(article.TreePath) || Id(article.Id) is not { } id) continue;
            var version = Version(article.LamportTs, article.SourceNodeId);
            if (article.Status == "A")
            {
                if (written.Contains(id) || Id(article.FolderId) is not { } folderId || !rows.TryGetValue(folderId, out var row)) continue;
                await InsertUseAsync(conn, tx, WriteUse,
                    FolderOp.Write(id, folderId, row.Path, version) with { Key = FolderTree.RowKey(row.Path) });
            }
            else if (!trashed.Contains(id) && Id(article.TrashFolderId) is { } folderId && rows.TryGetValue(folderId, out var row))
            {
                // At the version of the deletion, older than the row's though it may be: the tree finds the folder of a row.
                await InsertUseAsync(conn, tx, TrashUse,
                    FolderOp.Lookup(id, folderId, article.TreePath, version) with { Key = FolderTree.RowKey(row.Path) });
            }
        }

        var all = await UsesAsync(conn, tx, "", null);
        var made = FolderHistory.Build((await OperationsAsync(conn, tx)).Concat(all.Select(u => u.Op)));
        foreach (var write in made.Creators)
            await MarkShapedAsync(conn, tx, write);
    }
}
