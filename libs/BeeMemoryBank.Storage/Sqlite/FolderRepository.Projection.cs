using System.Data;
using BeeMemoryBank.Core;
using BeeMemoryBank.Core.Models;
using BeeMemoryBank.Core.Services;
using BeeMemoryBank.Storage.Folders;
using Dapper;

namespace BeeMemoryBank.Storage.Sqlite;

/// <summary>
/// The rows of <c>tbl_folder</c> and the folder of every article, brought to what <see cref="FolderHistory"/> says. A row
/// keeps its id for as long as the folder has that id among its own, so folder rules stay on it. A mirror of someone else's
/// share is not part of the history: it is mounted where this node chose, and it is the one that gives way for a name.
/// </summary>
public partial class FolderRepository
{
    private sealed class StoredRow
    {
        public string Id { get; set; } = "";
        public string Path { get; set; } = "";
        public string Name { get; set; } = "";
        public string? ParentPath { get; set; }
        public string Status { get; set; } = "";
        public long LamportTs { get; set; }
        public string? SourceNodeId { get; set; }
        public string? RemoteSubscriptionId { get; set; }
        public Guid Key => Guid.Parse(Id);
        public bool Alive => Status == "A";
    }

    private sealed record Wanted(TreeFolder Folder, Guid Id, StoredRow? Row, string Path, string Name, bool Alive, RowVersion Version)
    {
        public string Status => Alive ? "A" : "D";
        public string? Parent => ParentOf(Path);
        public bool Moved => Row != null && (Row.Path != Path || Row.Alive != Alive);

        public bool Differs => Row != null && (Moved || Row.Name != Name || Row.ParentPath != Parent
                                               || Version != FolderRepository.Version(Row.LamportTs, Row.SourceNodeId));
    }

    /// <summary>A row that gives up its place: to the row <paramref name="Into"/>, or to the root when there is none.</summary>
    private sealed record Gone(StoredRow From, Guid? Into, string IntoPath, bool Twin);

