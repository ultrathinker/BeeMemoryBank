using System.Data;
using BeeMemoryBank.Core.Models;

namespace BeeMemoryBank.Core.Interfaces;

public interface IMediaRepository
{
    Task<Media?> GetByIdAsync(Guid id, bool includeDeleted = false);
    Task<List<Media>> GetByArticleIdAsync(Guid articleId);
    /// <summary>
    /// Same optional-transaction contract as <see cref="IArticleRepository"/>: null (the default)
    /// means this method owns its connection and commits on its own; a non-null transaction means
    /// it executes on that transaction's connection and leaves commit/rollback to the caller.
    /// <c>MediaService.CreateAsync</c> uses this to put the media row and its sync event in one
    /// transaction, so media can never exist locally without the event that propagates it.
    /// </summary>
    Task CreateAsync(Media media, IDbTransaction? transaction = null);
    Task SoftDeleteByArticleIdAsync(Guid articleId, IDbTransaction? transaction = null);
    Task<List<Media>> GetDeletedOlderThanAsync(DateTime cutoff);
    Task<List<Media>> GetOrphanedOlderThanAsync(DateTime cutoff);
    /// <summary>
    /// Removes the row only if it is still what <see cref="GetOrphanedOlderThanAsync"/> selects for this cutoff, asked again by
    /// the deleting statement itself, and runs <paramref name="removeFile"/> under the same write lock, so that no row of this
    /// id can appear before the file is gone. False: the row stayed, and nothing was run.
    /// </summary>
    Task<bool> DeleteOrphanAsync(Guid id, DateTime cutoff, Action removeFile);

    /// <summary>The same for a row of <see cref="GetDeletedOlderThanAsync"/>.</summary>
    Task<bool> DeleteExpiredAsync(Guid id, DateTime cutoff, Action removeFile);
    /// <summary>
    /// Soft-deletes one media row. With a transaction, the ACL guard and update run on the
    /// caller's connection and commit with its related writes; otherwise this method owns its
    /// transaction as before.
    /// </summary>
    Task SoftDeleteAsync(Guid id, IDbTransaction? transaction = null);
    Task UpdateLamportTsAsync(Guid id, long lamportTs, Guid? sourceNodeId);
    Task<List<Guid>> LinkOrphansToArticleAsync(IEnumerable<Guid> mediaIds, Guid articleId, long lamportTs, Guid? sourceNodeId,
        System.Data.IDbTransaction? transaction = null);

    /// <summary>
    /// Links still-unlinked, active ATTACHMENT rows to <paramref name="articleId"/>. When
    /// <paramref name="uploadedBy"/> is non-null only rows uploaded by that owner key are taken;
    /// null (superadmin) takes any. Returns the ids actually linked.
    /// </summary>
    Task<List<Guid>> LinkOrphanAttachmentsAsync(IEnumerable<Guid> mediaIds, Guid articleId, string? uploadedBy, long lamportTs, Guid? sourceNodeId, System.Data.IDbTransaction? transaction = null);

    /// <summary>
    /// The row <paramref name="id"/> if it is active, unlinked and uploaded by
    /// <paramref name="uploadedBy"/>; else null. Deliberately NOT scoped by the caller's folder
    /// ACL: an unlinked row has no folder, so the uploader is the only thing that can own it.
    /// </summary>
    Task<Media?> GetOwnedOrphanAsync(Guid id, string uploadedBy);

    /// <summary>
    /// Soft-deletes <paramref name="id"/> only if it is still active, unlinked and uploaded by
    /// <paramref name="uploadedBy"/> — checked and written in one statement, inside the caller's
    /// transaction so the media-delete event can commit with it. True if a row changed.
    /// </summary>
    Task<bool> SoftDeleteOwnedOrphanAsync(Guid id, string uploadedBy, IDbTransaction transaction);

    /// <summary>
    /// Sets an unlinked upload aside for an article that is not here (see <see cref="Media.AwaitingByLink"/>). A local user's
    /// upload is taken only with <paramref name="takeLocalUpload"/>: its uploader loses it to that article.
    /// </summary>
    Task AwaitArticleAsync(Guid mediaId, Guid articleId, long lamportTs, Guid? sourceNodeId, bool takeLocalUpload);

    /// <summary>Links the uploads set aside for this article, if it is here now.</summary>
    Task AttachAwaitingAsync(Guid articleId);

    /// <summary>Links every upload set aside for an article that is here, under the same conditions.</summary>
    Task AttachAllAwaitingAsync();
}
