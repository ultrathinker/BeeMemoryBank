using System.Data;
using BeeMemoryBank.Core.Models;

namespace BeeMemoryBank.Core.Interfaces;

public interface IArticleRepository : ISearchStateRepository
{
    Task<Article?> GetByIdAsync(Guid id, bool includeDeleted = false);

    /// <summary>
    /// Unscoped fetch by id — returns the article regardless of caller scope.
    /// For internal service use when the caller intends to perform a write
    /// (the subsequent UpdateAsync/SoftDeleteAsync enforce scope and throw
    /// UnauthorizedAccessException on deny). Do NOT expose to HTTP endpoints.
    /// </summary>
    Task<Article?> GetByIdUnfilteredAsync(Guid id, bool includeDeleted = false);

    /// <summary>
    /// Lists active articles, optionally scoped to a tree path and/or an updatedAfter cutoff.
    /// ACL filtering (deny/allow prefix rules) and, when <paramref name="limit"/> is given,
    /// pagination both happen IN the SQL query itself (LIMIT/OFFSET, and the caller-scope's
    /// <see cref="Interfaces.ICallerScope.BuildReadAclPredicate"/> pushed into the WHERE clause) —
    /// not a full unbounded load followed by an in-memory filter/Skip/Take. This is what lets a
    /// "give me the first page" caller avoid materializing every article in the vault.
    /// <paramref name="limit"/> null (the default) means unbounded; <paramref name="offset"/> is
    /// only applied together with a non-null
    /// <paramref name="limit"/> (offset alone, with no limit, still returns everything — same
    /// forgiving contract <c>TreeService.GetTreePathsAsync</c> already uses).
    /// </summary>
    Task<List<Article>> ListAsync(string? treePath = null, DateTime? updatedAfter = null, int? limit = null, int offset = 0);

    /// <summary>
    /// Count-only companion to <see cref="ListAsync"/> (same treePath/updatedAfter narrowing and
    /// ACL predicate, no row hydration) — for a caller that only needs "how many match" (e.g. a
    /// pagination response's total/truncated fields) without fetching every row just to measure it.
    /// </summary>
    Task<int> CountAsync(string? treePath = null, DateTime? updatedAfter = null);

    /// <summary>
    /// Every method here (and on the other article-write repositories:
    /// <c>IArticleBodyRepository</c>, <c>IArticleVersionRepository</c>, <c>IConceptTagRepository</c>,
    /// <c>IEventLogRepository</c>, <c>IMediaRepository</c>) that takes an optional
    /// <see cref="IDbTransaction"/> follows the same contract: pass null (the default) and the
    /// method opens, commits and disposes its own connection. Pass a non-null transaction and it
    /// executes against that transaction's
    /// connection WITHOUT committing or disposing anything — commit and rollback become the caller's
    /// responsibility.
    ///
    /// <para>
    /// <b>Vector cache:</b> when given no transaction, both methods invalidate the embedding vector
    /// cache themselves after their own commit (a generic safety net for a hypothetical direct
    /// caller that sets <c>Article.EmbeddingProjection</c> to something new). When given a
    /// transaction, they do NOT — <see cref="InvalidateVectorCache"/> would then be the caller's
    /// responsibility, to be called once after the caller's own transaction commits. For ordinary
    /// edits neither <c>ArticleService</c> nor <c>EventApplier</c> calls it because neither changes
    /// <c>EmbeddingProjection</c>; both call <see cref="InvalidateVectorCache"/> after commit when
    /// enabling or resetting article protection so the article drops out of semantic and chunk
    /// search immediately. A future transactional caller that DOES
    /// genuinely change projection bytes must call <see cref="InvalidateVectorCache"/> (or, if it has
    /// the new bytes in hand for exactly one row like <see cref="UpdateEmbeddingUnscopedAsync"/>
    /// does, prefer patching the cache directly the same way that method does).
    /// </para>
    /// </summary>
    Task CreateAsync(Article article, IDbTransaction? transaction = null);
    Task UpdateAsync(Article article, IDbTransaction? transaction = null);

    /// <summary>
    /// Writes what a mirrored article takes from its owner, inside the caller's transaction; only the system may. The
    /// search columns are not among it: a vector computed here meanwhile stays.
    /// </summary>
    Task UpdateMirrorAsync(Article article, IDbTransaction transaction);
    /// <summary>
    /// Marks the article deleted AND stamps <paramref name="version"/> onto the row.
    ///
    /// <para>
    /// The version is not optional and not derived here, because a soft-deleted row is still a
    /// replicated row: the applier compares incoming creates and updates against
    /// <c>tbl_article.lamport_ts</c>/<c>source_node_id</c>. Leaving those at the last EDIT's
    /// version would let a peer edit older than the delete win the comparison and flip the row
    /// back to 'A'.
    /// </para>
    /// </summary>
    Task SoftDeleteAsync(Guid id, RowVersion version, IDbTransaction? transaction = null);

    /// <summary>
    /// Stamps <paramref name="version"/> onto a row that is already deleted, for when a SECOND
    /// delete of the same article turns out to supersede the one already recorded.
    ///
    /// <para>
    /// Two nodes deleting the same article independently is ordinary (two people tidying the same
    /// page), and each applies the other's delete against a row that is already 'D'. Without this,
    /// each keeps its own delete's version and the two rows disagree — so a later create or edit
    /// at the same Lamport is judged against a different node id on each node and lands on one but
    /// not the other. Converging on the winning delete is what stops that.
    /// </para>
    /// </summary>
    Task SetDeleteVersionAsync(Guid id, RowVersion version);

