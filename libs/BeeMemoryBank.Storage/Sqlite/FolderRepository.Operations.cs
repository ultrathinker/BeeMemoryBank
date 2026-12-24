using System.Data;
using System.Globalization;
using BeeMemoryBank.Core.Models;
using BeeMemoryBank.Storage.Folders;
using Dapper;

namespace BeeMemoryBank.Storage.Sqlite;

/// <summary>
/// Folders reach nodes in any order. What is known of them is kept as inputs: the folder operations
/// (<c>tbl_name_operation</c>) and every article write, and every deletion that names a place (<c>tbl_folder_use</c>). The
/// rows of <c>tbl_folder</c> and the folder of every article are what <see cref="FolderTree"/> makes of those inputs.
///
/// <para>An ordinary write does not read all writes: the folders are built from the operations and the writes marked as
/// having shaped them (made a folder, or gave an id an operation names), which are about as many as there are folders. All
/// writes are read for an operation or a folder-making write older than something already known, and for an id nothing
/// shaping has. Nothing is kept in memory past one operation, or one batch of them.</para>
/// </summary>
public partial class FolderRepository
{
    private const string FolderCreated = "folder_create";
    private const string FolderRenamed = "folder_rename";
    private const string FolderDeleted = "folder_delete";
    private const string FolderPurged = "folder_purge";
    private const string FolderRow = "folder_row";

    // An id operations name that no folder has: looked for once, then only in new writes.
    private const string FolderUnknown = "folder_unknown";

    private const string FolderKinds = "'folder_create', 'folder_rename', 'folder_delete', 'folder_purge', 'folder_row'";

    private const int WriteUse = 0;
    private const int TrashUse = 1;

    // The newest node id there is: a row taken over "as of now" goes after everything of that time.
    private static readonly Guid Last = new("ffffffff-ffff-ffff-ffff-ffffffffffff");

    private sealed class FolderState
    {
        public required FolderHistory History { get; set; }
        public required bool Complete { get; init; }

        /// <summary>The newest version among all inputs.</summary>
        public RowVersion? Latest { get; set; }

        public string Token { get; set; } = "";
        public HashSet<Guid> Expected { get; init; } = [];
        public HashSet<FolderOp> Marked { get; init; } = [];

        /// <summary>What it holds is right for the rows but not to go on from: the next operation reads again.</summary>
        public bool Spent { get; set; }
    }

    /// <summary>What of the rows has to be brought up to date: nothing, the folders, or the folders and every article's.</summary>
    private enum Changed
    {
        Nothing,
        Folders,
        Everything,
    }

    private FolderState? _state;
    private int _batches;

    public async Task InWriteTransactionAsync(Func<IDbTransaction, Task> work)
    {
        using var conn = OpenConnection();
        using var tx = conn.BeginWriteTransaction();
        await work(tx);
        tx.Commit();
        FoldersChanged();
    }

    public void FoldersCommitted() => FoldersChanged();

    public async Task<string?> AskedNameAsync(Guid folderId, IDbTransaction transaction)
    {
        var conn = transaction.Connection!;
        var state = await StateAsync(conn, transaction);
        if (!state.Complete && !state.History.Knows(folderId)) state = await LoadAsync(conn, transaction, complete: true);
        var folder = state.History.Tree.ById(folderId) ?? state.History.LearnedOwner(folderId);
        await KeepAsync(conn, transaction, state);
        return folder?.BaseName;
    }

    public async Task<Folder?> GetActiveByPathUnscopedAsync(string path, IDbTransaction transaction) =>
        await transaction.Connection!.QuerySingleOrDefaultAsync<Folder>(
            $"SELECT {SelectCols} FROM tbl_folder f WHERE f.path = @path AND f.status = 'A'", new { path }, transaction);

    public IDisposable BeginFolderBatch()
    {
        _batches++;
        return new Batch(this);
    }

    private sealed class Batch(FolderRepository repository) : IDisposable
    {
        private bool _done;

        public void Dispose()
        {
            if (_done) return;
            _done = true;
            if (--repository._batches == 0) repository._state = null;
        }
    }

    // ── What is taken in ───────────────────────────────────────────────────────

