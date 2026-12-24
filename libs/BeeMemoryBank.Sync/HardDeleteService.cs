using System.Data;
using System.Security.Cryptography;
using System.Text;
using BeeMemoryBank.Core.Interfaces;
using BeeMemoryBank.Core.Models;
using BeeMemoryBank.Core.Services;
using BeeMemoryBank.Storage.Sqlite;
using Dapper;
using Microsoft.Extensions.Logging;

namespace BeeMemoryBank.Sync;

/// <summary>What was previewed is not what would be deleted now; nothing was deleted.</summary>
public sealed class HardDeletePreviewOutdatedException()
    : InvalidOperationException("The folder changed since it was previewed.");

/// <summary>
/// Delete Forever: the purge of an article or of one folder row with what was below it, here and on every node the event
/// reaches. Each purge leaves rows in <c>tbl_hard_delete_audit</c> that keep older writes from bringing it back; their
/// <c>entity_type</c> says what they cover (the constants below).
/// </summary>
public class HardDeleteService(
    DbConnectionFactory factory,
    IEventLogger eventLogger,
    ILamportClock clock,
    INodeIdentityRepository nodeRepo,
    MediaStorageOptions mediaOpts,
    ILogger<HardDeleteService>? logger = null)
{
    /// <summary>One purged article id.</summary>
    public const string ArticleTrace = "article";
    /// <summary>
    /// Named by a folder path: everything under it older than the row is gone. Named by a folder id: the summary row of the
    /// purge of a deleted folder.
    /// </summary>
    public const string FolderTrace = "folder";
    /// <summary>One purged folder row, by id.</summary>
    public const string FolderIdTrace = "folder_id";
    /// <summary>
    /// The path of a purged deleted folder row, at the version of that row: it stands for the deletion the row recorded and
    /// for nothing newer, so a live folder of the same path is not affected.
    /// </summary>
    public const string DeletedFolderPathTrace = "folder_trace";

    public async Task<PagedList<HardDeleteListItem>> ListAsync(int page, int pageSize, string? filter, HardDeleteStatusFilter status, CancellationToken ct)
    {
        pageSize = Math.Clamp(pageSize, 1, 500);
        var offset = (page - 1) * pageSize;

        using var conn = factory.CreateConnection();

        var statusFilter = status switch
        {
            HardDeleteStatusFilter.ActiveOnly => "AND status = 'A'",
            HardDeleteStatusFilter.DeletedOnly => "AND status = 'D'",
            _ => ""
        };

        var hasFilter = !string.IsNullOrWhiteSpace(filter);
        var folderSearch = hasFilter ? "AND (path LIKE @f OR name LIKE @f)" : "";
        var articleSearch = hasFilter ? "AND (tree_path LIKE @f OR title LIKE @f)" : "";
        var f = $"%{filter}%";

        var sql = $@"
            SELECT * FROM (
                SELECT
                    'folder' AS Type,
                    id AS Id,
                    path AS Path,
                    name AS Title,
                    status AS Status,
                    created_at AS CreatedAt,
                    updated_at AS UpdatedAt,
                    0 AS Size
                FROM tbl_folder
                WHERE 1=1 {statusFilter} {folderSearch}

                UNION ALL

                SELECT
                    'article' AS Type,
                    a.id AS Id,
                    a.tree_path AS Path,
                    a.title AS Title,
                    a.status AS Status,
                    a.created_at AS CreatedAt,
                    a.updated_at AS UpdatedAt,
                    COALESCE(bl.size, 0) AS Size
                FROM tbl_article a
                LEFT JOIN tbl_article_body b ON a.id = b.article_id
                LEFT JOIN tbl_blob bl ON bl.hash = b.ciphertext_hash
                WHERE 1=1 {statusFilter} {articleSearch}
            )
            ORDER BY Path ASC, Type ASC
            LIMIT @pageSize OFFSET @offset";

        var countSql = $@"
            SELECT (
                SELECT COUNT(*) FROM tbl_folder WHERE 1=1 {statusFilter} {folderSearch}
            ) + (
                SELECT COUNT(*) FROM tbl_article WHERE 1=1 {statusFilter} {articleSearch}
            )";

        var totalCount = await conn.ExecuteScalarAsync<int>(countSql, new { f });
        // SQLite exposes BLOB types for an empty UNION over the GUID columns. Dapper builds its
        // immutable-record materializer from that schema even when there are no rows, then rejects
        // it before returning the empty sequence. Do not ask it to materialize an empty vault.
        if (totalCount == 0)
            return new PagedList<HardDeleteListItem>([], totalCount, page, pageSize);

        var items = (await conn.QueryAsync<HardDeleteListItem>(sql, new { pageSize, offset, f })).ToList();
        await NoteRestoreFoldersAsync(conn, items);

        return new PagedList<HardDeleteListItem>(items, totalCount, page, pageSize);
    }

    private static async Task NoteRestoreFoldersAsync(System.Data.IDbConnection conn, List<HardDeleteListItem> items)
    {
        var ids = items.Where(i => i is { Type: "article", Status: "D", Id: not null }).Select(i => i.Id!.Value).ToList();
        if (ids.Count == 0) return;
        var folders = (await conn.QueryAsync<(Guid Id, string? Folder)>(
                $"SELECT a.id, {ArticleRepository.TrashFolderPathSql} FROM tbl_article a WHERE a.id IN @ids", new { ids }))
            .ToDictionary(r => r.Id, r => r.Folder);
        for (var i = 0; i < items.Count; i++)
            if (items[i] is { Type: "article", Id: { } id } && folders.TryGetValue(id, out var folder))
                items[i] = items[i] with { RestoreFolder = folder };
    }

    public async Task<HardDeleteResult> DeleteArticleAsync(Guid articleId, int? userId, int? agentId, CancellationToken ct)
    {
        // The purge is irreversible: refused before anything is purged while the new metadata key of a DEK rotation is not
        // published. The rows and the event below are one transaction, so a purge no peer hears of cannot happen.
        using var authoring = await eventLogger.BeginAuthoringAsync();
        var identity = await nodeRepo.GetAsync();
        using var conn = factory.CreateConnection();
        conn.Open();
        using var trans = conn.BeginWriteTransaction();

        var title = await conn.QueryFirstOrDefaultAsync<string>(
            "SELECT title FROM tbl_article WHERE id = @articleId", new { articleId }, trans);
        if (title == null) return new HardDeleteResult(0, 0, 0);

        var mediaIds = await PurgeArticleRowsAsync(conn, trans, articleId);
        var lamportTs = clock.Tick();
        await InsertAuditAsync(conn, trans, new AuditRow(ArticleTrace, articleId.ToString(), title, 1, 0, mediaIds.Count,
            lamportTs, identity?.NodeId, userId, agentId));
        await eventLogger.LogHardDeleteAsync("article", articleId.ToString(), lamportTs, trans);
        trans.Commit();

        eventLogger.SignalSync();
        DeleteMediaFiles(mediaIds);
        return new HardDeleteResult(1, 0, mediaIds.Count);
    }

    /// <summary>
    /// Purges the folder row <paramref name="folderId"/> with what was below it. The row is read here: the caller only says
    /// which row, what status it saw and which <see cref="HardDeletePreview.Token"/> it was shown.
    /// </summary>
    /// <exception cref="KeyNotFoundException">No such folder row.</exception>
    /// <exception cref="HardDeletePreviewOutdatedException">The status or the content is not what was previewed.</exception>
    public async Task<HardDeleteResult> DeleteFolderAsync(Guid folderId, string expectedStatus, string token, int? userId, int? agentId, CancellationToken ct)
    {
        using var authoring = await eventLogger.BeginAuthoringAsync();
        var identity = await nodeRepo.GetAsync();
        using var conn = factory.CreateConnection();
        conn.Open();
        // A write transaction from the start: nothing changes between the comparison with the preview and the deletion.
        using var trans = conn.BeginWriteTransaction();

        var root = await FolderByIdAsync(conn, trans, folderId) ?? throw new KeyNotFoundException("Folder not found.");
        var plan = await PlanAsync(conn, trans, root);
        var seen = await DescribeAsync(conn, trans, root, plan);
        if (root.Status != expectedStatus || seen.Token != token)
            throw new HardDeletePreviewOutdatedException();

        var lamportTs = clock.Tick();
        var live = root.Status == "A";
        // A node that knows only type and identifier purges by the path it is given. A live folder it must purge the same way;
        // for a deleted one it must be given something that is no folder's path, or it would purge the live folder there.
        var identifier = live ? root.Path : root.Id.ToString();

        var mediaIds = await PurgeArticlesAsync(conn, trans, plan.Articles);
        var removed = await RemoveFoldersAsync(conn, trans, plan.Folders, RowVersion.Of(lamportTs, identity?.NodeId));
        await FolderRepository.RecordPurgeAsync(conn, trans, plan.Folders.Select(f => f.Id), RowVersion.Of(lamportTs, identity?.NodeId));
        var articleIds = plan.Articles.Select(a => a.Id).ToList();
        var folderIds = plan.Folders.Select(f => f.Id).ToList();
        var dead = plan.Folders.Where(f => f.Status == "D")
            .Select(f => new HardDeletedFolderVersion(f.Id, f.Path, f.LamportTs, f.SourceNodeId)).ToList();

        await InsertAuditAsync(conn, trans, new AuditRow(FolderTrace, identifier, root.Path, articleIds.Count, removed.Count,
            mediaIds.Count, lamportTs, identity?.NodeId, userId, agentId));
        await InsertFolderTracesAsync(conn, trans, folderIds, dead.Where(d => removed.Any(f => f.Id == d.Id)).ToList(),
            lamportTs, identity?.NodeId, userId, agentId);
        await InsertArticlePurgeAuditRowsAsync(conn, trans, articleIds, [], identity?.NodeId, userId, agentId, lamportTs);
        await eventLogger.LogHardDeleteAsync("folder", identifier, lamportTs, trans,
            new HardDeleteScope(root.Path, root.Status, folderIds, articleIds, dead));
        trans.Commit();

        eventLogger.SignalSync();
        FolderAccessService.InvalidateAll();
        DeleteMediaFiles(mediaIds);
        return new HardDeleteResult(articleIds.Count, removed.Count, mediaIds.Count);
    }

    /// <summary>What <see cref="DeleteFolderAsync"/> of this row would take now; null when there is no such row.</summary>
    public async Task<HardDeletePreview?> PreviewFolderAsync(Guid folderId, CancellationToken ct)
    {
        using var conn = factory.CreateConnection();
        conn.Open();
        using var trans = conn.BeginWriteTransaction();

        var root = await FolderByIdAsync(conn, trans, folderId);
        if (root == null) return null;
        return await DescribeAsync(conn, trans, root, await PlanAsync(conn, trans, root));
    }

    public async Task ApplyRemoteAsync(HardDeleteEventPayload payload, long lamportTs, Guid? sourceNodeId, CancellationToken ct)
    {
        var purge = RowVersion.Of(lamportTs, sourceNodeId);
        if (payload.EntityType == "article")
        {
            if (Guid.TryParse(payload.EntityIdentifier, out var articleId))
                await ApplyArticlePurgeAsync(articleId, purge, sourceNodeId);
        }
        else if (payload.EntityType == "folder")
        {
            await ApplyFolderPurgeAsync(payload, purge, sourceNodeId);
        }
        FolderAccessService.InvalidateAll();
    }

    private async Task ApplyArticlePurgeAsync(Guid articleId, RowVersion purge, Guid? sourceNodeId)
    {
        using var _ = await ArticleWriteLock.AcquireAsync(articleId);
        using var conn = factory.CreateConnection();
        conn.Open();
        using var trans = conn.BeginWriteTransaction();
        if (await IsAppliedAsync(conn, trans, ArticleTrace, articleId.ToString(), purge.LamportTs, sourceNodeId)) return;

        var article = await ArticleByIdAsync(conn, trans, articleId);
        var spared = article != null && IsNewer(purge, article.LamportTs, article.SourceNodeId);
        var mediaIds = spared
            ? await RemoveOlderPartsAsync(conn, trans, articleId, purge)
            : await PurgeArticleRowsAsync(conn, trans, articleId, purge);
        // Written whether or not the article is here or survives: its create may still be on the way, and every node has to
        // turn away the same older writes.
        await InsertAuditAsync(conn, trans, new AuditRow(ArticleTrace, articleId.ToString(), article?.Title, spared ? 0 : 1, 0,
            mediaIds.Count, purge.LamportTs, sourceNodeId));
        trans.Commit();
        DeleteMediaFiles(mediaIds);
    }

    /// <summary>
    /// Whether this purge was applied already: its changes and this audit row were committed together, so only the event's
    /// own record can be missing. Applying it again would read a state the first application changed.
    /// </summary>
    private static async Task<bool> IsAppliedAsync(IDbConnection conn, IDbTransaction trans, string entityType, string identifier,
        long lamportTs, Guid? nodeId) =>
        await conn.ExecuteScalarAsync<int>(
            @"SELECT COUNT(*) FROM tbl_hard_delete_audit
              WHERE entity_type = @entityType AND entity_identifier = @identifier AND lamport_ts = @lamportTs AND source_node_id IS @nodeId",
            new { entityType, identifier, lamportTs, nodeId }, trans) > 0;

    private async Task ApplyFolderPurgeAsync(HardDeleteEventPayload payload, RowVersion purge, Guid? sourceNodeId)
    {
        var path = payload.FolderPath ?? payload.EntityIdentifier;
        if (!path.StartsWith('/')) return;
        var listedFolders = (payload.FolderIds ?? []).ToHashSet();
        var listedArticles = (payload.ArticleIds ?? []).ToHashSet();
        var deletedRow = payload.FolderStatus == "D";

        using var conn = factory.CreateConnection();
        conn.Open();
        using var trans = conn.BeginWriteTransaction();

        if (await IsAppliedAsync(conn, trans, FolderTrace, payload.EntityIdentifier, purge.LamportTs, sourceNodeId)) return;

        var rows = await SubtreeFoldersAsync(conn, trans, path);
        var dead = payload.DeadFolders ?? [];
        bool Older(FolderRow r) => !IsNewer(purge, r.LamportTs, r.SourceNodeId);
        // The event names a row by its id, and a deleted one by the version of its deletion too: a node that has the row under
        // an id of its own knows it by that, which it shares with the purging node.
        bool IsNamed(FolderRow r) => listedFolders.Contains(r.Id)
            || dead.Any(d => d.Path == r.Path && d.LamportTs == r.LamportTs && d.SourceNodeId == r.SourceNodeId);

        List<FolderRow> folders;
        if (deletedRow)
        {
            // Only deleted rows: a live folder of this path is another folder.
            folders = rows.Where(r => r.Status == "D" && IsNamed(r)).ToList();
        }
        else if (payload.FolderStatus == "A")
        {
            // Of the deleted rows only those the event names. Which of them belong to this life of the path is told by the
            // times of deletions, and every node has its own: only the purging node decides, and it shows what it decided.
            folders = rows.Where(r => (r.Status == "A" || IsNamed(r)) && Older(r)).ToList();
        }
        else
        {
            // The path and nothing else: whatever is under it and older than the event.
            folders = rows.Where(Older).ToList();
        }

        var candidates = new Dictionary<Guid, ArticleRow>();
        // A deleted row's live articles left it at its deletion, and of its trash the event's list says what goes: nothing turns
        // away a late write of an article the purging node never heard of, so taking one here would leave the nodes different.
        if (!deletedRow)
        {
            foreach (var article in await ArticlesUnderAsync(conn, trans, path))
                candidates[article.Id] = article;
            foreach (var folder in folders)
                foreach (var article in await ArticlesOfFolderAsync(conn, trans, folder.Id))
                    candidates[article.Id] = article;
            // An event that names no folders says nothing of the trash of the deleted ones: that stays.
            if (payload.FolderStatus == "A")
                foreach (var article in await TrashedArticlesOfAsync(conn, trans, folders.Where(f => f.Status == "D")))
                    candidates[article.Id] = article;
        }
        foreach (var id in listedArticles)
            if (await ArticleByIdAsync(conn, trans, id) is { } article)
                candidates[id] = article;

        // Spared: a newer article, and one the purging node did not name that sits in a live folder row newer than the purge
        // (a folder renamed or created onto the path since: its articles keep their old versions and were never in there).
        var since = rows.Where(r => r.Status == "A" && !listedFolders.Contains(r.Id) && !Older(r)).Select(r => r.Id).ToHashSet();
        var named = folders.Select(f => f.Id).ToList();
        var spared = candidates.Values
            .Where(a => IsNewer(purge, a.LamportTs, a.SourceNodeId)
                || (!listedArticles.Contains(a.Id) && a.FolderId is { } folderId && since.Contains(folderId)))
            .Select(a => a.Id).ToHashSet();
        var purged = candidates.Values.Where(a => !spared.Contains(a.Id)).ToList();
        var mediaIds = await PurgeArticlesAsync(conn, trans, purged, purge);
        foreach (var id in listedArticles.Where(spared.Contains))
            mediaIds.AddRange(await RemoveOlderPartsAsync(conn, trans, id, purge));
        // Named and not here: uploads may be waiting for them.
        foreach (var id in listedArticles.Where(id => !candidates.ContainsKey(id)))
            mediaIds.AddRange(await PurgeArticleRowsAsync(conn, trans, id, purge));

        // A live folder stays while something that survived the purge is in it or below it.
        var kept = rows.Where(r => r.Status == "A" && folders.All(f => f.Id != r.Id)).Select(r => r.Path)
            .Concat((await ArticlesUnderAsync(conn, trans, path)).Where(a => a.Status == "A").Select(a => a.TreePath))
            .ToList();
        folders = folders.Where(f => f.Status != "A" || !kept.Any(k => IsSameOrUnder(k, f.Path))).ToList();

        var removed = await RemoveFoldersAsync(conn, trans, folders, purge);
        await FolderRepository.RecordPurgeAsync(conn, trans, folders.Select(f => f.Id), purge);

        await InsertAuditAsync(conn, trans, new AuditRow(FolderTrace, payload.EntityIdentifier, path, purged.Count, removed.Count,
            mediaIds.Count, purge.LamportTs, sourceNodeId));
        // Every row the purge was about, one that stays for what is in it too: the trace must not depend on whether the newer
        // content had arrived before the purge. A deleted row's path is traced at the version the purging node gave it, and
        // only where no such row is left here to speak for itself.
        var here = (await SubtreeFoldersAsync(conn, trans, path)).Select(r => r.Id).ToHashSet();
        await InsertFolderTracesAsync(conn, trans, listedFolders.Union(named).ToList(),
            dead.Where(d => !here.Contains(d.Id)).ToList(), purge.LamportTs, sourceNodeId, null, null);
        // Every listed article, the absent ones too (their create may still be on the way) and the spared ones (older writes
        // of theirs are turned away on every node alike), and what this node purged besides.
        var traced = listedArticles.Union(purged.Select(a => a.Id)).ToList();
        await InsertArticlePurgeAuditRowsAsync(conn, trans, traced, spared, sourceNodeId, null, null, purge.LamportTs);
        trans.Commit();
        DeleteMediaFiles(mediaIds);
    }

    // ── What a purge takes ──────────────────────────────────────────────────────

    private sealed class FolderRow
    {
        public Guid Id { get; set; }
        public string Path { get; set; } = "";
        public string Name { get; set; } = "";
        public string Status { get; set; } = "";
        public long LamportTs { get; set; }
        public Guid? SourceNodeId { get; set; }
        public DateTime? DeletedAt { get; set; }
    }

    private sealed class ArticleRow
    {
        public Guid Id { get; set; }
        public string Title { get; set; } = "";
        public string TreePath { get; set; } = "";
        public Guid? FolderId { get; set; }
        public string Status { get; set; } = "";
        public long LamportTs { get; set; }
        public Guid? SourceNodeId { get; set; }
    }

    private sealed record PurgePlan(List<FolderRow> Folders, List<ArticleRow> Articles);

    private const string FolderColumns =
        "id AS Id, path AS Path, name AS Name, status AS Status, lamport_ts AS LamportTs, source_node_id AS SourceNodeId, deleted_at AS DeletedAt";

    private const string ArticleColumns =
        "id AS Id, title AS Title, tree_path AS TreePath, folder_id AS FolderId, status AS Status, lamport_ts AS LamportTs, source_node_id AS SourceNodeId";

    private static Task<FolderRow?> FolderByIdAsync(IDbConnection conn, IDbTransaction trans, Guid id) =>
        conn.QueryFirstOrDefaultAsync<FolderRow?>($"SELECT {FolderColumns} FROM tbl_folder WHERE id = @id", new { id }, trans);

    private static async Task<List<FolderRow>> SubtreeFoldersAsync(IDbConnection conn, IDbTransaction trans, string path)
    {
        // Exact BINARY subtree (see TreePathSql): no LIKE, so neither a "_" in a folder name nor a
        // case-variant sibling ("/work" next to "/Work") can pull unrelated rows into a purge that
        // physically removes them, with nothing to restore from.
        var (lo, hi) = TreePathSql.DescendantRange(path);
        return (await conn.QueryAsync<FolderRow>(
            $"SELECT {FolderColumns} FROM tbl_folder WHERE path = @path OR (path >= @lo AND path < @hi)",
            new { path, lo, hi }, trans)).ToList();
    }

    private static async Task<List<ArticleRow>> ArticlesUnderAsync(IDbConnection conn, IDbTransaction trans, string path)
    {
        var (lo, hi) = TreePathSql.DescendantRange(path);
        return (await conn.QueryAsync<ArticleRow>(
            // A trashed article goes with the folder it was deleted from, wherever that stands now. That of a deleted folder
            // is taken by the caller, for the rows it takes; one whose folder is unknown is in no folder, and stays.
            $@"SELECT {ArticleColumns} FROM tbl_article WHERE (status = 'A' AND (tree_path = @path OR (tree_path >= @lo AND tree_path < @hi)))
               OR (status = 'D' AND lower(trash_folder_id) IN
                    (SELECT lower(id) FROM tbl_folder WHERE status = 'A' AND (path = @path OR (path >= @lo AND path < @hi))))",
            new { path, lo, hi }, trans)).ToList();
    }

    private static async Task<List<ArticleRow>> ArticlesOfFolderAsync(IDbConnection conn, IDbTransaction trans, Guid folderId) =>
        (await conn.QueryAsync<ArticleRow>($"SELECT {ArticleColumns} FROM tbl_article WHERE folder_id = @folderId",
            new { folderId }, trans)).ToList();

    private static Task<ArticleRow?> ArticleByIdAsync(IDbConnection conn, IDbTransaction trans, Guid id) =>
        conn.QueryFirstOrDefaultAsync<ArticleRow?>($"SELECT {ArticleColumns} FROM tbl_article WHERE id = @id", new { id }, trans);

    // Folder rows name no parent row, only a path, so what was below a row is told apart by time: the deleted rows of one
    // path cut what is below it into lifetimes at the moments they were deleted.

    /// <summary>The live folder at <paramref name="path"/> with what belongs to it, not to an earlier deleted folder there.</summary>
    private static IEnumerable<FolderRow> LiveSubtree(List<FolderRow> rows, string path, IReadOnlySet<Guid> listed)
    {
        var earlier = rows.Where(r => r.Path == path && r.Status == "D" && !listed.Contains(r.Id)).Max(r => r.DeletedAt);
        return rows.Where(r => listed.Contains(r.Id) || r.Status == "A"
            || (r.Path != path && (earlier == null || r.DeletedAt == null || r.DeletedAt > earlier)));
    }

    /// <summary>The deleted folder <paramref name="root"/> with what was deleted below it in its own lifetime; no live row.</summary>
    private static IEnumerable<FolderRow> DeletedSubtree(List<FolderRow> rows, FolderRow root)
    {
        var twins = rows.Where(r => r.Path == root.Path && r.Id != root.Id).ToList();
        var previous = twins.Where(t => t.Status == "D" && t.DeletedAt < root.DeletedAt).Max(t => t.DeletedAt);
        var followed = twins.Any(t => t.Status == "A" || t.DeletedAt > root.DeletedAt);
        return rows.Where(r => r.Id == root.Id || (r.Path != root.Path && r.Status == "D"
            && (previous == null || r.DeletedAt > previous) && (!followed || r.DeletedAt <= root.DeletedAt)));
    }

    private async Task<PurgePlan> PlanAsync(IDbConnection conn, IDbTransaction trans, FolderRow root)
    {
        var rows = await SubtreeFoldersAsync(conn, trans, root.Path);
        if (root.Status == "A")
        {
            var folders = LiveSubtree(rows, root.Path, new HashSet<Guid>()).ToList();
            var articles = await ArticlesUnderAsync(conn, trans, root.Path);
            articles.AddRange(await TrashedArticlesOfAsync(conn, trans, folders.Where(f => f.Status == "D")));
            return new PurgePlan(folders, articles);
        }

        // A deleted folder's articles were moved to the root when it was deleted; only trashed ones can still name it.
        var deleted = DeletedSubtree(rows, root).ToList();
        return new PurgePlan(deleted, await TrashedArticlesOfAsync(conn, trans, deleted));
    }

    /// <summary>The trashed articles deleted from these folders: a trash row names its folder in <c>trash_folder_id</c>, not in <c>folder_id</c>.</summary>
    private static async Task<List<ArticleRow>> TrashedArticlesOfAsync(IDbConnection conn, IDbTransaction trans, IEnumerable<FolderRow> folders) =>
        (await conn.QueryAsync<ArticleRow>($"SELECT {ArticleColumns} FROM tbl_article WHERE status = 'D' AND lower(trash_folder_id) IN @ids",
            new { ids = folders.Select(f => f.Id.ToString("D")).ToList() }, trans)).ToList();

    private static bool IsNewer(RowVersion purge, long lamportTs, Guid? sourceNodeId) =>
        ConflictResolver.IncomingWins(purge, RowVersion.Of(lamportTs, sourceNodeId));

    private static bool IsSameOrUnder(string path, string ancestor) =>
        path == ancestor || path.StartsWith(ancestor + "/", StringComparison.Ordinal);

    // ── Folder rules ────────────────────────────────────────────────────────────

    private static readonly (string Table, string Kept, string Subject)[] RuleTables =
    [
        ("tbl_folder_acl_entry", "tbl_folder_acl_path", "user_id"),
        ("tbl_role_folder_acl_entry", "tbl_role_folder_acl_path", "role_name"),
    ];

    private const string Restricting = "(effect = 'deny' OR is_read_only = 1)";

    private static Task<Guid?> LiveFolderElsewhereAsync(IDbConnection conn, IDbTransaction trans, string path, IReadOnlyCollection<Guid> purged) =>
        conn.QueryFirstOrDefaultAsync<Guid?>(
            "SELECT id FROM tbl_folder WHERE path = @path AND status = 'A' AND id NOT IN @purged", new { path, purged }, trans);

    /// <summary>
    /// Removes the rows. A deny or read-only rule is never lost: a deny moves to the live folder that has the path, a read-only mark is put on the
    /// allow that live folder already has, and what has no live folder to go to (or no allow there) is kept by the path itself
    /// (<c>tbl_folder_acl_path</c>), where it forbids and grants nothing. An allow is not carried over. A row stays only while articles still name
    /// it. Returns the rows that are really gone.
    /// </summary>
    private static async Task<List<FolderRow>> RemoveFoldersAsync(IDbConnection conn, IDbTransaction trans,
        IReadOnlyCollection<FolderRow> folders, RowVersion purge)
    {
        var purged = folders.Select(f => f.Id).ToList();
        var removed = new List<FolderRow>();
        foreach (var folder in folders.OrderByDescending(f => f.Path.Length))
        {
            var id = folder.Id;
            var target = await LiveFolderElsewhereAsync(conn, trans, folder.Path, purged);
            var keep = false;
            var args = new { id, live = target, path = folder.Path };
            foreach (var (table, kept, subject) in RuleTables)
            {
                if (target is not null)
                {
                    await conn.ExecuteAsync(
                        $@"INSERT INTO {table} ({subject}, folder_id, effect, created_at, is_read_only)
                           SELECT {subject}, @live, effect, created_at, is_read_only FROM {table} WHERE folder_id = @id AND effect = 'deny'
                           ON CONFLICT({subject}, folder_id, effect) DO NOTHING", args, trans);
                    await conn.ExecuteAsync(
                        $@"UPDATE {table} SET is_read_only = 1 WHERE folder_id = @live AND effect = 'allow'
                              AND {subject} IN (SELECT {subject} FROM {table} WHERE folder_id = @id AND effect = 'allow' AND is_read_only = 1)", args, trans);
                    await conn.ExecuteAsync(
                        $@"INSERT OR IGNORE INTO {kept} ({subject}, folder_id, folder_path, effect, is_read_only, created_at)
                           SELECT a.{subject}, @id, @path, 'allow', 1, a.created_at FROM {table} a
                            WHERE a.folder_id = @id AND a.effect = 'allow' AND a.is_read_only = 1
                              AND NOT EXISTS (SELECT 1 FROM {table} b WHERE b.folder_id = @live AND b.effect = 'allow' AND b.{subject} = a.{subject})",
                        args, trans);
                }
                else
                {
                    await conn.ExecuteAsync(
                        $@"INSERT OR IGNORE INTO {kept} ({subject}, folder_id, folder_path, effect, is_read_only, created_at)
                           SELECT {subject}, folder_id, @path, effect, is_read_only, created_at FROM {table}
                            WHERE folder_id = @id AND {Restricting}", args, trans);
                }
                await conn.ExecuteAsync($"DELETE FROM {table} WHERE folder_id = @id", args, trans);
            }

            if (target is not null)
                await conn.ExecuteAsync("UPDATE tbl_article SET folder_id = @live WHERE folder_id = @id", args, trans);
            else
                keep = await conn.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM tbl_article WHERE folder_id = @id", new { id }, trans) > 0;

            if (!keep)
            {
                await conn.ExecuteAsync("DELETE FROM tbl_folder WHERE id = @id", new { id }, trans);
                removed.Add(folder);
            }
            else if (folder.Status == "A")
            {
                var now = DateTime.UtcNow;
                await conn.ExecuteAsync(
                    @"UPDATE tbl_folder SET status = 'D', deleted_at = @now, updated_at = @now, lamport_ts = @lamportTs,
                             source_node_id = @node, cascade_delete_op_id = NULL WHERE id = @id",
                    new { id, now, lamportTs = purge.LamportTs, node = purge.SourceNodeId }, trans);
            }
        }
        return removed;
    }

    private sealed class RuleRow
    {
        public string SubjectKind { get; set; } = "";
        public string SubjectName { get; set; } = "";
        public string Effect { get; set; } = "";
        public bool IsReadOnly { get; set; }
        public bool OnTarget { get; set; }
    }

    private async Task<HardDeletePreview> DescribeAsync(IDbConnection conn, IDbTransaction trans, FolderRow root, PurgePlan plan)
    {
        var purged = plan.Folders.Select(f => f.Id).ToList();
        var rules = new List<HardDeleteRule>();
        var seen = new List<string> { $"root|{root.Id}|{root.Status}" };

        var keptCount = 0;
        foreach (var folder in plan.Folders)
        {
            var target = await LiveFolderElsewhereAsync(conn, trans, folder.Path, purged);
            var stays = false;
            if (target == null)
            {
                // The same rule RemoveFoldersAsync applies, before the articles are gone.
                var references = await conn.ExecuteScalarAsync<int>(
                    "SELECT COUNT(*) FROM tbl_article WHERE folder_id = @id", new { id = folder.Id }, trans);
                stays = references > plan.Articles.Count(a => a.FolderId == folder.Id);
            }
            if (stays) keptCount++;
            seen.Add($"folder|{folder.Id}|{folder.Path}|{folder.Status}|{folder.LamportTs}|{folder.SourceNodeId}|{target}|{stays}");

            var entries = await conn.QueryAsync<RuleRow>(
                @"SELECT 'user' AS SubjectKind, u.username AS SubjectName, e.effect AS Effect, e.is_read_only AS IsReadOnly,
                         EXISTS(SELECT 1 FROM tbl_folder_acl_entry t WHERE t.user_id = e.user_id AND t.folder_id = @target AND t.effect = 'allow') AS OnTarget
                  FROM tbl_folder_acl_entry e JOIN tbl_user u ON u.id = e.user_id WHERE e.folder_id = @id
                  UNION ALL
                  SELECT 'role', e.role_name, e.effect, e.is_read_only,
                         EXISTS(SELECT 1 FROM tbl_role_folder_acl_entry t WHERE t.role_name = e.role_name AND t.folder_id = @target AND t.effect = 'allow')
                    FROM tbl_role_folder_acl_entry e WHERE e.folder_id = @id",
                new { id = folder.Id, target }, trans);
            foreach (var entry in entries)
            {
                var rule = entry.Effect == "deny" ? "deny" : entry.IsReadOnly ? "read-only" : "allow";
                // A read-only mark moves only onto an allow that the live folder already has for the same person: moved anywhere else it would
                // grant what it only limited.
                var outcome = rule == "allow" ? "removed"
                    : target != null && (rule == "deny" || entry.OnTarget) ? "moved"
                    : "kept";
                rules.Add(new HardDeleteRule(entry.SubjectKind, entry.SubjectName, folder.Path, rule, outcome));
                seen.Add($"rule|{entry.SubjectKind}|{entry.SubjectName}|{folder.Id}|{rule}|{outcome}");
            }
        }

        var mediaCount = 0;
        foreach (var article in plan.Articles)
        {
            seen.Add($"article|{article.Id}|{article.Status}|{article.TreePath}|{article.LamportTs}|{article.SourceNodeId}");
            var parts = (await conn.QueryAsync<string>(
                @"SELECT 'media|' || id FROM tbl_media WHERE article_id = @id
                  UNION ALL SELECT 'comment|' || id FROM tbl_comment WHERE article_id = @id",
                new { id = article.Id }, trans)).ToList();
            mediaCount += parts.Count(part => part.StartsWith("media|", StringComparison.Ordinal));
            seen.AddRange(parts);
        }

        seen.Sort(StringComparer.Ordinal);
        var token = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join('\n', seen))));
        var liveFolderAtPath = root.Status == "D" && await LiveFolderElsewhereAsync(conn, trans, root.Path, purged) != null;

        return new HardDeletePreview(root.Id, root.Path, root.Status,
            plan.Articles.Count, plan.Articles.Count(a => a.Status == "A"), plan.Folders.Count - keptCount, keptCount, mediaCount,
            liveFolderAtPath,
            rules.Distinct().OrderBy(r => r.Path, StringComparer.Ordinal).ThenBy(r => r.SubjectKind, StringComparer.Ordinal)
                .ThenBy(r => r.SubjectName, StringComparer.Ordinal).ToList(),
            token);
    }

    // ── Rows ────────────────────────────────────────────────────────────────────

    private static async Task<List<Guid>> PurgeArticlesAsync(IDbConnection conn, IDbTransaction trans, IEnumerable<ArticleRow> articles,
        RowVersion? purge = null)
    {
        var mediaIds = new List<Guid>();
        foreach (var article in articles)
            mediaIds.AddRange(await PurgeArticleRowsAsync(conn, trans, article.Id, purge));
        return mediaIds;
    }

    private sealed class VersionedRow
    {
        public string Id { get; set; } = "";
        public long LamportTs { get; set; }
        public Guid? SourceNodeId { get; set; }
    }

    /// <summary>
    /// What a purge takes of an article that survives it, being newer: the attachments and saved losing texts that are not
    /// newer than the purge, as a node where the purge came first no longer has them. Returns the attachment ids.
    /// </summary>
    private static async Task<List<Guid>> RemoveOlderPartsAsync(IDbConnection conn, IDbTransaction trans, Guid articleId, RowVersion purge)
    {
        var mediaIds = new List<Guid>();
        foreach (var table in new[] { "tbl_media", "tbl_conflict_version" })
        {
            var rows = await conn.QueryAsync<VersionedRow>(
                $"SELECT id AS Id, lamport_ts AS LamportTs, source_node_id AS SourceNodeId FROM {table} WHERE article_id = @articleId",
                new { articleId }, trans);
            foreach (var row in rows.Where(r => !IsNewer(purge, r.LamportTs, r.SourceNodeId)).ToList())
            {
                await conn.ExecuteAsync($"DELETE FROM {table} WHERE id = @Id", new { row.Id }, trans);
                if (table == "tbl_media") mediaIds.Add(Guid.Parse(row.Id));
            }
        }
        return mediaIds;
    }

    // Deletes all per-article rows (versions, tags, comments, conflicts, body, tombstone, media, article); the article
    // need not be here. Returns the ids of the media removed, so the caller can remove the .enc files post-commit.
    // An upload newer than the purge of a received event is not part of what was purged: it is set aside for a newer write
    // of the article, or for the orphan cleanup.
    private static async Task<List<Guid>> PurgeArticleRowsAsync(IDbConnection conn, IDbTransaction trans, Guid articleId,
        RowVersion? purge = null)
    {
        var aside = Media.AwaitingByCreate(articleId);
        var media = (await conn.QueryAsync<VersionedRow>(
            @"SELECT id AS Id, lamport_ts AS LamportTs, source_node_id AS SourceNodeId FROM tbl_media
              WHERE article_id = @articleId OR (article_id IS NULL AND uploaded_by IN (@aside, @byLink))",
            new { articleId, aside, byLink = Media.AwaitingByLink(articleId) }, trans)).ToList();
        var newer = media.Where(m => purge is { } p && IsNewer(p, m.LamportTs, m.SourceNodeId)).Select(m => m.Id).ToHashSet();
        foreach (var id in newer)
            await conn.ExecuteAsync(
                "UPDATE tbl_media SET article_id = NULL, uploaded_by = @aside, created_at = @now, received_at = @now WHERE id = @id AND article_id IS NOT NULL",
                new { id, aside, now = DateTime.UtcNow }, trans);
        var mediaIds = media.Where(m => !newer.Contains(m.Id)).Select(m => Guid.Parse(m.Id)).ToList();

        await conn.ExecuteAsync("DELETE FROM tbl_article_version WHERE article_id = @articleId", new { articleId }, trans);
        await conn.ExecuteAsync("DELETE FROM tbl_article_concept_tag WHERE article_id = @articleId", new { articleId }, trans);
        await conn.ExecuteAsync("DELETE FROM tbl_comment WHERE article_id = @articleId", new { articleId }, trans);
        await conn.ExecuteAsync("DELETE FROM tbl_conflict_version WHERE article_id = @articleId", new { articleId }, trans);
        await conn.ExecuteAsync("DELETE FROM tbl_article_body WHERE article_id = @articleId", new { articleId }, trans);
        await conn.ExecuteAsync("DELETE FROM tbl_tombstone WHERE article_id = @articleId", new { articleId }, trans);
        foreach (var id in mediaIds)
            await conn.ExecuteAsync("DELETE FROM tbl_media WHERE id = @id", new { id }, trans);
        await conn.ExecuteAsync("DELETE FROM tbl_article WHERE id = @articleId", new { articleId }, trans);
        await FolderRepository.ForgetArticleAsync(conn, trans, articleId);

        return mediaIds;
    }

    private sealed record AuditRow(string EntityType, string EntityIdentifier, string? EntityTitle, int DeletedArticles,
        int DeletedFolders, int DeletedMedia, long LamportTs, Guid? SourceNodeId, int? UserId = null, int? AgentId = null)
    {
        public DateTime OccurredAt { get; } = DateTime.UtcNow;
    }

    private static Task InsertAuditAsync(IDbConnection conn, IDbTransaction trans, params IEnumerable<AuditRow> rows) =>
        conn.ExecuteAsync(@"
            INSERT INTO tbl_hard_delete_audit
            (occurred_at, user_id, agent_id, source_node_id, entity_type, entity_identifier, entity_title, deleted_articles, deleted_folders, deleted_media, lamport_ts)
            VALUES (@OccurredAt, @UserId, @AgentId, @SourceNodeId, @EntityType, @EntityIdentifier, @EntityTitle, @DeletedArticles, @DeletedFolders, @DeletedMedia, @LamportTs)",
            rows.ToList(), trans);

    /// <summary>A row per purged folder id, and for a purged deleted folder a row per path at that row's own version.</summary>
    private static async Task InsertFolderTracesAsync(IDbConnection conn, IDbTransaction trans, IReadOnlyCollection<Guid> folderIds,
        IReadOnlyCollection<HardDeletedFolderVersion> dead, long lamportTs, Guid? nodeId, int? userId, int? agentId)
    {
        if (folderIds.Count > 0)
            await InsertAuditAsync(conn, trans, folderIds.Select(id =>
                new AuditRow(FolderIdTrace, id.ToString(), null, 0, 1, 0, lamportTs, nodeId, userId, agentId)));
        if (dead.Count > 0)
            await InsertAuditAsync(conn, trans, dead.Select(f =>
                new AuditRow(DeletedFolderPathTrace, f.Path, null, 0, 1, 0, f.LamportTs, f.SourceNodeId, userId, agentId)));
    }

    /// <summary>
    /// One row per purged article id, beside the row of the folder purge: an article event's entity id is the article's own
    /// id (<see cref="EventEntityId.Derive"/>), never a folder path, so without it a peer's queued edit of a purged article
    /// would pass the gate and recreate the article.
    /// </summary>
    private static Task InsertArticlePurgeAuditRowsAsync(
        IDbConnection conn, IDbTransaction trans, IReadOnlyCollection<Guid> articleIds, IReadOnlyCollection<Guid> spared,
        Guid? nodeId, int? userId, int? agentId, long lamportTs)
    {
        if (articleIds.Count == 0) return Task.CompletedTask;
        return InsertAuditAsync(conn, trans, articleIds.Select(id =>
            new AuditRow(ArticleTrace, id.ToString(), null, spared.Contains(id) ? 0 : 1, 0, 0, lamportTs, nodeId, userId, agentId)));
    }

    private void DeleteMediaFiles(List<Guid> mediaIds)
    {
        foreach (var mid in mediaIds)
        {
            var path = Path.Combine(mediaOpts.MediaDir, $"{mid}.enc");
            try
            {
                if (File.Exists(path)) File.Delete(path);
            }
            catch (Exception ex)
            {
                logger?.LogWarning(ex, "Failed to delete media file {Path}", path);
            }
        }
    }

    public async Task<PagedList<HardDeleteAuditEntry>> ListAuditAsync(int page, int pageSize)
    {
        pageSize = Math.Clamp(pageSize, 1, 500);
        var offset = (page - 1) * pageSize;

        using var conn = factory.CreateConnection();
        var items = (await conn.QueryAsync<HardDeleteAuditEntry>(
            @"SELECT
                id AS Id,
                occurred_at AS OccurredAt,
                user_id AS UserId,
                agent_id AS AgentId,
                source_node_id AS SourceNodeId,
                entity_type AS EntityType,
                entity_identifier AS EntityIdentifier,
                entity_title AS EntityTitle,
                deleted_articles AS DeletedArticles,
                deleted_folders AS DeletedFolders,
                deleted_media AS DeletedMedia
              FROM tbl_hard_delete_audit WHERE entity_type NOT IN (@FolderIdTrace, @DeletedFolderPathTrace)
              ORDER BY id DESC LIMIT @pageSize OFFSET @offset",
            new { pageSize, offset, FolderIdTrace, DeletedFolderPathTrace })).ToList();

        var totalCount = await conn.ExecuteScalarAsync<int>(
            "SELECT COUNT(*) FROM tbl_hard_delete_audit WHERE entity_type NOT IN (@FolderIdTrace, @DeletedFolderPathTrace)",
            new { FolderIdTrace, DeletedFolderPathTrace });

        return new PagedList<HardDeleteAuditEntry>(items, totalCount, page, pageSize);
    }
}