    /// <returns>
    /// False, with nothing changed, when only the shaping writes were read and a live row is not explained by them.
    /// </returns>
    private static async Task<bool> ProjectAsync(IDbConnection conn, IDbTransaction tx, FolderHistory history, bool complete,
        Changed changed, DateTime at)
    {
        var rows = (await conn.QueryAsync<StoredRow>(
            @"SELECT id AS Id, path AS Path, name AS Name, parent_path AS ParentPath, status AS Status, lamport_ts AS LamportTs,
                     source_node_id AS SourceNodeId, remote_subscription_id AS RemoteSubscriptionId
                FROM tbl_folder", transaction: tx)).ToList();
        var plain = rows.Where(r => r.RemoteSubscriptionId == null).ToDictionary(r => r.Key);
        var mirrors = rows.Where(r => r.RemoteSubscriptionId != null && r.Alive).ToList();

        var (wanted, gone) = Match(history, plain, rows.Select(r => r.Key).ToHashSet());
        var live = wanted.Where(w => w.Alive).ToDictionary(w => w.Path, StringComparer.Ordinal);
        var taken = wanted.Select(w => w.Id).Concat(gone.Select(g => g.From.Key)).ToHashSet();

        // Live rows the history says nothing of. One above a mirror stands for it; another gives way.
        var overlays = new List<StoredRow>();
        foreach (var row in plain.Values.Where(r => r.Alive && !taken.Contains(r.Key)).OrderBy(r => r.Path, StringComparer.Ordinal))
        {
            var same = live.GetValueOrDefault(row.Path);
            if (same == null && mirrors.Any(m => m.Path.StartsWith(row.Path + "/", StringComparison.Ordinal)))
                overlays.Add(row);
            else if (!complete)
                return false;
            else
                gone.Add(new Gone(row, same?.Id, same?.Path ?? "/", Twin: false));
        }

        var mirrorMoves = MirrorMoves(mirrors, live, overlays);
        // Read before anything moves: a folder that comes to the old path brings rules that were never the mirror's.
        var closed = await RestrictionsOnAsync(conn, tx, mirrorMoves);

        // Every row that changes its path or comes or goes is set aside first, so that no two ever stand on one path.
        foreach (var id in wanted.Where(w => w.Moved).Select(w => w.Row!.Id)
                     .Concat(gone.Select(g => g.From.Id)).Concat(mirrorMoves.Select(m => m.Row.Id)))
            await conn.ExecuteAsync("UPDATE tbl_folder SET path = char(1) || id WHERE id = @id", new { id }, tx);

        foreach (var w in wanted.Where(w => w.Row == null))
            await conn.ExecuteAsync(
                @"INSERT INTO tbl_folder (id, path, name, parent_path, status, lamport_ts, source_node_id, created_at, updated_at, deleted_at, is_system)
                  VALUES (@id, @path, @name, @parent, @status, @lamportTs, @sourceNodeId, @at, @at, @deletedAt, @isSystem)",
                new
                {
                    id = w.Id, path = w.Path, name = w.Name, parent = w.Parent, status = w.Status, lamportTs = w.Version.LamportTs,
                    sourceNodeId = w.Version.SourceNodeId, at, deletedAt = w.Alive ? (DateTime?)null : at,
                    isSystem = SystemFolders.IsReservedSystemPath(w.Path) ? 1 : 0
                }, tx);

        foreach (var row in gone)
            await RemoveRowAsync(conn, tx, row);

        foreach (var w in wanted.Where(w => w.Differs))
            await conn.ExecuteAsync(
                @"UPDATE tbl_folder
                     SET path = @path, name = @name, parent_path = @parent, status = @status, lamport_ts = @lamportTs,
                         source_node_id = @sourceNodeId, updated_at = @at,
                         deleted_at = CASE WHEN @status = 'A' THEN NULL ELSE COALESCE(deleted_at, @at) END,
                         cascade_delete_op_id = CASE WHEN @status = 'A' THEN NULL ELSE cascade_delete_op_id END,
                         is_system = CASE WHEN @isSystem = 1 THEN 1 ELSE is_system END
                   WHERE id = @id",
                new
                {
                    id = w.Row!.Id, path = w.Path, name = w.Name, parent = w.Parent, status = w.Status, lamportTs = w.Version.LamportTs,
                    sourceNodeId = w.Version.SourceNodeId, at, isSystem = SystemFolders.IsReservedSystemPath(w.Path) ? 1 : 0
                }, tx);

        await MoveRulesAsync(conn, tx, wanted);

        foreach (var w in wanted.Where(w => w.Alive && (w.Row == null || !w.Row.Alive)))
            await TakeOverRulesOfThePathAsync(conn, tx, w.Id, w.Path);

        await MoveContentAsync(conn, tx, wanted);
        await MoveMirrorsAsync(conn, tx, mirrorMoves);
        await CloseAsync(conn, tx, closed);
        await StandAboveMirrorsAsync(conn, tx, wanted, mirrors, mirrorMoves, overlays, at);

        if (changed == Changed.Everything) await PlaceArticlesAsync(conn, tx, history, wanted);
        return true;
    }

    /// <summary>Which row is which folder. A folder's rows beyond one are its twins, proved to be it.</summary>
    private static (List<Wanted>, List<Gone>) Match(FolderHistory history, Dictionary<Guid, StoredRow> plain, HashSet<Guid> occupied)
    {
        var learned = plain.Keys.Select(id => (Id: id, Folder: history.LearnedOwner(id))).Where(row => row.Folder != null)
            .ToLookup(row => row.Folder!, row => row.Id);
        var wanted = new List<Wanted>();
        var gone = new List<Gone>();
        var taken = new HashSet<Guid>();
        var folders = history.Tree.Folders.Select(f => (Folder: f, f.Path))
            .OrderByDescending(f => f.Folder.IsAlive).ThenBy(f => f.Path, StringComparer.Ordinal).ThenBy(f => f.Folder.RowId);
        foreach (var (folder, path) in folders)
        {
            var own = folder.Ids.Concat(learned[folder]).Where(id => plain.ContainsKey(id) && !taken.Contains(id)).Select(id => plain[id])
                .OrderByDescending(r => r.Alive == folder.IsAlive).ThenByDescending(r => r.Key == folder.RowId).ThenBy(r => r.Key)
                .ToList();
            var id = own.Count > 0
                ? own[0].Key
                : folder.Ids.OrderByDescending(i => i == folder.RowId).ThenBy(i => i)
                    .Where(i => !occupied.Contains(i) && !taken.Contains(i)).Select(i => (Guid?)i).FirstOrDefault() ?? Guid.NewGuid();
            taken.Add(id);
            foreach (var twin in own.Skip(1).Where(r => r.Alive && folder.IsAlive))
            {
                taken.Add(twin.Key);
                gone.Add(new Gone(twin, id, path, Twin: true));
            }
            // A row taken into the history as it stood keeps the version it had.
            var version = folder.Version.SourceNodeId == Last && own.Count > 0 ? Version(own[0].LamportTs, own[0].SourceNodeId)
                : folder.Explicit ? folder.Version : new RowVersion(0, folder.Version.SourceNodeId);
            wanted.Add(new Wanted(folder, id, own.FirstOrDefault(), path, folder.Name, folder.IsAlive, version));
        }
        return (wanted, gone);
    }

    private static async Task RemoveRowAsync(IDbConnection conn, IDbTransaction tx, Gone gone)
    {
        if (gone.Into is { } into)
            await MergeRulesAsync(conn, tx, gone.From.Key, gone.From.Path, into, gone.IntoPath, gone.Twin);
        else
            await KeepRestrictionsAsync(conn, tx, gone.From.Key, gone.From.Path, gone.From.Path);
        await conn.ExecuteAsync(
            "UPDATE tbl_article SET folder_id = @into, tree_path = CASE WHEN status = 'A' THEN @path ELSE tree_path END WHERE folder_id = @id",
            new { into = gone.Into, path = gone.IntoPath, id = gone.From.Id }, tx);
        // A trash row names the folder it was deleted from. Only in a twin is that folder the same one under another row.
        if (gone.Twin)
            await conn.ExecuteAsync(
                "UPDATE tbl_article SET trash_folder_id = @into WHERE status = 'D' AND lower(trash_folder_id) = lower(@id)",
                new { into = gone.Into, id = gone.From.Id }, tx);
        await conn.ExecuteAsync("DELETE FROM tbl_folder WHERE id = @id", new { id = gone.From.Id }, tx);
    }

    /// <summary>
    /// What forbids on a row that goes comes along. Where the two are one folder, an allow stays only where both had it;
    /// its read-only mark is a restriction and stays by path.
    /// </summary>
    private static async Task MergeRulesAsync(IDbConnection conn, IDbTransaction tx, Guid gone, string gonePath, Guid kept,
        string keptPath, bool twins)
    {
        var args = new { gone, kept, path = keptPath, now = DateTime.UtcNow };
        foreach (var (rows, keptRules, subject) in RuleTables)
        {
            if (twins)
            {
                var onOne = $"effect = 'allow' AND {subject} NOT IN (SELECT {subject} FROM {rows} WHERE folder_id = @gone AND effect = 'allow')";
                await conn.ExecuteAsync(
                    $@"INSERT OR IGNORE INTO {keptRules} ({subject}, folder_id, follows_id, folder_path, effect, is_read_only, created_at)
                       SELECT {subject}, @kept, @kept, @path, 'allow', 1, @now FROM {rows}
                       WHERE folder_id = @kept AND is_read_only = 1 AND {onOne}", args, tx);
                await conn.ExecuteAsync($"DELETE FROM {rows} WHERE folder_id = @kept AND {onOne}", args, tx);
            }
            await conn.ExecuteAsync(
                $@"INSERT OR IGNORE INTO {rows} ({subject}, folder_id, effect, created_at, is_read_only)
                   SELECT {subject}, @kept, 'deny', @now, 0 FROM {rows} WHERE folder_id = @gone AND effect = 'deny'", args, tx);
            await conn.ExecuteAsync(
                $@"INSERT OR IGNORE INTO {keptRules} ({subject}, folder_id, follows_id, folder_path, effect, is_read_only, created_at)
                   SELECT {subject}, @gone, @kept, @path, 'allow', 1, @now FROM {rows}
                   WHERE folder_id = @gone AND effect = 'allow' AND is_read_only = 1", args, tx);
        }
        await MoveKeptRulesAsync(conn, tx, gone, gonePath, keptPath);
    }

    /// <summary>The rules kept by path go with the folders. In two steps, deepest first: paths may trade places.</summary>
    private static async Task MoveRulesAsync(IDbConnection conn, IDbTransaction tx, List<Wanted> wanted)
    {
        var moved = wanted.Where(w => w.Row != null && w.Row.Path != w.Path)
            .OrderByDescending(w => w.Row!.Path.Count(c => c == '/')).ToList();
        foreach (var w in moved)
            await MoveStep(w, w.Row!.Path, "\u0001" + w.Row.Id);
        foreach (var w in moved)
            await MoveStep(w, "\u0001" + w.Row!.Id, w.Path);

        async Task MoveStep(Wanted w, string from, string to)
        {
            // What is under a folder that is deleted may be another's by now: only what follows the row itself goes.
            if (w.Row!.Alive && w.Alive)
                await MoveKeptRulesAsync(conn, tx, w.Id, from, to);
            else
                foreach (var (_, kept, _) in RuleTables)
                    await conn.ExecuteAsync($"UPDATE OR REPLACE {kept} SET folder_path = @to WHERE follows_id = @id AND folder_path = @from",
                        new { id = w.Id, from, to }, tx);
        }
    }

    /// <summary>The articles of a folder go where it went, and those of a folder deleted now go to the root.</summary>
    private static async Task MoveContentAsync(IDbConnection conn, IDbTransaction tx, List<Wanted> wanted)
    {
        foreach (var w in wanted.Where(w => w.Row is { Alive: true } && !w.Alive))
            await conn.ExecuteAsync(
                "UPDATE tbl_article SET folder_id = NULL, tree_path = '/' WHERE folder_id = @id AND status = 'A'", new { id = w.Id }, tx);

        foreach (var w in wanted.Where(w => w.Alive && w.Row != null && w.Row.Path != w.Path))
        {
            var args = new { id = w.Id, path = w.Path, old = w.Row!.Path };
            // The 7-day copies of replaced texts name their folder; they follow it like the article does.
            await conn.ExecuteAsync(
                @"UPDATE tbl_conflict_version SET metadata_json = json_set(metadata_json, '$.TreePath', @path)
                   WHERE json_extract(metadata_json, '$.TreePath') = @old
                     AND article_id IN (SELECT id FROM tbl_article WHERE folder_id = @id AND status = 'A')", args, tx);
            await conn.ExecuteAsync("UPDATE tbl_article SET tree_path = @path WHERE folder_id = @id AND status = 'A'", args, tx);
        }
    }

    /// <summary>A mirror whose mount point a folder of the network now has is mounted beside it, as "name (2)".</summary>
    private static List<(StoredRow Row, string To, bool Root)> MirrorMoves(List<StoredRow> mirrors, Dictionary<string, Wanted> live,
        List<StoredRow> overlays)
    {
        var moves = new List<(StoredRow, string, bool)>();
        var used = live.Keys.Concat(overlays.Select(o => o.Path)).Concat(mirrors.Select(m => m.Path)).ToHashSet(StringComparer.Ordinal);
        foreach (var root in MountRoots(mirrors).Where(m => live.ContainsKey(m.Path)).OrderBy(m => m.Path, StringComparer.Ordinal))
        {
            var n = 2;
            while (used.Contains($"{root.Path} ({n})")) n++;
            var to = $"{root.Path} ({n})";
            used.Add(to);
            moves.AddRange(mirrors
                .Where(m => m.RemoteSubscriptionId == root.RemoteSubscriptionId
                            && (m.Path == root.Path || m.Path.StartsWith(root.Path + "/", StringComparison.Ordinal)))
                .Select(m => (m, to + m.Path[root.Path.Length..], m == root)));
        }
        return moves;
    }

    private static IEnumerable<StoredRow> MountRoots(List<StoredRow> mirrors) =>
        mirrors.Where(m => !mirrors.Any(p => p.RemoteSubscriptionId == m.RemoteSubscriptionId
                                             && m.Path.StartsWith(p.Path + "/", StringComparison.Ordinal)));

    private sealed class Restriction
    {
        public object Subject { get; set; } = "";
        public string FolderId { get; set; } = "";
        public string Path { get; set; } = "";
        public string Effect { get; set; } = "";
        public long ReadOnly { get; set; }
    }

    /// <summary>
    /// What forbids at and below the old path of each mirror that moves, by whatever rule: kept by path, or on a row of this
    /// node's own that stands or stood there. With the path the mirror takes it to, and the mirror row it goes with.
    /// </summary>
    private static async Task<List<(string Kept, string Subject, Restriction Rule, string To, Guid Mirror)>> RestrictionsOnAsync(
        IDbConnection conn, IDbTransaction tx, List<(StoredRow Row, string To, bool Root)> moves)
    {
        var found = new List<(string, string, Restriction, string, Guid)>();
        foreach (var (mirror, to, _) in moves.Where(m => m.Root))
        {
            var (lo, hi) = TreePathSql.DescendantRange(mirror.Path);
            foreach (var (rows, kept, subject) in RuleTables)
                foreach (var rule in await conn.QueryAsync<Restriction>(
                             $@"SELECT {subject} AS Subject, folder_id AS FolderId, folder_path AS Path, effect AS Effect, is_read_only AS ReadOnly
                                  FROM {kept}
                                 WHERE (folder_path = @path OR folder_path >= @lo AND folder_path < @hi) AND (effect = 'deny' OR is_read_only = 1)
                                UNION SELECT a.{subject}, a.folder_id, f.path, a.effect, a.is_read_only
                                  FROM {rows} a JOIN tbl_folder f ON f.id = a.folder_id
                                 WHERE (f.path = @path OR f.path >= @lo AND f.path < @hi) AND f.remote_subscription_id IS NULL
                                   AND (a.effect = 'deny' OR a.is_read_only = 1)", new { path = mirror.Path, lo, hi }, tx))
                    found.Add((kept, subject, rule, to + rule.Path[mirror.Path.Length..], mirror.Key));
        }
        return found;
    }

    /// <summary>A copy kept by the new path: a kept rule forbids and grants nothing.</summary>
    private static async Task CloseAsync(IDbConnection conn, IDbTransaction tx,
        List<(string Kept, string Subject, Restriction Rule, string To, Guid Mirror)> closed)
    {
        foreach (var (kept, subject, rule, to, mirror) in closed)
            await conn.ExecuteAsync(
                $@"INSERT OR IGNORE INTO {kept} ({subject}, folder_id, follows_id, folder_path, effect, is_read_only, created_at)
                   VALUES (@who, @folder, @mirror, @to, @effect, @readOnly, @now)",
                new { who = rule.Subject, folder = rule.FolderId, mirror, to, effect = rule.Effect, readOnly = rule.ReadOnly, now = DateTime.UtcNow }, tx);
    }

    private static async Task MoveMirrorsAsync(IDbConnection conn, IDbTransaction tx, List<(StoredRow Row, string To, bool Root)> moves)
    {
        foreach (var (row, to, root) in moves)
        {
            var args = new { id = row.Id, to, name = NameOf(to), parent = ParentOf(to), from = row.Path, subscription = row.RemoteSubscriptionId };
            await conn.ExecuteAsync("UPDATE tbl_folder SET path = @to, name = @name, parent_path = @parent WHERE id = @id", args, tx);
            await conn.ExecuteAsync("UPDATE tbl_article SET tree_path = @to WHERE folder_id = @id AND status = 'A'", args, tx);
            // Only what follows the mirror's own row: a rule kept by the path stays on it, for whatever comes there.
            foreach (var (_, kept, _) in RuleTables)
                await conn.ExecuteAsync($"UPDATE OR REPLACE {kept} SET folder_path = @to WHERE follows_id = @followed AND folder_path = @from",
                    new { followed = row.Key, from = row.Path, to }, tx);
            if (root)
                await conn.ExecuteAsync(
                    "UPDATE tbl_remote_subscription SET mount_path = @to WHERE id = @subscription AND mount_path = @from", args, tx);
        }
    }

    /// <summary>
    /// A mirror does not move with a folder above it. Where its folders are gone, rows of this node stand above it, closed
    /// to whom the folders that left were closed.
    /// </summary>
    private static async Task StandAboveMirrorsAsync(IDbConnection conn, IDbTransaction tx, List<Wanted> wanted,
        List<StoredRow> mirrors, List<(StoredRow Row, string To, bool Root)> moves, List<StoredRow> overlays, DateTime at)
    {
        if (mirrors.Count == 0) return;
        var standing = wanted.Where(w => w.Alive).Select(w => w.Path).Concat(overlays.Select(o => o.Path))
            .Concat(mirrors.Select(m => moves.FirstOrDefault(v => v.Row == m).To ?? m.Path)).ToHashSet(StringComparer.Ordinal);
        foreach (var root in MountRoots(mirrors))
        {
            var mount = moves.FirstOrDefault(v => v.Row == root).To ?? root.Path;
            foreach (var path in PathAndParents(ParentOf(mount) ?? "/").Reverse())
            {
                if (!standing.Add(path)) continue;
                if (wanted.FirstOrDefault(w => w.Row?.Path == path && w.Path != path) is { } left)
                    await KeepRestrictionsAsync(conn, tx, left.Id, left.Path, path);
                var id = Guid.NewGuid();
                await conn.ExecuteAsync(
                    @"INSERT INTO tbl_folder (id, path, name, parent_path, status, lamport_ts, created_at, updated_at, is_system)
                      VALUES (@id, @path, @name, @parent, 'A', 0, @at, @at, @isSystem)",
                    new
                    {
                        id, path, name = NameOf(path), parent = ParentOf(path), at,
                        isSystem = SystemFolders.IsReservedSystemPath(path) ? 1 : 0
                    }, tx);
                await TakeOverRulesOfThePathAsync(conn, tx, id, path);
            }
        }
    }

    private sealed class PlacedArticle
    {
        public string Id { get; set; } = "";
        public string Status { get; set; } = "";
        public string? FolderId { get; set; }
        public string? TrashFolderId { get; set; }
        public string TreePath { get; set; } = "";
    }

    /// <summary>Every live article in the folder of its newest write; every trashed one with the folder its deletion saw.</summary>
    private static async Task PlaceArticlesAsync(IDbConnection conn, IDbTransaction tx, FolderHistory history, List<Wanted> wanted)
    {
        var rowOf = wanted.ToDictionary(w => w.Folder, w => w);
        var articles = await conn.QueryAsync<PlacedArticle>(
            @"SELECT id AS Id, status AS Status, folder_id AS FolderId, trash_folder_id AS TrashFolderId, tree_path AS TreePath
                FROM tbl_article WHERE remote_subscription_id IS NULL", transaction: tx);
        foreach (var article in articles)
        {
            if (!Guid.TryParse(article.Id, out var id)) continue;
            if (article.Status == "A")
            {
                if (!history.HasWrite(id)) continue;
                var row = history.FolderOf(id) is { } folder ? rowOf[folder] : null;
                if (Id(article.FolderId) == row?.Id && article.TreePath == (row?.Path ?? "/")) continue;
                await conn.ExecuteAsync("UPDATE tbl_article SET folder_id = @folder, tree_path = @path WHERE id = @id",
                    new { id = article.Id, folder = row?.Id, path = row?.Path ?? "/" }, tx);
            }
            else
            {
                if (!history.HasTrashPlace(id)) continue;
                var place = history.TrashPlaceOf(id) is { } folder ? rowOf[folder].Id : (Guid?)null;
                if (Id(article.TrashFolderId) == place) continue;
                await conn.ExecuteAsync("UPDATE tbl_article SET trash_folder_id = @place WHERE id = @id",
                    new { id = article.Id, place }, tx);
            }
        }
    }

    /// <summary>The row of a folder of the tree; the root when there is none, or when a live one is asked for and it is deleted.</summary>
    private static async Task<FolderPlace> PlaceOfAsync(IDbConnection conn, IDbTransaction tx, FolderState state, TreeFolder? folder,
        bool live)
    {
        if (folder == null || folder.Parent == null || live && !folder.IsAlive) return FolderPlace.Root;
        // By the path and then by the ids, never the ids in the query: a folder has one for every write that passed it.
        var rows = await conn.QueryAsync<StoredRow>(
            @"SELECT id AS Id, path AS Path, status AS Status FROM tbl_folder
               WHERE path = @path AND remote_subscription_id IS NULL", new { path = folder.Path }, tx);
        var row = rows.Where(r => folder.Ids.Contains(r.Key) || state.History.LearnedOwner(r.Key) == folder)
            .OrderByDescending(r => r.Alive == folder.IsAlive).ThenByDescending(r => r.Key == folder.RowId).ThenBy(r => r.Key)
            .FirstOrDefault();
        return row == null ? FolderPlace.Root : new FolderPlace(row.Key, row.Path);
    }
}