    public async Task ApplyFolderChangesAsync(IReadOnlyList<FolderChange> changes, DateTime at, IDbTransaction transaction)
    {
        var conn = transaction.Connection!;
        var state = await StateAsync(conn, transaction);
        var added = new List<FolderOp>();
        foreach (var change in changes)
        {
            var op = OperationOf(change);
            if (await InsertOperationAsync(conn, transaction, KindOf(op), op)) added.Add(op);
        }
        if (added.Count == 0) return;

        var changed = Changed.Nothing;
        foreach (var op in added)
        {
            if (Feed(state, op) is not { } result)
            {
                // Read again with every write: the operations just recorded are among what is read.
                state = await LoadAsync(conn, transaction, complete: true);
                changed = Changed.Everything;
                break;
            }
            if (result.Changed > changed) changed = result.Changed;
        }
        await FinishAsync(conn, transaction, state, changed, at);
    }

    public async Task<FolderPlace> ApplyFolderWriteAsync(ArticleFolderWrite write, IDbTransaction transaction)
    {
        var op = FolderOp.Write(write.ArticleId, write.FolderId, write.Path, write.Version, write.KnownUpTo) with { Key = write.FolderKey };
        var (state, folder) = await TakeAsync(op, WriteUse, transaction);
        var place = await PlaceOfAsync(transaction.Connection!, transaction, state, folder, live: true);
        // A write newer than the deletion that named the place of a trashed article leaves that place unknown.
        await SettleTrashAsync(write.ArticleId, transaction);
        return place;
    }

    public async Task<FolderPlace?> ApplyFolderTrashAsync(ArticleFolderWrite deletion, IDbTransaction transaction)
    {
        var op = FolderOp.Lookup(deletion.ArticleId, deletion.FolderId, deletion.Path, deletion.Version) with { Key = deletion.FolderKey };
        await TakeAsync(op, TrashUse, transaction);
        return await SettleTrashAsync(deletion.ArticleId, transaction);
    }

    /// <summary>Puts a trashed article where <see cref="TrashPlaceAsync"/> says; another is left as it is.</summary>
    private async Task<FolderPlace?> SettleTrashAsync(Guid articleId, IDbTransaction transaction)
    {
        var place = await TrashPlaceAsync(articleId, transaction);
        if (place != null)
            await transaction.Connection!.ExecuteAsync(
                "UPDATE tbl_article SET trash_folder_id = @folder WHERE id = @id AND status = 'D' AND remote_subscription_id IS NULL",
                new { id = articleId, folder = place.FolderId }, transaction);
        return place;
    }

    public async Task<FolderPlace?> TrashPlaceAsync(Guid articleId, IDbTransaction transaction)
    {
        var conn = transaction.Connection!;
        var uses = await UsesAsync(conn, transaction, "WHERE lower(article_id) = @article ORDER BY lamport_ts DESC, source_node_id DESC",
            new { article = articleId.ToString("D") });
        var newest = uses.FirstOrDefault(u => u.Op.Kind == FolderOpKind.Lookup).Op;
        if (newest == null) return null;
        if (uses.Any(u => u.Op.Kind == FolderOpKind.Write && u.Op.Version.IsNewerThan(newest.Version)))
            return new FolderPlace(null, newest.Path);

        var state = await StateAsync(conn, transaction);
        var fed = Feed(state, newest);
        if (fed == null)
        {
            state = await LoadAsync(conn, transaction, complete: true);
            fed = Feed(state, newest);
        }
        var place = await PlaceOfAsync(conn, transaction, state, state.History.Tree.TakenOver(newest) ?? fed!.Value.Folder, live: false);
        await KeepAsync(conn, transaction, state);
        return new FolderPlace(place.FolderId, newest.Path);
    }

    public async Task<FolderPlace> PlaceLocalWriteAsync(Guid articleId, string path, RowVersion version, IDbTransaction transaction)
    {
        var conn = transaction.Connection!;
        var row = path == "/" ? null : await LiveAtAsync(conn, transaction, path);
        // A mirror is this node's own: nothing written there is part of the network's folders.
        if (row is { RemoteSubscriptionId: not null }) return new FolderPlace(row.Key, row.Path);
        var write = new ArticleFolderWrite(articleId, path, version)
        {
            // No folder there: this write makes it, and says so by the id it would give it.
            FolderId = path == "/" ? null : row?.Key ?? FolderTree.ImplicitId(path, version),
            FolderKey = row == null ? null : await FolderKeyAsync(row.Key, transaction),
            KnownUpTo = await NewestRenameFromAsync(path, transaction),
        };
        return await ApplyFolderWriteAsync(write, transaction);
    }

