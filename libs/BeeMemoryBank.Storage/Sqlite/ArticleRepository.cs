using System.Data;
using BeeMemoryBank.Core.Interfaces;
using BeeMemoryBank.Core.Models;
using BeeMemoryBank.Core.Services;
using Dapper;
using System.Diagnostics;

namespace BeeMemoryBank.Storage.Sqlite;

public partial class ArticleRepository(
    DbConnectionFactory factory,
    CallerScopeHolder scopeHolder,
    EmbeddingVectorCache? vectorCache = null,
    SearchMetrics? searchMetrics = null,
    ChunkEmbeddingVectorCache? chunkCache = null) : BaseRepository(factory), IArticleRepository
{
    private readonly CallerScopeHolder _holder = scopeHolder;

    // Optional search-metrics recorder (DI injects the process-wide singleton; direct `new`
    // callers -- tests -- get null and recording is a no-op). Records only timings + coarse result
    // counts for semantic search; the query projection vector is never handed to it.
    private readonly SearchMetrics? _searchMetrics = searchMetrics;

    // Embedding vector cache. DI injects the shared singleton; direct `new` callers (tests)
    // get a per-instance cache when they omit the argument. The cache is the only state this
    // otherwise-stateless, scoped repository carries, and it is process-wide by design so an
    // embedding write in one scope invalidates the cache every other scope's next search sees.
    private readonly EmbeddingVectorCache _vectorCache = vectorCache ?? new EmbeddingVectorCache(factory);

    // Chunk-embedding cache, same optional-DI/per-instance-fallback pattern as _vectorCache.
    private readonly ChunkEmbeddingVectorCache _chunkCache = chunkCache ?? new ChunkEmbeddingVectorCache(factory);
    // Where the folder of a trashed article stands now. None: deleted, or one this node does not know.
    public const string TrashFolderPathSql = @"
        (SELECT h.path FROM tbl_folder h WHERE h.status = 'A' AND lower(h.id) = lower(a.trash_folder_id) LIMIT 1)";

    private static readonly string SelectCols = @"
        a.id              AS Id,
        a.title           AS Title,
        CASE WHEN a.status = 'D' THEN a.tree_path ELSE COALESCE(f.path, '/') END AS TreePath,
        a.folder_id       AS FolderId,
        a.trash_folder_id AS TrashFolderId,
        CASE WHEN a.status = 'D' THEN " + TrashFolderPathSql + @" END AS TrashFolderPath,
        a.embedding_projection     AS EmbeddingProjection,
        a.embedding_model_version  AS EmbeddingModelVersion,
        NOT EXISTS (SELECT 1 FROM tbl_search_state v WHERE v.article_id = a.id
                    AND " + SearchStateSql.VectorsOfThisVersion("a", "v") + @") AS EmbeddingPending,
        a.status          AS Status,
        a.lamport_ts      AS LamportTs,
        a.source_node_id  AS SourceNodeId,
        a.created_at      AS CreatedAt,
        a.updated_at      AS UpdatedAt,
        a.deleted_at      AS DeletedAt,
        a.changed_at      AS ChangedAt,
        a.remote_subscription_id AS RemoteSubscriptionId,
        a.remote_origin_id       AS RemoteOriginId,
        a.remote_version         AS RemoteVersion,
        a.remote_updated_by      AS RemoteUpdatedBy,
        a.protected              AS Protected,
        a.protection_hint        AS ProtectionHint";

    private const string FromClause = "FROM tbl_article a LEFT JOIN tbl_folder f ON f.id = a.folder_id";

    public async Task<Article?> GetByIdAsync(Guid id, bool includeDeleted = false)
    {
        var article = await GetByIdUnfilteredAsync(id, includeDeleted);
        if (article == null) return null;
        // The one place a deleted article is shown to a restricted caller: by the rights of its folder while that stands.
        if (article.Status == "D")
        {
            if (_holder.Scope.SeesWholeBank) return article;
            if (article.TrashFolderPath is not { } folder || _holder.Scope.IsAccessDenied(folder)) return null;
            // Where the folder is now, not the path of the deletion: that one may name a place closed to this caller.
            article.TreePath = folder;
            return article;
        }
        if (_holder.Scope.IsAccessDenied(article.TreePath)) return null;
        return article;
    }

    public async Task<Article?> GetByIdUnfilteredAsync(Guid id, bool includeDeleted = false)
    {
        using var conn = OpenConnection();
        var sql = includeDeleted
            ? $"SELECT {SelectCols} {FromClause} WHERE a.id = @id"
            : $"SELECT {SelectCols} {FromClause} WHERE a.id = @id AND a.status = 'A'";
        return await conn.QuerySingleOrDefaultAsync<Article>(sql, new { id });
    }

    public async Task<List<Article>> ListAsync(string? treePath = null, DateTime? updatedAfter = null, int? limit = null, int offset = 0)
    {
        using var conn = OpenConnection();
        var (whereClause, parameters) = BuildListWhereClause(treePath, updatedAfter);

        var orderBy = treePath == "/"
            ? "ORDER BY (substr(a.title,1,1)='_') DESC, a.title"
            : "ORDER BY f.path, (substr(a.title,1,1)='_') DESC, a.title";
        var sql = $"SELECT {SelectCols} {FromClause} {whereClause}{orderBy}";

        // Pagination applied by the database (LIMIT/OFFSET), not after a full fetch. offset is
        // only meaningful together with a non-null limit -- an offset-only caller still gets the
        // whole unbounded result, matching TreeService.GetTreePathsAsync's own forgiving contract.
        if (limit.HasValue)
        {
            sql += " LIMIT @limit OFFSET @offset";
            parameters.Add("limit", limit.Value);
            parameters.Add("offset", offset);
        }

        var articles = (await conn.QueryAsync<Article>(sql, parameters)).ToList();
        return articles;
    }

    /// <summary>
    /// Count-only companion to <see cref="ListAsync"/>, for a caller that needs "how many rows
    /// match" (e.g. a pagination response's <c>total</c>/<c>truncated</c> fields) WITHOUT
    /// hydrating every matching row just to call <c>.Count</c> on the result -- which would defeat
    /// the entire point of paginating in the first place. Same WHERE clause (treePath/updatedAfter
    /// narrowing + ACL predicate) as <see cref="ListAsync"/>, no SELECT columns, no ORDER BY, no
    /// LIMIT/OFFSET.
    /// </summary>
    public async Task<int> CountAsync(string? treePath = null, DateTime? updatedAfter = null)
    {
        using var conn = OpenConnection();
        var (whereClause, parameters) = BuildListWhereClause(treePath, updatedAfter);
        return await conn.ExecuteScalarAsync<int>($"SELECT COUNT(*) FROM tbl_article a LEFT JOIN tbl_folder f ON f.id = a.folder_id {whereClause}", parameters);
    }

    /// <summary>Shared WHERE-clause builder for <see cref="ListAsync"/> and <see cref="CountAsync"/> --
    /// see ListAsync's own comments for why ACL filtering and treePath narrowing both live in SQL.</summary>
    private (string WhereClause, DynamicParameters Parameters) BuildListWhereClause(string? treePath, DateTime? updatedAfter)
    {
        var parameters = new DynamicParameters();
        // Against the time this node saw the change, not the author's: an edit made earlier elsewhere and arriving now
        // is after the mark.
        parameters.Add("updatedAfter", updatedAfter);
        var updatedAfterClause = updatedAfter.HasValue ? "AND COALESCE(a.changed_at, a.updated_at) > @updatedAfter " : "";

        // ACL filtering pushed into the WHERE clause instead of a full load + in-memory
        // _holder.Scope.FilterArticles(...) -- the whole point of this method at large-vault
        // scale. Deny/allow prefix rules translate 1:1 to SQL "= .. OR LIKE 'prefix%'" predicates
        // (see FolderAccessService.BuildReadAclPredicate); SuperAdmin/System scope returns null
        // here and the ACL clause is skipped entirely, exactly like FilterArticles' own early
        // return for an unrestricted scope.
        var aclPredicate = _holder.Scope.BuildReadAclPredicate("COALESCE(f.path, '/')", "acl");
        var aclClause = aclPredicate != null ? $"AND ({aclPredicate.Sql}) " : "";
        if (aclPredicate != null)
            foreach (var (key, value) in aclPredicate.Parameters)
                parameters.Add(key, value);

        string whereClause;
        if (treePath == null)
        {
            whereClause = $"WHERE a.status = 'A' {updatedAfterClause}{aclClause}";
        }
        else if (treePath == "/")
        {
            whereClause = $"WHERE a.status = 'A' AND (f.path = '/' OR a.folder_id IS NULL) {updatedAfterClause}{aclClause}";
        }
        else
        {
            whereClause = $"WHERE a.status = 'A' AND (f.path = @treePath OR {TreePathSql.DescendantPredicate("f.path", "prefixLo", "prefixHi")}) {updatedAfterClause}{aclClause}";
            var (lo, hi) = TreePathSql.DescendantRange(treePath);
            parameters.Add("treePath", treePath);
            parameters.Add("prefixLo", lo);
            parameters.Add("prefixHi", hi);
        }

        return (whereClause, parameters);
    }

    public async Task<List<Article>> SearchAsync(string query)
    {
        // FTS5-backed search. Stems of at least 5 characters become quoted prefix tokens; shorter
        // stems expand to bounded inflectional forms with no wildcard (see FtsQueryBuilder).
        // Empty/whitespace-only input returns an empty result.
        var matchExpr = FtsQueryBuilder.BuildMatchExpression(query);
        if (matchExpr == null)
        {
            return [];
        }
        var exactExpr = FtsQueryBuilder.BuildExactExpression(query)!;
        var titleExpr = FtsQueryBuilder.BuildMatchExpression(query, "title")!;
        var exactTitleExpr = FtsQueryBuilder.BuildExactExpression(query, "title")!;

        using var conn = OpenConnection();

        // Soft-deleted rows stay in the FTS index (the delete trigger only fires on a real
        // DELETE, not a status-flip UPDATE), so every join back to tbl_article re-applies
        // status = 'A' — load-bearing here.
        //
        // Ranking:
        //   tier 0 — exact match in title
        //   tier 1 — stem/prefix match in title
        //   tier 2 — exact match in folder path (or across title+path)
        //   tier 3 — stem/prefix match in folder path (or across title+path)
        //   tier 4 — exact match in concept tags only
        //   tier 5 — stem/prefix match in concept tags only
        // Within each tier, bm25 ASC (more negative = better) orders by relevance. The
        // underscore-prefix-sorts-first quirk stays the PRIMARY key so system/pinned titles
        // continue to surface at the top, matching every other listing query in the codebase.
        var results = (await conn.QueryAsync<Article>(
            $@"WITH
               exact_title_hits AS (
                 SELECT art.id AS id
                 FROM fts_article
                 JOIN tbl_article art ON art.rowid = fts_article.rowid
                 WHERE fts_article MATCH @exactTitleExpr AND art.status = 'A'
               ),
               title_hits AS (
                 SELECT art.id AS id, bm25(fts_article, 10.0, 2.0) AS score
                 FROM fts_article
                 JOIN tbl_article art ON art.rowid = fts_article.rowid
                 WHERE fts_article MATCH @titleExpr AND art.status = 'A'
               ),
               exact_any_hits AS (
                 SELECT art.id AS id
                 FROM fts_article
                 JOIN tbl_article art ON art.rowid = fts_article.rowid
                 WHERE fts_article MATCH @exactExpr AND art.status = 'A'
               ),
               any_article_hits AS (
                 SELECT art.id AS id, bm25(fts_article, 10.0, 2.0) AS score
                 FROM fts_article
                 JOIN tbl_article art ON art.rowid = fts_article.rowid
                 WHERE fts_article MATCH @matchExpr AND art.status = 'A'
               ),
               exact_tag_hits AS (
                 SELECT DISTINCT art.id AS id
                 FROM fts_tag
                 JOIN tbl_article_concept_tag act ON act.concept_tag_id = fts_tag.rowid
                 JOIN tbl_article art ON art.id = act.article_id
                 WHERE fts_tag MATCH @exactExpr AND art.status = 'A'
               ),
               tag_hits AS (
                 SELECT DISTINCT art.id AS id
                 FROM fts_tag
                 JOIN tbl_article_concept_tag act ON act.concept_tag_id = fts_tag.rowid
                 JOIN tbl_article art ON art.id = act.article_id
                 WHERE fts_tag MATCH @matchExpr AND art.status = 'A'
               ),
               matched AS (
                 SELECT m.id AS id,
                        CASE
                          WHEN et.id IS NOT NULL THEN 0
                          WHEN th.id IS NOT NULL THEN 1
                          WHEN ea.id IS NOT NULL THEN 2
                          WHEN ah.id IS NOT NULL THEN 3
                          WHEN etg.id IS NOT NULL THEN 4
                          ELSE 5
                        END AS tier,
                        COALESCE(th.score, ah.score, 0.0) AS score
                 FROM (SELECT id FROM any_article_hits UNION SELECT id FROM tag_hits) m
                 LEFT JOIN exact_title_hits et ON et.id = m.id
                 LEFT JOIN title_hits th ON th.id = m.id
                 LEFT JOIN exact_any_hits ea ON ea.id = m.id
                 LEFT JOIN any_article_hits ah ON ah.id = m.id
                 LEFT JOIN exact_tag_hits etg ON etg.id = m.id
               )
               SELECT {SelectCols} {FromClause}
               JOIN matched mm ON mm.id = a.id
               WHERE a.status = 'A'
               ORDER BY (substr(a.title,1,1)='_') DESC, mm.tier ASC, mm.score ASC, a.title",
            new { matchExpr, exactExpr, titleExpr, exactTitleExpr })).ToList();

        return _holder.Scope.FilterArticles(results);
    }

    /// <summary>
    /// Legacy exact-substring search (the implementation before the FTS5 index): a per-row
    /// managed-code <c>unicode_contains</c> substring scan over title and tag name, no morphology.
    /// Kept available (currently unused by <c>SearchService</c>) for a possible future "exact
    /// substring" search mode; no UI/API toggle is wired to it yet.
    /// </summary>
    public async Task<List<Article>> SearchByExactSubstringAsync(string query)
    {
        using var conn = OpenConnection();

        // The tag match runs as an `id IN (subquery)` rather than a JOIN + DISTINCT on the
        // outer query: joining tbl_article_concept_tag/tbl_concept_tag directly here would
        // multiply each article into one row per matching tag, and DISTINCT would then have to
        // byte-compare full rows (including the embedding_projection BLOB) to dedupe. Filtering
        // by id membership instead means the outer SELECT touches each matching article exactly
        // once, with no BLOB comparison involved.
        var byTitle = (await conn.QueryAsync<Article>(
            $@"SELECT {SelectCols} {FromClause}
               WHERE a.status = 'A'
                 AND a.id IN (
                   SELECT a2.id FROM tbl_article a2
                   LEFT JOIN tbl_article_concept_tag act ON act.article_id = a2.id
                   LEFT JOIN tbl_concept_tag ct ON ct.id = act.concept_tag_id
                   WHERE a2.status = 'A' AND (unicode_contains(a2.title, @query) OR unicode_contains(ct.name, @query))
                 )
               ORDER BY (substr(a.title,1,1)='_') DESC, a.title",
            new { query })).ToList();

        return _holder.Scope.FilterArticles(byTitle);
    }

    public async Task<List<Article>> SearchByIdPartialAsync(string partial, int limit = 20)
    {
        using var conn = OpenConnection();
        var escaped = partial.Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_");
        var pattern = "%" + escaped + "%";
        var articles = (await conn.QueryAsync<Article>(
            $@"SELECT {SelectCols} {FromClause}
               WHERE a.status = 'A' AND a.id LIKE @pattern ESCAPE '\'
               ORDER BY (substr(a.title,1,1)='_') DESC, a.title
               LIMIT @limit",
            new { pattern, limit })).ToList();
        return _holder.Scope.FilterArticles(articles);
    }

    public async Task<List<Article>> GetByIdsAsync(List<Guid> ids)
    {
        if (ids.Count == 0) return [];
        using var conn = OpenConnection();
        var articles = (await conn.QueryAsync<Article>(
            $"SELECT {SelectCols} {FromClause} WHERE a.id IN @ids AND a.status = 'A' ORDER BY (substr(a.title,1,1)='_') DESC, a.title",
            new { ids })).ToList();
        return _holder.Scope.FilterArticles(articles);
    }

    public void InvalidateVectorCache()
    {
        _vectorCache.Invalidate();
        _chunkCache.Invalidate();
    }

    public async Task CreateAsync(Article article, System.Data.IDbTransaction? transaction = null)
    {
        // Repo-level write guard: close the "new endpoint forgets manual ACL check" hole.
        if (_holder.Scope.IsAccessDenied(article.TreePath))
            throw new UnauthorizedAccessException($"Write access denied for path '{article.TreePath}'");
        if (_holder.Scope.IsReadOnly(article.TreePath))
            throw new ReadOnlyAccessException(article.TreePath);

        const string insertSql = @"INSERT INTO tbl_article
              (id, title, tree_path, folder_id, trash_folder_id, embedding_projection, embedding_model_version,
               status, lamport_ts, source_node_id, created_at, updated_at,
               remote_subscription_id, remote_origin_id, remote_version, remote_updated_by,
               protected, protection_hint, deleted_at)
              VALUES (@Id, @Title, @TreePath, @FolderId, @TrashFolderId, @EmbeddingProjection, @EmbeddingModelVersion,
                      @Status, @LamportTs, @SourceNodeId, @CreatedAt, @UpdatedAt,
                      @RemoteSubscriptionId, @RemoteOriginId, @RemoteVersion, @RemoteUpdatedBy,
                      @Protected, @ProtectionHint, @DeletedAt)";

        if (transaction != null)
        {
            await transaction.Connection!.ExecuteAsync(insertSql, article, transaction);
        }
        else
        {
            using var conn = OpenConnection();
            using var tx = conn.BeginWriteTransaction();

            await conn.ExecuteAsync(insertSql, article, tx);

            tx.Commit();

            // A brand-new row may carry an embedding_projection (sync create, or a create with
            // an inline projection), so the cache must be rebuilt on next search to pick it up.
            _vectorCache.Invalidate();
        }
    }

    public async Task UpdateAsync(Article article, System.Data.IDbTransaction? transaction = null)
    {
        if (_holder.Scope.IsAccessDenied(article.TreePath))
            throw new UnauthorizedAccessException($"Write access denied for path '{article.TreePath}'");
        if (_holder.Scope.IsReadOnly(article.TreePath))
            throw new ReadOnlyAccessException(article.TreePath);

        // A trashed row keeps the place it was deleted from, whatever text arrives for it.
        const string updateSql = @"UPDATE tbl_article
              SET title = @Title, tree_path = CASE WHEN @Status = 'D' THEN tree_path ELSE @TreePath END,
                  folder_id = CASE WHEN @Status = 'D' THEN NULL ELSE @FolderId END,
                  embedding_projection = @EmbeddingProjection,
                  embedding_model_version = @EmbeddingModelVersion,
                  lamport_ts = @LamportTs, source_node_id = @SourceNodeId,
                  updated_at = @UpdatedAt,
                  status = @Status,
                  deleted_at = CASE WHEN @Status = 'A' THEN NULL ELSE deleted_at END,
                  remote_version = @RemoteVersion,
                  remote_updated_by = @RemoteUpdatedBy,
                  protected = @Protected,
                  protection_hint = @ProtectionHint
              WHERE id = @Id";

        if (transaction != null)
        {
            // Caller-supplied transaction: the guard and the write already share the
            // caller's connection, so just run them against it in order.
            if (_holder.Scope is not SystemCallerScope)
            {
                await CheckStoredPathGuardAsync(transaction.Connection!, transaction, article);
            }
            await transaction.Connection!.ExecuteAsync(updateSql, article, transaction);
        }
        else
        {
            // SECURITY: the pre-update stored-path guard (CheckStoredPathGuardAsync) reads
            // the article's CURRENT path, and the UPDATE below is only safe to run under
            // the authorization that read produced if NOTHING can move the row between the
            // two (TOCTOU: a concurrent UpdateAsync/move could otherwise land in the gap).
            //
            // BeginWriteTransaction() on this provider issues BEGIN IMMEDIATE, which takes
            // SQLite's write lock the instant the transaction opens (see
            // DbConnectionFactory.CreateConnection). Running BOTH the guard query and the
            // UPDATE on this one connection+transaction means any other writer blocks until
            // commit/rollback, so the path the guard verified is the path the UPDATE acts on.
            // Do not split these onto separate connections "to simplify" -- that reopens the
            // race. Keep everything between BeginWriteTransaction() and Commit() cheap: the write
            // lock is held for the whole span.
            using var conn = OpenConnection();
            using var tx = conn.BeginWriteTransaction();

            if (_holder.Scope is not SystemCallerScope)
            {
                await CheckStoredPathGuardAsync(conn, tx, article);
            }

            // Note: no `status = 'A'` filter — must allow resurrecting soft-deleted rows
            // when LWW says incoming Create wins over an older Delete. The caller sets
            // Status explicitly via the @Status param.
            // deleted_at is reset when transitioning back to 'A'.
            await conn.ExecuteAsync(updateSql, article, tx);

            tx.Commit();

            // UpdateAsync rewrites embedding_projection with whatever the Article model carries.
            // Every current caller load-then-modify-then-save (so the bytes are usually unchanged), but
            // the column is written unconditionally here and a future caller could change it -- bumping
            // unconditionally keeps the "cache never silently goes stale" guarantee simple at the cost
            // of a redundant rebuild on metadata-only edits.
            _vectorCache.Invalidate();
        }
    }

    public async Task UpdateMirrorAsync(Article article, System.Data.IDbTransaction transaction)
    {
        // A mirror belongs to its owner node; only the applier, running as the system, writes one.
        if (_holder.Scope is not SystemCallerScope)
            throw new ReadOnlyAccessException(article.TreePath);

        await transaction.Connection!.ExecuteAsync(
            @"UPDATE tbl_article
              SET title = @Title, tree_path = @TreePath, folder_id = @FolderId,
                  lamport_ts = @LamportTs, source_node_id = @SourceNodeId, updated_at = @UpdatedAt,
                  remote_version = @RemoteVersion, remote_updated_by = @RemoteUpdatedBy, protected = @Protected
              WHERE id = @Id AND remote_subscription_id IS NOT NULL",
            article, transaction);
    }

    /// <summary>
    /// SECURITY: we ALSO need to check the article's CURRENT (pre-update) path. Without this, a
    /// caller with write permission on /Public could call UpdateAsync with article.Id pointing at
    /// a /Secrets article and article.TreePath = "/Public" — the ordinary guard at the top of
    /// <see cref="UpdateAsync"/> only sees the NEW path and passes, and the row would be moved
    /// (with full plaintext attached) into the caller's reach.
    ///
    /// Must run against the SAME connection AND transaction as the UPDATE it protects -- see the
    /// SECURITY comment in the self-managed branch of <see cref="UpdateAsync"/> for why a
    /// separate connection here would reopen the TOCTOU race. The mirrored-share guard is in the
    /// same SELECT so we avoid a second round-trip.
    /// </summary>
    /// <summary>
    /// Over <c>tbl_article a</c> joined to its folder <c>f</c>: the folder whose rights judge a write of the row - for a
    /// deleted one the folder it was deleted from, as it stands, or null when that is gone or unknown.
    /// </summary>
    private const string StoredPathSql =
        "CASE WHEN a.status = 'D' THEN " + TrashFolderPathSql + " ELSE COALESCE(f.path, '/') END";

    private void ThrowIfTrashOfNoKnownFolder(string? path, Guid id)
    {
        // Only a deleted row has no path here: its title is shown, and it is written, only by someone who sees everything.
        if (path == null && !_holder.Scope.SeesWholeBank)
            throw new UnauthorizedAccessException($"Write access denied for article {id}.");
    }

    private async Task CheckStoredPathGuardAsync(System.Data.IDbConnection conn, System.Data.IDbTransaction? transaction, Article article)
    {
        var stored = await conn.QuerySingleOrDefaultAsync<ArticleUpdateGuardMeta>(
            $@"SELECT {StoredPathSql} AS StoredTreePath,
                     a.remote_subscription_id AS RemoteSubId
                FROM tbl_article a LEFT JOIN tbl_folder f ON f.id = a.folder_id
               WHERE a.id = @id",
            new { id = article.Id }, transaction: transaction);
        if (stored != null)
        {
            ThrowIfTrashOfNoKnownFolder(stored.StoredTreePath, article.Id);
            if (!string.IsNullOrEmpty(stored.RemoteSubId))
                throw new ReadOnlyAccessException($"Article {article.Id} is in a remote read-only share.");
            if (!string.IsNullOrEmpty(stored.StoredTreePath))
            {
                if (_holder.Scope.IsAccessDenied(stored.StoredTreePath))
                    throw new UnauthorizedAccessException(
                        $"Write access denied for stored path '{stored.StoredTreePath}' (cannot move article you don't own).");
                if (_holder.Scope.IsReadOnly(stored.StoredTreePath))
                    throw new ReadOnlyAccessException(stored.StoredTreePath);
            }
        }
    }

    public async Task SetDeleteVersionAsync(Guid id, RowVersion version)
    {
        using var conn = OpenConnection();
        // AND status = 'D': only ever annotates a row that is already gone. No ACL check — the
        // caller is the sync applier writing the version of an event it already authenticated,
        // and this writes nothing a reader can see beyond the version columns.
        await conn.ExecuteAsync(
            @"UPDATE tbl_article SET lamport_ts = @lamportTs, source_node_id = @sourceNodeId
               WHERE id = @id AND status = 'D'",
            new { id, lamportTs = version.LamportTs, sourceNodeId = version.SourceNodeId });
    }

    public async Task SetTrashPlaceAsync(Guid id, Guid? folderId, string? treePath, System.Data.IDbTransaction? transaction = null)
    {
        const string sql =
            "UPDATE tbl_article SET trash_folder_id = @folderId, tree_path = ifnull(@treePath, tree_path) WHERE id = @id AND status = 'D'";
        if (transaction != null)
        {
            await transaction.Connection!.ExecuteAsync(sql, new { id, folderId, treePath }, transaction);
            return;
        }
        using var conn = OpenConnection();
        await conn.ExecuteAsync(sql, new { id, folderId, treePath });
    }

    public async Task SoftDeleteAsync(Guid id, RowVersion version, System.Data.IDbTransaction? transaction = null)
    {
        if (transaction != null)
        {
            // Caller-supplied transaction: guard and write already share the caller's
            // connection, so just run them against it in order.
            if (_holder.Scope is not SystemCallerScope)
            {
                await CheckSoftDeleteGuardAsync(transaction.Connection!, transaction, id);
            }
            var now = UtcNow();
            await transaction.Connection!.ExecuteAsync(
                @"UPDATE tbl_article
                     SET status = 'D', deleted_at = @now, updated_at = @now,
                         lamport_ts = @lamportTs, source_node_id = @sourceNodeId
                   WHERE id = @id AND status = 'A'",
                new { id, now, lamportTs = version.LamportTs, sourceNodeId = version.SourceNodeId }, transaction);
            return;
        }

        // SECURITY: same TOCTOU shape as the stored-path guard in UpdateAsync above: the
        // pre-delete ACL/read-only/remote-share guard (CheckSoftDeleteGuardAsync) reads this
        // article's CURRENT path, and that read only stays valid for the UPDATE below if
        // nothing else can move or reassign the row in the meantime. So both run on ONE
        // connection+transaction opened first (BEGIN IMMEDIATE takes the write lock
        // immediately, see DbConnectionFactory.CreateConnection); do not split them onto
        // separate connections. Keep the span between BeginWriteTransaction() and Commit() cheap
        // -- the write lock is held for the whole span.
        using var conn = OpenConnection();
        using var tx = conn.BeginWriteTransaction();

        if (_holder.Scope is not SystemCallerScope)
        {
            await CheckSoftDeleteGuardAsync(conn, tx, id);
        }

        var nowTs = UtcNow();
        await conn.ExecuteAsync(
            @"UPDATE tbl_article
                 SET status = 'D', deleted_at = @now, updated_at = @now,
                     lamport_ts = @lamportTs, source_node_id = @sourceNodeId
               WHERE id = @id AND status = 'A'",
            new { id, now = nowTs, lamportTs = version.LamportTs, sourceNodeId = version.SourceNodeId }, tx);

        tx.Commit();
    }

    /// <summary>
    /// GetByIdAsync respects ambient scope (returns null if denied), so this reads the raw
    /// path/remote-share metadata directly and enforces denial explicitly. Must run against the
    /// SAME connection AND transaction as the UPDATE it protects -- see the SECURITY comment in
    /// the self-managed branch of <see cref="SoftDeleteAsync"/> for why.
    /// </summary>
    private async Task CheckSoftDeleteGuardAsync(System.Data.IDbConnection conn, System.Data.IDbTransaction? transaction, Guid id)
    {
        // Dapper maps ValueTuple by position (Item1/Item2), not by alias, so
        // `(string?, string?)` would receive nulls regardless of SELECT — the
        // ACL/Read-only guard would silently no-op. Use a dedicated record so
        // properties bind by name.
        var meta = await conn.QuerySingleOrDefaultAsync<ArticleDeleteMeta>(
            $@"SELECT {StoredPathSql} AS TreePath, a.remote_subscription_id AS RemoteSubId
              FROM tbl_article a LEFT JOIN tbl_folder f ON f.id = a.folder_id
              WHERE a.id = @id",
            new { id }, transaction: transaction);
        if (meta != null)
        {
            ThrowIfTrashOfNoKnownFolder(meta.TreePath, id);
            if (!string.IsNullOrEmpty(meta.TreePath))
            {
                if (_holder.Scope.IsAccessDenied(meta.TreePath))
                    throw new UnauthorizedAccessException($"Write access denied for path '{meta.TreePath}'");
                if (_holder.Scope.IsReadOnly(meta.TreePath))
                    throw new ReadOnlyAccessException(meta.TreePath);
            }
            if (!string.IsNullOrEmpty(meta.RemoteSubId))
                throw new ReadOnlyAccessException($"Article {id} is in a remote read-only share.");
        }
    }

    // Unscoped by name (see IArticleRepository's doc comment) — only reachable from
    // PendingEmbeddingProcessor (background worker, SystemCallerScope). If a future HTTP endpoint
    // calls this, add a scope check.
    public async Task UpdateEmbeddingUnscopedAsync(Guid id, byte[] projection, string modelVersion)
    {
        using var conn = OpenConnection();
        await conn.ExecuteAsync(
            $@"UPDATE tbl_article
              SET embedding_projection = @projection,
                  embedding_model_version = @modelVersion
              WHERE {ArticleIs}",
            new { id, projection, modelVersion });

        // This is the one write path that actually changes embedding bytes
        // during normal operation (the background PendingEmbeddingProcessor). Patch the single
        // changed row into the cache directly -- we already have `projection` in hand, so there is
        // nothing left to read from the DB, unlike a blind Invalidate() which would force the next
        // search to re-query and re-pack the WHOLE corpus (~150MB of SQLite reads at 100k articles)
        // just to pick up this one row. See EmbeddingVectorCache.UpdateOne's doc comment for the
        // (narrow, always-safe-to-fall-back) cases this still defers to a full rebuild for.
        _vectorCache.UpdateOne(id, projection);
    }

    // Narrow id+projection shape for ranking candidates by cosine similarity -- deliberately not
    // the full Article model, so scoring never hydrates every column of every embedded article
    // just to keep `topK` of them. Kept for the independent reference cosine computation in
    // Storage tests; SearchByEmbeddingAsync itself scores out of the process-wide
    // EmbeddingVectorCache, which rebuilds this same id+projection result set only on invalidation.
    private sealed class EmbeddingCandidate
    {
        public Guid Id { get; set; }
        public byte[] EmbeddingProjection { get; set; } = null!;
    }

    // What a search over vectors may return. A protected article keeps a row in the cache (its old vector until the worker
    // gets to it, an empty one scoring zero afterwards, the old one for good on a node that makes no vectors), so it is
    // left out here, where the ids become articles: its former words must not find it.
    private const string FoundByVector = "a.status = 'A' AND a.protected = 0";

    public async Task<List<Article>> SearchByEmbeddingAsync(float[] queryProjection, int topK = 10)
    {
        // Timing/counting wrapper around the semantic-search path. Only elapsed time and the
        // coarse result count are recorded; the query projection vector (and any query text it was
        // derived from upstream) is never passed to the metrics component. The recording runs only
        // on the success return; exceptions propagate untouched.
        var sw = _searchMetrics is null ? null : Stopwatch.StartNew();
        var results = await SearchByEmbeddingCoreAsync(queryProjection, topK);
        if (_searchMetrics is not null)
        {
            sw!.Stop();
            _searchMetrics.Record(SearchMetrics.SemanticSearch, sw.Elapsed, results.Count);
        }
        return results;
    }

    // Widening upper bound when ACL-restricted or protected rows sit ahead of visible matches.
    private const int MaxVectorWideningWidth = 2000;

    private async Task<List<Article>> SearchByEmbeddingCoreAsync(float[] queryProjection, int topK)
    {
        if (topK <= 0) return [];

        // Pass 1 (score every active, unprotected article's projection) runs out of the in-memory
        // EmbeddingVectorCache. Snapshot.Score already scores and sorts every candidate in memory,
        // so asking for up to maxWidth adds no extra scoring work and lets hydration widen past
        // ACL-hidden or still-cached protected rows before cutting to topK.
        EmbeddingVectorCache.Snapshot snapshot = _vectorCache.GetOrRebuild();
        int maxWidth = Math.Max(topK, MaxVectorWideningWidth);
        var rankedIds = snapshot.Score(queryProjection, maxWidth);
        if (rankedIds.Count == 0) return [];

        return await HydrateTopVisibleAsync(rankedIds, topK);
    }

    /// <summary>
    /// Semantic search over per-chunk embeddings instead of one embedding per article, so a
    /// "needle" past <c>OnnxEmbeddingGenerator.MaxSequenceLength</c> tokens into a long article is
    /// findable via its own chunk. An article's score is the max cosine score over its own chunks
    /// (<see cref="ChunkEmbeddingVectorCache.Snapshot.ScoreMaxPerArticle"/>). An article that has no
    /// chunk rows yet (not yet (re)chunked into per-chunk embeddings) falls back to its
    /// full-document score from <see cref="EmbeddingVectorCache"/>, so a not-yet-backfilled article
    /// is never less visible than it is to <see cref="SearchByEmbeddingAsync"/>.
    /// </summary>
    public async Task<List<Article>> SearchByChunkEmbeddingAsync(float[] queryProjection, int topK = 10)
    {
        var sw = _searchMetrics is null ? null : Stopwatch.StartNew();
        var results = await SearchByChunkEmbeddingCoreAsync(queryProjection, topK);
        if (_searchMetrics is not null)
        {
            sw!.Stop();
            _searchMetrics.Record(SearchMetrics.SemanticSearch, sw.Elapsed, results.Count);
        }
        return results;
    }

    private async Task<List<Article>> SearchByChunkEmbeddingCoreAsync(float[] queryProjection, int topK)
    {
        if (topK <= 0) return [];

        ChunkEmbeddingVectorCache.Snapshot chunkSnapshot = await _chunkCache.GetOrRebuildAsync();
        Dictionary<Guid, float> scores = chunkSnapshot.ScoreMaxPerArticle(queryProjection);

        // Fallback: any active article with a full-document embedding but NO chunk rows yet keeps
        // its old score instead of silently dropping out of semantic search until it's (re)chunked.
        //
        // Only treat ChunkedArticleIds as authoritative when the query's own projection dimension
        // actually matches the chunk snapshot's dimension. If it doesn't (e.g. right after a model
        // version upgrade, before background reprocessing has re-chunked anything), every chunk
        // score is a meaningless 0 for this query -- treating those articles as "already handled by
        // chunk scoring" would incorrectly withhold their full-document fallback from every single
        // one of them, not just the ones that genuinely have no better answer. See
        // ChunkEmbeddingVectorCache.Snapshot.ChunkedArticleIds's doc comment for the full reasoning.
        HashSet<Guid> chunkedIds = queryProjection.Length == chunkSnapshot.Dimension
            ? chunkSnapshot.ChunkedArticleIds
            : [];
        EmbeddingVectorCache.Snapshot fullSnapshot = _vectorCache.GetOrRebuild();
        foreach ((Guid id, float score) in fullSnapshot.ScoreAll(queryProjection))
        {
            if (!chunkedIds.Contains(id))
            {
                scores[id] = score;
            }
        }

        if (scores.Count == 0) return [];

        int maxWidth = Math.Max(topK, MaxVectorWideningWidth);
        var rankedIds = scores
            .OrderByDescending(kv => kv.Value)
            .ThenBy(kv => kv.Key) // deterministic tie-break when scores are equal
            .Take(maxWidth)
            .Select(kv => kv.Key)
            .ToList();

        return await HydrateTopVisibleAsync(rankedIds, topK);
    }

    // Hydrates ranked candidate ids in widening batches (20, 200, 2000; starting at topK when
    // larger), stopping as soon as topK visible, non-protected articles are collected or the ranked
    // candidates are exhausted. Only newly revealed ids are queried on each step.
    private async Task<List<Article>> HydrateTopVisibleAsync(List<Guid> rankedIds, int topK)
    {
        var results = new List<Article>(Math.Min(topK, rankedIds.Count));
        using var conn = OpenConnection();
        int maxWidth = rankedIds.Count;
        int consumed = 0;
        int width = Math.Max(topK, 20);

        while (results.Count < topK && consumed < maxWidth)
        {
            int nextEnd = Math.Min(width, maxWidth);
            var batch = rankedIds.GetRange(consumed, nextEnd - consumed);
            consumed = nextEnd;

            var fullArticles = (await conn.QueryAsync<Article>(
                $"SELECT {SelectCols} {FromClause} WHERE a.id IN @ids AND {FoundByVector}",
                new { ids = batch })).ToList();

            if (fullArticles.Count > 0)
            {
                var byId = fullArticles.ToDictionary(a => a.Id);
                var ordered = batch.Where(byId.ContainsKey).Select(id => byId[id]).ToList();
                var visible = _holder.Scope.FilterArticles(ordered);
                foreach (var article in visible)
                {
                    results.Add(article);
                    if (results.Count >= topK) break;
                }
            }

            if (width >= maxWidth) break;
            width = width >= maxWidth / 10 ? maxWidth : width * 10;
        }

        return results;
    }

    public async Task<List<Article>> GetRecentActivityAsync(int limit = 50)
    {
        using var conn = OpenConnection();
        var articles = (await conn.QueryAsync<Article>(
            $@"SELECT {SelectCols} {FromClause}
               WHERE a.status = 'A'
               ORDER BY COALESCE(a.deleted_at, a.updated_at) DESC
               LIMIT @limit",
            new { limit })).ToList();
        return _holder.Scope.FilterArticles(articles);
    }

    // Unguarded (no caller-scope check). Reached from a user-facing folder-delete path, this shape
    // relocates ACL-denied articles to the vault root (see ClearFolderIdUnscopedAsync below), so it
    // is marked `internal` on the interface rather than just documented: BeeMemoryBank.Api/Web cannot reference this
    // member at all, by construction, not by convention. See IArticleRepository's doc comment for the InternalsVisibleTo grants this
    // relies on. Reachable only from FolderBootstrapper (startup migration, same assembly) and
    // EventApplier folder-delete replay (Sync, granted access) — both run under SystemCallerScope.
    async Task IArticleRepository.SetFolderIdUnscopedAsync(Guid articleId, Guid folderId)
    {
        using var conn = OpenConnection();
        using var tx = conn.BeginWriteTransaction();
        await conn.ExecuteAsync(
            "UPDATE tbl_article SET folder_id = @folderId WHERE id = @articleId",
            new { articleId, folderId }, tx);
        tx.Commit();
    }

    // Unguarded (no caller-scope check): called directly from a user-facing folder-delete path,
    // it would relocate ACL-denied articles to the vault root instead of being blocked.
    // Marked `internal` on the interface (see IArticleRepository's doc comment) so the compiler,
    // not a comment someone has to notice, keeps it off the API/MCP surface. The two remaining
    // callers are safe DESPITE the missing check: FolderService.DeleteAsync (Core, same assembly)
    // calls folderRepo.DeleteTreeAsync first, which walks every descendant and throws
    // on the first ACL violation — see the descendant-scan comment there — so a denied descendant aborts the
    // whole cascade before this is ever reached; EventApplier.Folder (Sync, granted access) runs
    // under SystemCallerScope, where every check would be a no-op anyway. Do not add a new call
    // site ahead of an equivalent guard.
    public async Task<RowVersion?> GetTextVersionAsync(Guid articleId)
    {
        using var conn = OpenConnection();
        var row = await conn.QuerySingleOrDefaultAsync<(long? LamportTs, string? SourceNodeId)>(
            "SELECT text_lamport_ts, text_source_node_id FROM tbl_article WHERE id = @articleId", new { articleId });
        return row.LamportTs is { } lamportTs
            ? new RowVersion(lamportTs, Guid.TryParse(row.SourceNodeId, out var node) ? node : Guid.Empty)
            : null;
    }

    public async Task SetTextVersionAsync(Guid articleId, RowVersion version, IDbTransaction transaction) =>
        await transaction.Connection!.ExecuteAsync(
            "UPDATE tbl_article SET text_lamport_ts = @lamportTs, text_source_node_id = @sourceNodeId WHERE id = @articleId",
            new { articleId, lamportTs = version.LamportTs, sourceNodeId = version.SourceNodeId }, transaction);

    async Task IArticleRepository.ClearFolderIdUnscopedAsync(Guid folderId)
    {
        using var conn = OpenConnection();
        using var tx = conn.BeginWriteTransaction();
        await ((IArticleRepository)this).DetachFolderArticlesUnscopedAsync(folderId, tx);
        tx.Commit();
    }

    // A deleted article keeps the path it had: who may see its title in the history is judged by it.
    async Task IArticleRepository.DetachFolderArticlesUnscopedAsync(Guid folderId, IDbTransaction transaction) =>
        await transaction.Connection!.ExecuteAsync(
            "UPDATE tbl_article SET folder_id = NULL, tree_path = CASE WHEN status = 'A' THEN '/' ELSE tree_path END WHERE folder_id = @folderId",
            new { folderId }, transaction);

    async Task<List<Article>> IArticleRepository.ListByFolderIdUnscopedAsync(Guid folderId)
    {
        using var conn = OpenConnection();
        return (await conn.QueryAsync<Article>(
            $"SELECT {SelectCols} {FromClause} WHERE a.folder_id = @folderId",
            new { folderId })).ToList();
    }

    async Task IArticleRepository.DetachToRootUnscopedAsync(IReadOnlyCollection<Guid> articleIds)
    {
        if (articleIds.Count == 0) return;
        using var conn = OpenConnection();
        using var tx = conn.BeginWriteTransaction();
        await conn.ExecuteAsync(
            "UPDATE tbl_article SET folder_id = NULL, tree_path = CASE WHEN status = 'A' THEN '/' ELSE tree_path END WHERE id IN @articleIds",
            new { articleIds }, tx);
        tx.Commit();
    }

    public async Task<List<(Guid Id, string TreePath)>> GetArticlesWithNullFolderIdAsync()
    {
        using var conn = OpenConnection();
        var results = await conn.QueryAsync<(Guid Id, string TreePath)>(
            "SELECT id AS Id, tree_path AS TreePath FROM tbl_article WHERE folder_id IS NULL AND status = 'A' AND tree_path != '/'");
        return results.ToList();
    }

    // Dapper binds public properties by alias — used by SoftDeleteAsync to
    // probe path and remote-subscription guard. Plain record class on purpose:
    // ValueTuple binds by position (Item1/Item2) and would defeat the guard.
    private sealed class ArticleDeleteMeta
    {
        public string? TreePath { get; set; }
        public string? RemoteSubId { get; set; }
    }

    // Same shape — used by UpdateAsync to enforce the stored-path guard.
    private sealed class ArticleUpdateGuardMeta
    {
        public string? StoredTreePath { get; set; }
        public string? RemoteSubId { get; set; }
    }
}
