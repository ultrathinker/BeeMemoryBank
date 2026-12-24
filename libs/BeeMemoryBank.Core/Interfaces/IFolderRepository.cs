using System.Data;
using BeeMemoryBank.Core.Models;

namespace BeeMemoryBank.Core.Interfaces;

public interface IFolderRepository
{
    Task<Folder?> GetByIdAsync(Guid id, bool includeDeleted = false);
    Task<Folder?> GetByPathAsync(string path);
    Task<List<Folder>> GetChildrenAsync(string? parentPath);  // null = root-level folders

    /// <summary>
    /// Lists active folders, optionally scoped to one subtree. Folder-visibility ACL filtering
    /// (deny/allow prefix rules, PLUS ancestor "stubs" of an allowed subtree — see
    /// <see cref="Interfaces.ICallerScope.BuildFolderVisibilityPredicate"/>) is pushed into the SQL
    /// WHERE clause instead of a full unbounded load followed by an in-memory
    /// <c>_holder.Scope.FilterFolders(...)</c> pass. <paramref name="pathPrefix"/> null or "/"
    /// (the default) means the whole vault; a non-root value additionally restricts to that folder and its descendants, mirroring
    /// <see cref="IArticleRepository.ListAsync"/>'s own treePath narrowing.
    /// </summary>
    Task<List<Folder>> GetAllActiveAsync(string? pathPrefix = null);
    Task<int> CountAsync();
    Task CreateAsync(Folder folder, IDbTransaction? transaction = null);
    Task UpdateAsync(Folder folder);
    Task SoftDeleteAsync(Guid id, DateTime deletedAt, Guid? cascadeOpId = null, IDbTransaction? transaction = null);

    /// <summary>
    /// Stamps the version of the delete that took this folder down onto the already-'D' row.
    ///
    /// <para>
    /// Separate from <see cref="SoftDeleteAsync"/> because a folder delete cascades: the subtree
    /// goes down in one bulk UPDATE, but each folder is then announced as its own event with its
    /// own Lamport tick, so each row's version is only known after its event is written. The row
    /// must carry it — the applier's already-deleted branch compares an incoming delete against
    /// <c>tbl_folder.lamport_ts</c>, and a row still holding the version of its last RENAME
    /// answers that comparison with a number that has nothing to do with the delete.
    /// </para>
    ///
    /// <para>
    /// Unscoped by design: the caller has already passed the write-ACL check that produced the
    /// delete, and this only writes version columns on a row that is already gone.
    /// </para>
    /// </summary>
    Task SetDeleteVersionAsync(Guid id, RowVersion version, IDbTransaction? transaction = null);

    /// <summary>
    /// This node deletes a folder with everything below it: <paramref name="announce"/> logs the event of each folder that
    /// goes and returns its version. Checked against the caller's folder rules.
    /// </summary>
    Task DeleteTreeAsync(Guid folderId, string path, Guid cascadeOpId, DateTime deletedAt,
        Func<Guid, string, Task<RowVersion>> announce, IDbTransaction transaction);

    /// <summary>
    /// Throws if any ACTIVE folder strictly under <paramref name="pathPrefix"/> is denied or
    /// read-only for the ambient caller scope. <see cref="DeleteTreeAsync"/> checks this
    /// itself, but it is exposed separately so a caller that destroys other things BEFORE reaching
    /// the folder delete (the REST delete endpoint removes the folder's articles first) can
    /// validate up front instead of discovering the denial half-way through.
    /// </summary>
    Task ThrowIfAnyDescendantWriteDeniedAsync(string pathPrefix);
    /// <summary>Returns soft-deleted folders under pathPrefix that share the same cascade op id.
    /// Used by Restore to recreate the subtree structure.</summary>
    Task<List<Folder>> ListSoftDeletedByCascadeOpIdAsync(Guid cascadeOpId, string pathPrefix, IDbTransaction? transaction = null);
    /// <summary>
    /// Atomically renames: updates tbl_folder path for folder + all sub-folders.
    /// Articles are not touched — they reference folder_id which doesn't change on rename.
    /// </summary>
    Task<int> RenamePathAsync(string oldPath, string newPath, Guid folderId,
        long lamportTs, Guid? sourceNodeId, DateTime updatedAt, IDbTransaction? transaction = null);
    /// <summary>
    /// Creates <paramref name="path"/> and any missing ancestors. The LEAF is checked against the
    /// caller's folder ACL first; ancestors deliberately are not, so an allow-list caller can still
    /// create /A/B/C when /A and /A/B lie outside their scope.
    ///
    /// <para>
    /// Does NOT canonicalize <paramref name="path"/> via <c>TreePathCanonicalizer</c> — it trusts
    /// the caller already did. Untrusted input (import manifests, anything not already produced by
    /// a canonicalizing write path) must be canonicalized by the caller BEFORE it reaches here, or
    /// "../"/control-char segments get persisted verbatim.
    /// </para>
    /// </summary>
    Task EnsureExistsAsync(string path, Guid? sourceNodeId);