    public async Task<Guid?> FolderKeyAsync(Guid folderId, IDbTransaction? transaction = null)
    {
        var conn = transaction?.Connection ?? OpenConnection();
        try
        {
            var key = await conn.QueryFirstOrDefaultAsync<string?>(
                "SELECT folder_key FROM tbl_name_operation WHERE folder_id = @folder AND kind = @row AND folder_key IS NOT NULL",
                new { folder = folderId.ToString("D"), row = FolderRow }, transaction);
            return Guid.TryParse(key, out var id) ? id : null;
        }
        finally
        {
            if (transaction == null) conn.Dispose();
        }
    }

    public async Task<RowVersion?> NewestRenameFromAsync(string path, IDbTransaction? transaction = null)
    {
        var subjects = PathAndParents(path).ToList();
        if (subjects.Count == 0) return null;
        var conn = transaction?.Connection ?? OpenConnection();
        try
        {
            var newest = await conn.QueryFirstOrDefaultAsync<(long LamportTs, string SourceNodeId)?>(
                @"SELECT lamport_ts, source_node_id FROM tbl_name_operation WHERE kind = @rename AND subject IN @subjects
                   ORDER BY lamport_ts DESC, source_node_id DESC LIMIT 1",
                new { rename = FolderRenamed, subjects }, transaction);
            return newest is { } found ? Version(found.LamportTs, found.SourceNodeId) : null;
        }
        finally
        {
            if (transaction == null) conn.Dispose();
        }
    }

    public async Task RebuildFoldersAsync(IDbTransaction? transaction = null)
    {
        if (transaction == null)
        {
            await InWriteTransactionAsync(tx => RebuildFoldersAsync(tx));
            return;
        }
        var conn = transaction.Connection!;
        var state = await LoadAsync(conn, transaction, complete: true);
        await FinishAsync(conn, transaction, state, Changed.Everything, DateTime.UtcNow);
    }

    /// <summary>
    /// Folders deleted for good, recorded once their rows are gone: no operation that comes later brings one back.
    /// </summary>
    public static async Task RecordPurgeAsync(IDbConnection conn, IDbTransaction tx, IEnumerable<Guid> folderIds, RowVersion purge)
    {
        var recorded = false;
        foreach (var id in folderIds)
            recorded |= await InsertOperationAsync(conn, tx, FolderPurged, FolderOp.Purge(id, purge));
        if (!recorded) return;
        var state = await LoadAsync(conn, tx, complete: true);
        await ProjectAsync(conn, tx, state.History, true, Changed.Everything, DateTime.UtcNow);
    }

    /// <summary>
    /// An article deleted for good leaves no record of where it was, except of the folders its writes made: those stay
    /// without saying whose they were.
    /// </summary>
    public static async Task ForgetArticleAsync(IDbConnection conn, IDbTransaction tx, Guid articleId)
    {
        var article = new { article = articleId.ToString("D") };
        await conn.ExecuteAsync("DELETE FROM tbl_folder_use WHERE lower(article_id) = @article AND shaped = 0", article, tx);
        await conn.ExecuteAsync("UPDATE OR REPLACE tbl_folder_use SET article_id = NULL WHERE lower(article_id) = @article", article, tx);
        await TouchAsync(conn, tx);
    }

    /// <summary>
    /// A folder that becomes a mirror is the share's from then on: what this node recorded of the row by itself goes, or the
    /// next recompute would make a second folder at its path.
    /// </summary>
    private static async Task LeaveHistoryAsync(IDbConnection conn, IDbTransaction tx, Guid id)
    {
        var args = new { id = id.ToString("D"), kind = FolderRow };
        await conn.ExecuteAsync("DELETE FROM tbl_name_operation WHERE kind = @kind AND lower(folder_id) = @id", args, tx);
        await conn.ExecuteAsync("DELETE FROM tbl_folder_use WHERE lower(folder_id) = @id", args, tx);
        await TouchAsync(conn, tx);
    }