    /// <summary>
    /// Records on a trash row the folder and path its winning deletion saw; a deletion that did not say leaves the path
    /// and no folder. No scope check: the sync applier only.
    /// </summary>
    Task SetTrashPlaceAsync(Guid id, Guid? folderId, string? treePath, IDbTransaction? transaction = null);

    /// <summary>
    /// Invalidates the process-wide embedding and chunk-embedding vector caches. Call exactly once,
    /// after a transaction passed to <see cref="CreateAsync"/>/<see cref="UpdateAsync"/> actually
    /// commits — those methods do NOT invalidate the caches themselves when given a transaction, since
    /// invalidating before commit would repopulate them with pre-write data.
    /// </summary>
    void InvalidateVectorCache();
    Task<List<Article>> SearchAsync(string query);
    /// <summary>
    /// Legacy exact-substring search, from before the FTS5 index (per-row <c>unicode_contains</c> scan over title and tag
    /// name, no morphology). Preserved for a possible future "exact substring" search mode; not
    /// used by <c>SearchService</c>, which routes through FTS-backed <see cref="SearchAsync"/>.
    /// </summary>
    Task<List<Article>> SearchByExactSubstringAsync(string query);
    Task<List<Article>> SearchByIdPartialAsync(string partial, int limit = 20);
    Task<List<Article>> GetByIdsAsync(List<Guid> ids);
    /// <summary>
    /// Writes the embedding projection directly, with NO caller-scope
    /// check of its own — the "Unscoped" suffix is the load-bearing part of the name, not
    /// decoration: it exists so a call site reads as a deliberate choice instead of an oversight.
    /// Only ever reachable from <c>PendingEmbeddingProcessor</c> (background worker,
    /// SystemCallerScope, where every scope check would be a no-op anyway). If a future HTTP
    /// endpoint needs this, add a scope check at the endpoint AND rename the call site's intent
    /// back into a guarded wrapper — do not just call this directly.
    /// </summary>
    Task UpdateEmbeddingUnscopedAsync(Guid id, byte[] projection, string modelVersion);

    Task<List<Article>> SearchByEmbeddingAsync(float[] queryProjection, int topK = 10);

    /// <summary>Chunk-based semantic search — see <c>ArticleRepository.SearchByChunkEmbeddingAsync</c>'s doc comment.</summary>
    Task<List<Article>> SearchByChunkEmbeddingAsync(float[] queryProjection, int topK = 10);
    Task<List<Article>> GetRecentActivityAsync(int limit = 50);

    /// <summary>
    /// Sets an article's folder_id directly, with NO caller-scope check of its own. Marked
    /// <see langword="internal"/> (see the <c>InternalsVisibleTo</c> grants on
    /// BeeMemoryBank.Core's project file) rather than merely documented, so the compiler — not a
    /// comment someone has to notice — keeps this off the API/MCP surface: only
    /// BeeMemoryBank.Storage (the implementation, and <c>FolderBootstrapper</c>'s startup
    /// migration) and BeeMemoryBank.Sync (sync replay) can see this member at all.
    /// </summary>
    internal Task SetFolderIdUnscopedAsync(Guid articleId, Guid folderId);

    /// <summary>
    /// Detaches every article under a folder by setting folder_id = NULL and tree_path = '/', with
    /// NO caller-scope check of its own — called directly from a user-facing folder-delete path it
    /// would relocate ACL-denied articles to the vault root instead of being blocked. Marked
    /// <see langword="internal"/> for the same reason as
    /// <see cref="SetFolderIdUnscopedAsync"/>: the compiler, not a comment, keeps it off the
    /// API/MCP surface. The two callers are safe DESPITE the missing check:
    /// <c>FolderService.DeleteAsync</c> (Core, same assembly) calls
    /// <c>folderRepo.DeleteTreeAsync</c> first, which walks every descendant and throws
    /// on the first ACL violation, so a denied descendant aborts the whole cascade before this is
    /// ever reached; <c>EventApplier.Folder</c> (Sync, granted access via InternalsVisibleTo) runs
    /// under SystemCallerScope, where every check would be a no-op anyway. Do not add a new call
    /// site ahead of an equivalent guard.
    /// </summary>
    internal Task ClearFolderIdUnscopedAsync(Guid folderId);

    /// <summary><see cref="ClearFolderIdUnscopedAsync"/> inside the caller's write transaction.</summary>
    internal Task DetachFolderArticlesUnscopedAsync(Guid folderId, IDbTransaction transaction);

    /// <summary>
    /// The version of the write the article's title and text came from: the row's version while it is live, and what it was
    /// before the deletion for a trashed one. Null for a row trashed before this was kept.
    /// </summary>
    Task<RowVersion?> GetTextVersionAsync(Guid articleId);

    /// <summary>For a trashed row that takes an edit the deletion outranks; a live row's text version follows its version.</summary>
    Task SetTextVersionAsync(Guid articleId, RowVersion version, IDbTransaction transaction);

    /// <summary>
    /// Every article row attached to <paramref name="folderId"/>, any status, with NO caller-scope
    /// check. Internal for the same reason as <see cref="ClearFolderIdUnscopedAsync"/>; the only
    /// caller is sync replay of a folder delete, which needs each article's version.
    /// </summary>
    internal Task<List<Article>> ListByFolderIdUnscopedAsync(Guid folderId);

    /// <summary>
    /// <see cref="ClearFolderIdUnscopedAsync"/> for an explicit set of articles: folder_id = NULL,
    /// tree_path = '/'. Same internal-only, no-scope-check contract.
    /// </summary>
    internal Task DetachToRootUnscopedAsync(IReadOnlyCollection<Guid> articleIds);
    Task<List<(Guid Id, string TreePath)>> GetArticlesWithNullFolderIdAsync();
}