    /// <summary>
    /// Same vivification with NO ACL check at all — for callers whose leaf is a DIFFERENT path
    /// they authorize themselves, so what they pass here is only ever an ancestor.
    ///
    /// <para>
    /// <see cref="FolderService"/> is the case: it creates folder X and passes X's PARENT here,
    /// which under <see cref="EnsureExistsAsync"/>'s leaf check would refuse an allow-list user
    /// permission to create the very folder their allow entry names — /Work/Project would be
    /// rejected because /Work is outside their scope. Callers of this method MUST check the real
    /// leaf themselves (see <see cref="ThrowIfWriteDenied"/>) BEFORE calling it; skipping that lets
    /// a denied caller litter restricted subtrees with folders.
    /// </para>
    ///
    /// <para>
    /// Also does NOT canonicalize <paramref name="path"/> — same caveat as
    /// <see cref="EnsureExistsAsync"/> above; canonicalize untrusted input before calling this.
    /// </para>
    /// </summary>
    Task EnsureAncestorsExistAsync(string path, Guid? sourceNodeId);

    /// <summary>
    /// Throws if the current caller may not write at <paramref name="path"/> — the same two checks
    /// the folder write methods apply, exposed so a service can enforce them BEFORE taking any
    /// action that persists something.
    /// </summary>
    void ThrowIfWriteDenied(string? path);
    Task<List<Folder>> SearchAsync(string query);
    /// <summary>
    /// Legacy exact-substring search, from before the FTS5 index (per-row <c>unicode_contains</c> scan over name and path,
    /// no morphology). Preserved for a possible future "exact substring" search mode; not used by
    /// <c>SearchService</c>, which routes through FTS-backed <see cref="SearchAsync"/>.
    /// </summary>
    Task<List<Folder>> SearchByExactSubstringAsync(string query);
    Task<List<Guid>> ListIdsByPathPrefixAsync(string pathPrefix);

    /// <summary>Runs <paramref name="work"/> in one write transaction: committed when it returns, rolled back when it throws.</summary>
    Task InWriteTransactionAsync(Func<IDbTransaction, Task> work);

    /// <summary>The live folder of this path, whoever asks: for a check made before a write, not for showing it.</summary>
    Task<Folder?> GetActiveByPathUnscopedAsync(string path, IDbTransaction transaction);

    // What is known of folders is kept as inputs: the operations on them, and every article write and deletion that names a
    // place. The rows of tbl_folder and the folder of every article are what those inputs make, the same whatever order
    // they came in. Each of these records its input and brings the rows up to date in the caller's write transaction.

    /// <summary>Operations of another node or of this one. A purge is recorded once the rows are gone.</summary>
    Task ApplyFolderChangesAsync(IReadOnlyList<FolderChange> changes, DateTime at, IDbTransaction transaction);

    /// <summary>An article write of another node. Returns the folder it means.</summary>
    Task<FolderPlace> ApplyFolderWriteAsync(ArticleFolderWrite write, IDbTransaction transaction);

    /// <summary>A write of this node into <paramref name="path"/>, before the article row is written: the folder it goes into.</summary>
    Task<FolderPlace> PlaceLocalWriteAsync(Guid articleId, string path, RowVersion version, IDbTransaction transaction);

    /// <summary>A deletion that names the folder it saw. Returns the article's place in the trash, see <see cref="TrashPlaceAsync"/>.</summary>
    Task<FolderPlace?> ApplyFolderTrashAsync(ArticleFolderWrite deletion, IDbTransaction transaction);

    /// <summary>
    /// Where a trashed article was deleted from, as far as anyone can know: the path the newest deletion that names a place
    /// gave, and the folder it saw when nothing was written since (that folder may be deleted by now). Null when no deletion
    /// of the article named a place.
    /// </summary>
    Task<FolderPlace?> TrashPlaceAsync(Guid articleId, IDbTransaction transaction);

    /// <summary>The id a folder taken over from before the history shares with other nodes; null for another.</summary>
    Task<Guid?> FolderKeyAsync(Guid folderId, IDbTransaction? transaction = null);

    /// <summary>The newest rename or move that took a folder away from this path or one above it, if this node knows of any.</summary>
    Task<RowVersion?> NewestRenameFromAsync(string path, IDbTransaction? transaction = null);

    /// <summary>Reads every input again and brings all rows and articles to what they say.</summary>
    Task RebuildFoldersAsync(IDbTransaction? transaction = null);

    /// <summary>Until disposed, the folders read for one event are used for the next: for applying many.</summary>
    IDisposable BeginFolderBatch();

    /// <summary>
    /// The name the last operation asked for a folder, without a number that tells it from another of that name here; null
    /// for a folder the history says nothing of.
    /// </summary>
    Task<string?> AskedNameAsync(Guid folderId, System.Data.IDbTransaction transaction);

    /// <summary>After a commit that changed folders in a transaction of the caller's: cached rule sets are read again.</summary>
    void FoldersCommitted();
}