    // ── The state of one operation or batch ────────────────────────────────────

    private async Task<(FolderState State, TreeFolder? Folder)> TakeAsync(FolderOp op, int use, IDbTransaction transaction)
    {
        var conn = transaction.Connection!;
        var state = await StateAsync(conn, transaction);
        await InsertUseAsync(conn, transaction, use, op);
        var fed = Feed(state, op);
        if (fed == null)
        {
            state = await LoadAsync(conn, transaction, complete: true);
            fed = (Changed.Everything, state.History.Add(op));
        }
        var ended = await FinishAsync(conn, transaction, state, fed.Value.Changed, DateTime.UtcNow);
        // Where projecting needed every write, the folder is that history's.
        return (ended, ended == state ? fed.Value.Folder : ended.History.Add(op));
    }

    /// <summary>Takes one more operation into the state; null when that needs every write and the state has only the shaping ones.</summary>
    private static (Changed Changed, TreeFolder? Folder)? Feed(FolderState state, FolderOp op)
    {
        if (!state.Complete && Named(op).Any(id => !state.History.Knows(id) && !state.Expected.Contains(id))) return null;
        var newest = state.Latest is not { } latest || op.Version.IsNewerThan(latest);

        if (op.Kind is FolderOpKind.Write or FolderOpKind.Lookup)
        {
            var onlyAdds = !newest && op.Kind == FolderOpKind.Write && state.History.OnlyAdds(op)
                           && !PathAndParents(op.Path).Any(path => state.Expected.Contains(FolderTree.ImplicitId(path, op.Version)));
            var replays = state.History.Cost.Replays;
            var folder = state.History.Add(op);
            if (newest) state.Latest = op.Version;
            if (state.History.Cost.Replays == replays) return (Changed.Nothing, folder);
            // A folder made by the newest of all changes nothing for anything else.
            if (newest) return (Changed.Folders, folder);
            if (onlyAdds)
            {
                state.Spent = true;
                return (Changed.Folders, folder);
            }
            return state.Complete ? (Changed.Everything, folder) : null;
        }

        if (newest)
        {
            state.History.Append(op);
            state.Latest = op.Version;
            return (Changed.Folders, null);
        }
        if (!state.Complete) return null;
        state.History = state.History.With(op);
        return (Changed.Everything, null);
    }

    /// <summary>The ids an operation expects to find a folder by.</summary>
    private static IEnumerable<Guid> Named(FolderOp op)
    {
        // A creation or a row gives its folder its id; a write that made its folder names it for the first time.
        if (op.Kind is FolderOpKind.Create or FolderOpKind.Row) yield break;
        if (op.FolderId is { } id && !(op.Kind == FolderOpKind.Write && FolderTree.MadeItsFolder(op))) yield return id;
        if (op.Key is { } key) yield return key;
    }

    private async Task<FolderState> StateAsync(IDbConnection conn, IDbTransaction tx) =>
        _state is { } cached && cached.Token == await TokenAsync(conn, tx) ? cached : await LoadAsync(conn, tx, complete: false);

    private static async Task<FolderState> LoadAsync(IDbConnection conn, IDbTransaction tx, bool complete)
    {
        var operations = await OperationsAsync(conn, tx);
        // In the order they are applied in, or nearly: sorting what is sorted costs little.
        var uses = await UsesAsync(conn, tx, complete ? "ORDER BY lamport_ts, source_node_id" : "WHERE shaped = 1", null);
        var history = FolderHistory.Build(operations.Concat(uses.Select(u => u.Op)));

        var expected = (await conn.QueryAsync<string>("SELECT subject FROM tbl_name_operation WHERE kind = @kind",
            new { kind = FolderUnknown }, tx)).Select(Guid.Parse).ToHashSet();
        var named = operations.Concat(uses.Select(u => u.Op)).SelectMany(Named).ToHashSet();
        var missing = named.Where(id => !history.Knows(id)).ToHashSet();
        if (!complete && !missing.IsSubsetOf(expected)) return await LoadAsync(conn, tx, complete: true);
        history.Watch(expected.Concat(missing));

        var newestUse = await conn.QueryFirstOrDefaultAsync<(long LamportTs, string SourceNodeId)?>(
            "SELECT lamport_ts, source_node_id FROM tbl_folder_use ORDER BY lamport_ts DESC, source_node_id DESC LIMIT 1", transaction: tx);
        RowVersion? latestUse = newestUse is { } use ? Version(use.LamportTs, use.SourceNodeId) : null;
        var state = new FolderState
        {
            History = history,
            Complete = complete,
            Latest = operations.Select(o => (RowVersion?)o.Version).Append(latestUse)
                .Aggregate((RowVersion?)null, (a, b) => b is { } v && (a is not { } known || v.IsNewerThan(known)) ? v : a),
            Token = await TokenAsync(conn, tx),
            Expected = complete ? missing : expected,
            Marked = uses.Where(u => u.Shaped).Select(u => u.Op).ToHashSet(),
        };
        if (complete)
        {
            await MarkCreatorsAsync(conn, tx, state);
            await RememberAsync(conn, tx, state, uses, named, missing);
        }
        return state;
    }

    /// <summary>After reading everything: which writes a later operation needs to have among the shaping ones.</summary>
    private static async Task RememberAsync(IDbConnection conn, IDbTransaction tx, FolderState state,
        List<(FolderOp Op, bool Shaped)> uses, HashSet<Guid> named, HashSet<Guid> missing)
    {
        // The ids the shaping inputs alone do not give a folder: only for those is every write asked which it derives.
        var shaping = FolderHistory.Build((await OperationsAsync(conn, tx))
            .Concat(uses.Where(u => u.Shaped || state.Marked.Contains(u.Op)).Select(u => u.Op)));
        var wanted = named.Where(id => !shaping.Knows(id) && !missing.Contains(id)).ToHashSet();
        if (wanted.Count > 0)
            foreach (var (op, shaped) in uses)
            {
                if (shaped || op.Kind != FolderOpKind.Write || !PathAndParents(op.Path).Any(p => wanted.Contains(FolderTree.ImplicitId(p, op.Version))))
                    continue;
                await MarkShapedAsync(conn, tx, op);
                state.Marked.Add(op);
            }
        await conn.ExecuteAsync("DELETE FROM tbl_name_operation WHERE kind = @kind", new { kind = FolderUnknown }, tx);
        foreach (var id in missing)
            await conn.ExecuteAsync(
                "INSERT INTO tbl_name_operation (kind, subject, lamport_ts) VALUES (@kind, @id, 0)",
                new { kind = FolderUnknown, id = id.ToString("D") }, tx);
    }

    private async Task<FolderState> FinishAsync(IDbConnection conn, IDbTransaction tx, FolderState state, Changed changed, DateTime at)
    {
        // Only what changed the folders can have made a write one that shapes them.
        if (changed != Changed.Nothing)
        {
            await MarkCreatorsAsync(conn, tx, state);
            if (!await ProjectAsync(conn, tx, state.History, state.Complete, changed, at))
            {
                // The rows hold something the shaping writes alone do not explain.
                state = await LoadAsync(conn, tx, complete: true);
                await ProjectAsync(conn, tx, state.History, true, Changed.Everything, at);
            }
        }
        await KeepAsync(conn, tx, state);
        return state;
    }

    private static async Task MarkCreatorsAsync(IDbConnection conn, IDbTransaction tx, FolderState state)
    {
        foreach (var made in state.History.Creators.Where(made => !state.Marked.Contains(made)).ToList())
        {
            await MarkShapedAsync(conn, tx, made);
            state.Marked.Add(made);
        }
    }

    /// <summary>Holds the state for the rest of a batch: it has taken in everything recorded up to now.</summary>
    private async Task KeepAsync(IDbConnection conn, IDbTransaction tx, FolderState state)
    {
        if (_batches == 0 || state.Spent)
        {
            _state = null;
            return;
        }
        state.Token = await TokenAsync(conn, tx);
        _state = state;
    }

    // ── Inputs ─────────────────────────────────────────────────────────────────

    private static FolderOp OperationOf(FolderChange change)
    {
        var op = change.Kind switch
        {
            FolderChangeKind.Create => FolderOp.Create(change.FolderId, change.Path, change.Version),
            FolderChangeKind.Relocate => FolderOp.Relocate(change.FolderId, change.Path, change.NewPath!, change.Version,
                change.Moved switch { true => RelocateKind.Move, false => RelocateKind.Rename, null => RelocateKind.Path }),
            FolderChangeKind.Delete => FolderOp.Delete(change.FolderId, change.Path, change.Version),
            _ => FolderOp.Purge(change.FolderId, change.Version),
        };
        return op with { Key = change.Key };
    }

    private static string KindOf(FolderOp op) => op.Kind switch
    {
        FolderOpKind.Create => FolderCreated,
        FolderOpKind.Relocate => FolderRenamed,
        FolderOpKind.Delete => FolderDeleted,
        FolderOpKind.Purge => FolderPurged,
        _ => FolderRow,
    };

    private static async Task<bool> InsertOperationAsync(IDbConnection conn, IDbTransaction tx, string kind, FolderOp op)
    {
        var inserted = await conn.ExecuteAsync(
            @"INSERT OR IGNORE INTO tbl_name_operation (kind, subject, target, folder_id, lamport_ts, source_node_id, how, folder_key, deleted)
              VALUES (@kind, @subject, @target, @folder, @lamportTs, @source, @how, @key, @deleted)",
            new
            {
                kind, subject = op.Path, target = op.NewPath, folder = op.FolderId?.ToString("D"), lamportTs = op.Version.LamportTs,
                source = op.Version.SourceNodeId.ToString("D"), how = op.How.ToString(), key = op.Key?.ToString("D"), deleted = op.Deleted ? 1 : 0
            }, tx) > 0;
        if (inserted) await TouchAsync(conn, tx);
        return inserted;
    }

    private static async Task InsertUseAsync(IDbConnection conn, IDbTransaction tx, int use, FolderOp op)
    {
        var inserted = await conn.ExecuteAsync(
            @"INSERT OR IGNORE INTO tbl_folder_use
                  (kind, article_id, folder_id, folder_key, path, folder_base_ts, folder_base_node, lamport_ts, source_node_id)
              VALUES (@use, @article, @folder, @key, @path, @baseTs, @baseNode, @lamportTs, @source)",
            new
            {
                use, article = op.ArticleId?.ToString("D"), folder = op.FolderId?.ToString("D"), key = op.Key?.ToString("D"), path = op.Path,
                baseTs = op.Base?.LamportTs, baseNode = op.Base?.SourceNodeId.ToString("D"), lamportTs = op.Version.LamportTs,
                source = op.Version.SourceNodeId.ToString("D")
            }, tx) > 0;
        if (inserted) await TouchAsync(conn, tx);
    }

    private static Task MarkShapedAsync(IDbConnection conn, IDbTransaction tx, FolderOp write) =>
        conn.ExecuteAsync(
            @"UPDATE tbl_folder_use SET shaped = 1
               WHERE kind = @kind AND ifnull(article_id, '') = @article AND lamport_ts = @lamportTs AND source_node_id = @source",
            new
            {
                kind = WriteUse, article = write.ArticleId?.ToString("D") ?? "", lamportTs = write.Version.LamportTs,
                source = write.Version.SourceNodeId.ToString("D")
            }, tx);

    /// <summary>A new mark for every change of the inputs: what is held in memory is good only for the mark it was read at.</summary>
    private static Task TouchAsync(IDbConnection conn, IDbTransaction tx) =>
        conn.ExecuteAsync(
            @"INSERT INTO tbl_migration_marker (key, value, set_at) VALUES ('folder_inputs', @value, @now)
              ON CONFLICT(key) DO UPDATE SET value = excluded.value, set_at = excluded.set_at",
            new { value = Guid.NewGuid().ToString("N"), now = DateTime.UtcNow.ToString("o", CultureInfo.InvariantCulture) }, tx);

    private static async Task<string> TokenAsync(IDbConnection conn, IDbTransaction tx) =>
        await conn.ExecuteScalarAsync<string?>("SELECT value FROM tbl_migration_marker WHERE key = 'folder_inputs'", transaction: tx) ?? "";

    private sealed class OperationRecord
    {
        public string Kind { get; set; } = "";
        public string Subject { get; set; } = "";
        public string? Target { get; set; }
        public string? FolderId { get; set; }
        public long LamportTs { get; set; }
        public string SourceNodeId { get; set; } = "";
        public string? How { get; set; }
        public string? FolderKey { get; set; }
        public bool Deleted { get; set; }
    }

    private static async Task<List<FolderOp>> OperationsAsync(IDbConnection conn, IDbTransaction tx) =>
        (await conn.QueryAsync<OperationRecord>(
            $@"SELECT kind AS Kind, subject AS Subject, target AS Target, folder_id AS FolderId, lamport_ts AS LamportTs,
                      source_node_id AS SourceNodeId, how AS How, folder_key AS FolderKey, deleted AS Deleted
               FROM tbl_name_operation WHERE kind IN ({FolderKinds})", transaction: tx))
        .Select(r => new FolderOp
        {
            Kind = r.Kind switch
            {
                FolderCreated => FolderOpKind.Create,
                FolderRenamed => FolderOpKind.Relocate,
                FolderDeleted => FolderOpKind.Delete,
                FolderPurged => FolderOpKind.Purge,
                _ => FolderOpKind.Row,
            },
            Version = Version(r.LamportTs, r.SourceNodeId),
            FolderId = Id(r.FolderId),
            Key = Id(r.FolderKey),
            Path = r.Kind == FolderPurged ? "/" : r.Subject,
            NewPath = r.Target,
            How = Enum.TryParse<RelocateKind>(r.How, out var how) ? how : RelocateKind.Path,
            Deleted = r.Deleted,
        }).ToList();

    private static async Task<List<(FolderOp Op, bool Shaped)>> UsesAsync(IDbConnection conn, IDbTransaction tx, string where, object? args)
    {
        var uses = new List<(FolderOp, bool)>();
        var ids = new Dictionary<string, Guid?>(StringComparer.Ordinal);
        using var reader = await conn.ExecuteReaderAsync(
            $@"SELECT kind, article_id, folder_id, folder_key, path, folder_base_ts, folder_base_node, lamport_ts, source_node_id, shaped
                 FROM tbl_folder_use {where}", args, tx);
        while (reader.Read())
        {
            uses.Add((new FolderOp
            {
                Kind = reader.GetInt64(0) == TrashUse ? FolderOpKind.Lookup : FolderOpKind.Write,
                ArticleId = reader.IsDBNull(1) ? null : Id(reader.GetString(1)),
                FolderId = Known(2),
                Key = Known(3),
                Path = reader.GetString(4),
                Base = reader.IsDBNull(5) ? null : new RowVersion(reader.GetInt64(5), Known(6) ?? Guid.Empty),
                Version = new RowVersion(reader.GetInt64(7), Known(8) ?? Guid.Empty),
            }, reader.GetInt64(9) != 0));
        }
        return uses;

        // Folder and node ids repeat from row to row.
        Guid? Known(int column)
        {
            if (reader.IsDBNull(column)) return null;
            var text = reader.GetString(column);
            if (!ids.TryGetValue(text, out var id)) ids[text] = id = Id(text);
            return id;
        }
    }

    private static Guid? Id(string? text) => Guid.TryParse(text, out var id) ? id : null;

    private static RowVersion Version(long lamportTs, string? sourceNodeId) =>
        new(lamportTs, Guid.TryParse(sourceNodeId, out var node) ? node : Guid.Empty);

    private static Task<StoredRow?> LiveAtAsync(IDbConnection conn, IDbTransaction tx, string path) =>
        conn.QueryFirstOrDefaultAsync<StoredRow?>(
            @"SELECT id AS Id, path AS Path, status AS Status, remote_subscription_id AS RemoteSubscriptionId
                FROM tbl_folder WHERE path = @path AND status = 'A'", new { path }, tx);

    // ── Paths ──────────────────────────────────────────────────────────────────

    private static string? ParentOf(string path)
    {
        var index = path.TrimEnd('/').LastIndexOf('/');
        return index <= 0 ? null : path[..index];
    }

    private static string NameOf(string path) => path[(path.LastIndexOf('/') + 1)..];

    private static IEnumerable<string> PathAndParents(string path)
    {
        for (string? p = path; p != null && p != "/"; p = ParentOf(p))
            yield return p;
    }
}
