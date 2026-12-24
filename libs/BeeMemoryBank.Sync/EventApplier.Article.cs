using BeeMemoryBank.Storage.Sqlite;
using System.Text.Json;
using BeeMemoryBank.Core.Interfaces;
using BeeMemoryBank.Core.Models;
using BeeMemoryBank.Core.Services;
using BeeMemoryBank.Crypto;
using Microsoft.Extensions.Logging;

namespace BeeMemoryBank.Sync;

public partial class EventApplier
{
    private async Task ApplyHardDeleteAsync(SyncEvent evt)
    {
        var p = Deserialize<HardDeleteEventPayload>(evt.Payload);
        await hardDeleteService.ApplyRemoteAsync(p, evt.LamportTs, evt.NodeId, CancellationToken.None);
    }

    // Public entry points (ApplyArticleCreateAsync / ApplyArticleUpdateAsync / ApplyArticleDeleteAsync)
    // acquire ArticleWriteLock and then delegate to the …CoreAsync method that assumes the lock is
    // already held. This mirrors ArticleService's UpdateAsync/UpdateCoreAsync split, for the same
    // reason: ArticleWriteLock is NOT reentrant, and these three methods call each other (a
    // duplicate CREATE is applied as an UPDATE, a late UPDATE for an unknown article is applied as
    // a CREATE) — if the cross-call went through the locking entry point again, the second
    // AcquireAsync would block forever on a semaphore this same logical call already holds. Only
    // the Core methods may call each other; only the public methods may call ArticleWriteLock.
    //
    // Why the lock exists: without it, a local read-modify-write (bee_append/prepend/replace,
    // which read the current body then write it back under a freshly-ticked Lamport timestamp) could
    // interleave with a peer's update landing here, read the pre-peer-update body, and write it back
    // — silently discarding the peer's edit mesh-wide, with the peer's version surviving only 7 days
    // in tbl_conflict_version. Acquiring the same static, per-article-id lock ArticleService uses
    // serializes the two.

    private async Task ApplyArticleCreateAsync(SyncEvent evt)
    {
        if (evt.ArticleId is null)
        {
            logger.LogWarning("Event {EventId} of type {EventType} missing required ArticleId, skipping", evt.EventId, evt.EventType);
            return;
        }
        using var _ = await ArticleWriteLock.AcquireAsync(evt.ArticleId.Value);
        await ApplyArticleCreateCoreAsync(evt);
    }

    private async Task ApplyArticleCreateCoreAsync(SyncEvent evt)
    {
        var articleId = evt.ArticleId!.Value;
        var p = Deserialize<ArticleEventPayload>(evt.Payload);

        // Tombstone gate: article was deleted before; LWW vs delete's lamport. Prevents a zombie
        // article from an out-of-order CREATE-after-DELETE.
        var tombstone = await tombstoneRepo.GetByEntityIdAsync(articleId);
        // Through the one comparator, with the tombstone's own node id — not a bare `>=`.
        //
        // A bare comparison drops the event whenever the timestamps merely TIE, and a tie is not
        // the rare case: two nodes that were in sync and each write once produce the same Lamport
        // number every time. A delete on A and an edit on B, both at L=11, would then resolve one
        // way here (tombstone always wins) and the other way in the delete path below (which does
        // use the tiebreak) — the article alive on one node and gone on the other, for half of all
        // node-id pairs, deterministically, and never reconciled.
        if (tombstone != null &&
            !ConflictResolver.IncomingWins(
                RowVersion.Of(tombstone.LamportTs, tombstone.SourceNodeId),
                new RowVersion(evt.LamportTs, evt.NodeId)))
        {
            if (await articleRepo.GetByIdAsync(articleId, includeDeleted: true) == null)
                await ArriveDeletedAsync(evt, p, tombstone);
            else
                await ApplyArticleUpdateCoreAsync(evt);
            return;
        }

        // If article already exists — this is a duplicate create (rare case), apply as update
        var existing = await articleRepo.GetByIdAsync(articleId, includeDeleted: true);
        if (existing != null)
        {
            await ApplyArticleUpdateCoreAsync(evt);
            return;
        }

        var article = new Article
        {
            Id = articleId,
            Title = p.Title,
            TreePath = p.TreePath,
            Status = p.Status,
            LamportTs = evt.LamportTs,
            SourceNodeId = evt.NodeId,
            CreatedAt = p.CreatedAt,
            UpdatedAt = p.UpdatedAt,
            // Old senders omit `protected` (null) — they cannot create protected articles, so false.
            Protected = p.Protected ?? false,
            ProtectionHint = p.ProtectionHint
        };

        var body = await PayloadToBodyAsync(articleId, p);
        var tags = (p.ConceptTags ?? []).ToList();

        // Precompute tag embeddings BEFORE opening the transaction: ONNX inference is CPU-bound and
        // ConceptTagService.SetForArticleAsync refuses to run it while a transaction is open (it
        // would hold the SQLite write lock for however long inference takes). Mirrors
        // ArticleService.CreateAsync's PrecomputeNewTagEmbeddingsAsync call.
        var precomputedEmbeddings = await conceptTagService.PrecomputeNewTagEmbeddingsAsync(tags);

        // The article row, its encrypted body and its concept-tag links must land together or not
        // at all. If a crash committed the row but not the body, the event is not yet recorded (see
        // ApplyAsync's ordering comment), so sync redelivers it — but the redelivery then ties
        // ConflictResolver.IncomingWins on (LamportTs, SourceNodeId) against the committed row and
        // loses, filing the real body into a 7-day conflict-version row and leaving
        // GetContentAsync throwing forever. One transaction means a crash rolls all of it back and
        // the redelivered event creates cleanly. Mirrors ArticleService.CreateAsync's transaction shape.
        using (var conn = connFactory.CreateConnection())
        using (var tx = conn.BeginWriteTransaction())
        {
            try
            {
                var place = await PlaceArticleAsync(evt, p, tx);
                (article.FolderId, article.TreePath) = (place.FolderId, place.Path);
                await articleRepo.CreateAsync(article, tx);
                await bodyRepo.UpsertAsync(body, tx);
                await conceptTagService.SetForArticleAsync(articleId, tags, precomputedEmbeddings, tx);
                // Written after a deletion that got here first: its mark goes with the article's arrival.
                if (tombstone != null && article.Status == "A")
                    await tombstoneRepo.DeleteAsync(articleId, tx);
                tx.Commit();
            }
            catch
            {
                try { tx.Rollback(); } catch { /* SQLite may have already auto-rolled back; don't mask the real failure */ }
                throw;
            }
        }
        folderRepo.FoldersCommitted();
    }

    private async Task ApplyArticleUpdateAsync(SyncEvent evt)
    {
        if (evt.ArticleId is null)
        {
            logger.LogWarning("Event {EventId} of type {EventType} missing required ArticleId, skipping", evt.EventId, evt.EventType);
            return;
        }
        using var _ = await ArticleWriteLock.AcquireAsync(evt.ArticleId.Value);
        await ApplyArticleUpdateCoreAsync(evt);
    }

    // The write whose folder has been recorded, so that noting its surroundings afterwards does not do it twice.
    private Guid _placedEvent;

    /// <summary>
    /// Records that the write saw its folder and returns the folder it means here; the root when that one is deleted. The
    /// write makes the folder where there is none (FolderRepository).
    /// </summary>
    private async Task<FolderPlace> PlaceArticleAsync(SyncEvent evt, ArticleEventPayload p, System.Data.IDbTransaction tx)
    {
        var known = ArticleVersionToken.TryParse(p.FolderBase, out var lamportTs, out var node)
            ? new RowVersion(lamportTs, node ?? Guid.Empty)
            : (RowVersion?)null;
        var place = await folderRepo.ApplyFolderWriteAsync(new ArticleFolderWrite(evt.ArticleId!.Value, p.TreePath, VersionOf(evt))
        {
            FolderId = p.FolderId,
            FolderKey = p.FolderKey,
            KnownUpTo = known,
        }, tx);
        _placedEvent = evt.EventId;
        return place;
    }

    private async Task ApplyArticleUpdateCoreAsync(SyncEvent evt)
    {
        var articleId = evt.ArticleId!.Value;
        var p = Deserialize<ArticleEventPayload>(evt.Payload);

        var tombstone = await tombstoneRepo.GetByEntityIdAsync(articleId);
        // Same rule as the create gate above, and it has to be the same or the two disagree about
        // the same pair of events depending only on which one arrived.
        var deletedSince = tombstone != null &&
            !ConflictResolver.IncomingWins(
                RowVersion.Of(tombstone.LamportTs, tombstone.SourceNodeId),
                new RowVersion(evt.LamportTs, evt.NodeId));

        var existing = await articleRepo.GetByIdAsync(articleId, includeDeleted: true);
        // An edit the deletion outranks does not bring the article back, but the trash shows the newest text written before
        // the deletion, in whatever order the two came.
        var trashed = deletedSince && existing is { Status: "D" };
        if (existing == null)
        {
            // Article doesn't exist locally — create it (in the trash, if a deletion that got here first outranks this)
            await ApplyArticleCreateCoreAsync(evt);
            return;
        }
        // The folders and tags of a write that a deletion outranks are there all the same, as where it came first.
        if (deletedSince) await NoteArticleSurroundingsAsync(evt);
        if (deletedSince && !trashed)
        {
            logger.LogInformation(
                "ArticleUpdate {ArticleId} dropped: tombstone version ({TombstoneTs}, {TombstoneNode}) wins over event ({EventTs}, {EventNode})",
                articleId, tombstone!.LamportTs, tombstone.SourceNodeId, evt.LamportTs, evt.NodeId);
            return;
        }

        // Named once because the history rows below have to record the SAME version this comparison just ruled
        // against - that row is how a human recovers the text the article no longer shows.
        // The version of the text that stands there now: on a trashed row the row's own is the deletion's, so a row that
        // says none (trashed before versions of texts were kept) has none, and any edit of it is newer.
        var existingVersion = await articleRepo.GetTextVersionAsync(articleId)
            ?? (trashed ? default : RowVersion.Of(existing.LamportTs, existing.SourceNodeId));
        var rowVersion = RowVersion.Of(existing.LamportTs, existing.SourceNodeId);
        var write = new RowVersion(evt.LamportTs, evt.NodeId);
        var sender = (await whitelistRepo.GetByNodeIdAsync(evt.NodeId))?.DisplayName;

        if (ConflictResolver.IncomingWins(trashed ? existingVersion : rowVersion, write))
        {
            var existingBody = await bodyRepo.GetByArticleIdAsync(existing.Id);
            var replacedTitle = existing.Title;
            var replacedPath = existing.TreePath;
            // No text from before the protection, or from under the old password, may stay readable here: the event
            // that switches protection on says so by the flag turning on, a password change by its own member (an
            // ordinary edit of a protected article must not take its history away).
            var dropHistory = (!existing.Protected && p.Protected == true) || p.ProtectionReset == true;

            existing.Title = p.Title;
            if (!trashed)
            {
                existing.TreePath = p.TreePath;
                existing.Status = p.Status;
                existing.LamportTs = evt.LamportTs;
                existing.SourceNodeId = evt.NodeId;
            }
            existing.UpdatedAt = p.UpdatedAt;
            // Only touch the lock flag when the sender actually knows about it (HasValue). A
            // pre-2026-06 node omits it (null) → keep the existing flag so a title-only edit from an
            // old peer can't strip protection off a body that is still a BMBENC1 ciphertext.
            if (p.Protected.HasValue)
            {
                existing.Protected = p.Protected.Value;
                existing.ProtectionHint = p.ProtectionHint;
            }

            var body = await PayloadToBodyAsync(articleId, p);
            var tags = (p.ConceptTags ?? []).ToList();

            // Precompute BEFORE the transaction — see the identical comment in
            // ApplyArticleCreateCoreAsync.
            var precomputedEmbeddings = await conceptTagService.PrecomputeNewTagEmbeddingsAsync(tags);

            // Article row + body + concept tags + the replaced text land together or not at all — same reason as in
            // ApplyArticleCreateCoreAsync, on the update path: a crash between UpdateAsync and
            // UpsertAsync would leave new metadata paired with the OLD body permanently, since the
            // retry ties on (LamportTs, SourceNodeId) and loses IncomingWins.
            using (var conn = connFactory.CreateConnection())
            using (var tx = conn.BeginWriteTransaction())
            {
                try
                {
                    // A trashed row does not move: its folder is the one the deletion saw, and says who may see its title.
                    if (!trashed)
                    {
                        var place = await PlaceArticleAsync(evt, p, tx);
                        (existing.FolderId, existing.TreePath) = (place.FolderId, place.Path);
                    }
                    await articleRepo.UpdateAsync(existing, tx);
                    if (trashed)
                        await articleRepo.SetTextVersionAsync(articleId, write, tx);
                    await bodyRepo.UpsertAsync(body, tx);
                    await conceptTagService.SetForArticleAsync(articleId, tags, precomputedEmbeddings, tx);

                    if (dropHistory)
                    {
                        await conflictRepo.PurgeHistoryAsync(articleId, tx);
                    }
                    else if (existingBody != null && (existingVersion.LamportTs > 0 || trashed))
                    {
                        // The 7-day copy of what stood here before, its title and folder included.
                        await conflictRepo.CreateAsync(
                            ConflictCopy(existingBody, existingVersion, replacedTitle, replacedPath), tx);
                        // The history row, which a person can read and restore. The same bytes mean the text was not
                        // edited (a title, tags or folder change), and then there is no earlier text to keep.
                        if (!existingBody.Ciphertext.AsSpan().SequenceEqual(body.Ciphertext))
                            await conflictRepo.AddReplacedTextAsync(new ReplacedText(articleId, replacedTitle, replacedPath,
                                existingBody.Ciphertext, existingBody.IV, existingBody.EncryptedDek, existingBody.DekIV,
                                sender, CreatedAt: null, KindOfReplaced(p.BaseVersion, existingVersion)), tx);
                    }

                    // Brought back by an edit newer than the deletion: the mark of the deletion goes, as where the edit
                    // arrived first, and in the same step.
                    if (!trashed && tombstone != null && existing.Status == "A")
                        await tombstoneRepo.DeleteAsync(articleId, tx);

                    tx.Commit();
                }
                catch
                {
                    try { tx.Rollback(); } catch { /* SQLite may have already auto-rolled back; don't mask the real failure */ }
                    throw;
                }
            }

            folderRepo.FoldersCommitted();
            if (dropHistory)
            {
                articleRepo.InvalidateVectorCache();
                searchResultCache?.Clear();
            }
        }
        else
        {
            // A readable copy of an article that is protected here is not kept at all.
            if (existing.Protected && p.Protected != true) return;

            var incomingBody = await PayloadToBodyAsync(articleId, p);
            var existingBody = await bodyRepo.GetByArticleIdAsync(articleId);
            var textDiffers = existingBody == null || !existingBody.Ciphertext.AsSpan().SequenceEqual(incomingBody.Ciphertext);

            // This very write was applied here and the process stopped before it was recorded: the article shows it, or its
            // copy and its history row are there (one transaction). Keeping it again would give the history the text twice.
            if (write == (trashed ? existingVersion : rowVersion) && !textDiffers) return;
            if (await conflictRepo.ExistsVersionAsync(articleId, write.LamportTs, write.SourceNodeId)) return;

            // Written without having seen the article's own version, so parallel to it — unless the sender says
            // nothing about what it edited, which is then not claimed.
            var kind = p.BaseVersion == null ? ReplacedKind.UnknownNotShown : ReplacedKind.ConflictNotShown;
            using var conn = connFactory.CreateConnection();
            using var tx = conn.BeginWriteTransaction();
            try
            {
                var path = (await PlaceArticleAsync(evt, p, tx)).Path;
                if (textDiffers)
                    await conflictRepo.AddReplacedTextAsync(new ReplacedText(articleId, p.Title, path,
                        incomingBody.Ciphertext, incomingBody.IV, incomingBody.EncryptedDek, incomingBody.DekIV,
                        sender, DateTime.UtcNow, kind), tx);
                await conflictRepo.CreateAsync(
                    ConflictCopy(incomingBody, new RowVersion(evt.LamportTs, evt.NodeId), p.Title, path), tx);
                tx.Commit();
            }
            catch
            {
                try { tx.Rollback(); } catch { /* SQLite may have already auto-rolled back; don't mask the real failure */ }
                throw;
            }
            // The write may have made a folder and moved a mirror out of its way.
            folderRepo.FoldersCommitted();
        }
    }

    /// <summary>
    /// What to call the text a winning edit takes the place of. The sender names the version it edited: this very one
    /// means a plain later edit; an older one means it never saw this text; a newer one means edits in between have
    /// not reached this node, and nothing can be said.
    /// </summary>
    private static string KindOfReplaced(string? baseVersion, RowVersion replaced)
    {
        if (!ArticleVersionToken.TryParse(baseVersion, out var lamportTs, out var node)) return ReplacedKind.Unknown;
        if (lamportTs == replaced.LamportTs && node == replaced.SourceNodeId) return ReplacedKind.Replaced;
        return lamportTs > replaced.LamportTs ? ReplacedKind.Unknown : ReplacedKind.Conflict;
    }

    private static ConflictVersion ConflictCopy(EncryptedArticleBody body, RowVersion version, string title, string treePath) => new()
    {
        Id = Guid.NewGuid(),
        ArticleId = body.ArticleId,
        SourceNodeId = version.SourceNodeId,
        LamportTs = version.LamportTs,
        Ciphertext = body.Ciphertext,
        IV = body.IV,
        EncryptedDek = body.EncryptedDek,
        DekIV = body.DekIV,
        MetadataJson = JsonSerializer.Serialize(new { Title = title, TreePath = treePath }),
        CreatedAt = DateTime.UtcNow,
        ExpiresAt = DateTime.UtcNow.AddDays(7)
    };

    private async Task ApplyArticleDeleteAsync(SyncEvent evt)
    {
        if (evt.ArticleId is null)
        {
            logger.LogWarning("Event {EventId} of type {EventType} missing required ArticleId, skipping", evt.EventId, evt.EventType);
            return;
        }
        using var _ = await ArticleWriteLock.AcquireAsync(evt.ArticleId.Value);
        await ApplyArticleDeleteCoreAsync(evt);
    }

    private async Task ApplyArticleDeleteCoreAsync(SyncEvent evt)
    {
        var articleId = evt.ArticleId!.Value;
        var p = Deserialize<ArticleDeletePayload>(evt.Payload);
        var version = new RowVersion(evt.LamportTs, evt.NodeId);
        // Where the deleting node saw the article. A sender of release 2.12 or older says nothing, and the trash row then
        // has no folder here: only someone who sees the whole bank is shown it.
        var path = p.TreePath != null && !TreePathCanonicalizer.IsIllegal(p.TreePath) ? p.TreePath : null;
        var mark = new Tombstone
        {
            ArticleId = articleId,
            CreatedAt = p.DeletedAt,
            ExpiresAt = p.DeletedAt.AddDays(60),
            LamportTs = evt.LamportTs,
            SourceNodeId = evt.NodeId,
            FolderId = path == null ? null : p.FolderId,
            TreePath = path
        };
        // Recorded whether or not this deletion is the one that stands: which place the trash row keeps is computed from
        // all of them.
        if (path != null)
            await folderRepo.InWriteTransactionAsync(tx => folderRepo.ApplyFolderTrashAsync(
                new ArticleFolderWrite(articleId, path, version) { FolderId = p.FolderId, FolderKey = p.FolderKey }, tx));

        var existing = await articleRepo.GetByIdAsync(articleId, includeDeleted: true);
        if (existing == null)
        {
            // Out-of-order: DELETE arrived before CREATE. Without recording a tombstone here,
            // a later CREATE would resurrect the article unconditionally — the delete would
            // be permanently lost.
            await tombstoneRepo.CreateAsync(mark);
            return;
        }
        if (existing.Status != "A")
        {
            // Already deleted — but by WHICH delete? Two nodes deleting the same article
            // independently each apply the other's delete to a row that is already 'D'. Returning
            // here unconditionally would leave each node attributing the row to its own delete, so
            // the two disagree about its version forever and a later event at the same Lamport
            // resolves differently on each. Run the same comparison as everywhere else and
            // converge on the delete that wins it.
            if (ConflictResolver.IncomingWins(RowVersion.Of(existing.LamportTs, existing.SourceNodeId), version))
            {
                await tombstoneRepo.CreateAsync(mark);
                await articleRepo.SetDeleteVersionAsync(articleId, version);
            }
            await folderRepo.InWriteTransactionAsync(async tx =>
            {
                if (await folderRepo.TrashPlaceAsync(articleId, tx) is { } place)
                    await articleRepo.SetTrashPlaceAsync(articleId, place.FolderId, place.Path, tx);
            });
            return;
        }

        // LWW check: only delete + tombstone if incoming event wins over existing state.
        // A stale delete that loses LWW must NOT create a tombstone — otherwise it would
        // block recreation of an article ID that was never actually deleted (60-day TTL).
        if (!ConflictResolver.IncomingWins(RowVersion.Of(existing.LamportTs, existing.SourceNodeId), version))
            return;

        // Tombstone BEFORE soft-delete, not after. TombstoneRepository.CreateAsync is an
        // idempotent LWW upsert (ON CONFLICT ... WHERE excluded.lamport_ts > ...), safe to call
        // more than once. In the reverse order a crash in between leaves the article permanently
        // Status='D' with no tombstone: the early-return guard above (`existing.Status != "A"`)
        // fires on every retry before the tombstone write is reached, so the gap never self-heals —
        // and without a tombstone, an out-of-order CREATE for the same id resurrects the "deleted"
        // article. Tombstone first means a crash before the soft-delete leaves status 'A', so the
        // retry runs this whole method again from the top and completes it.
        await tombstoneRepo.CreateAsync(mark);
        // The row carries the delete's version, not the last edit's — otherwise a peer update
        // older than this delete still wins ApplyArticleUpdateCoreAsync's comparison and resurrects
        // the article. The tombstone above guards the create path; this guards the update path.
        await folderRepo.InWriteTransactionAsync(async tx =>
        {
            await articleRepo.SoftDeleteAsync(articleId, version, tx);
            var place = await folderRepo.TrashPlaceAsync(articleId, tx);
            await articleRepo.SetTrashPlaceAsync(articleId, place?.FolderId, place?.Path, tx);
        });
    }

    /// <summary>
    /// A write of an article whose deletion got here first and outranks it: the article arrives in the trash, with the text
    /// the trash shows on a node where the write came first.
    /// </summary>
    private async Task ArriveDeletedAsync(SyncEvent evt, ArticleEventPayload p, Tombstone mark)
    {
        var articleId = evt.ArticleId!.Value;
        // The folders and tags of the write are there, as where it came before the deletion.
        await NoteArticleSurroundingsAsync(evt);
        var article = new Article
        {
            Id = articleId,
            Title = p.Title,
            TreePath = mark.TreePath ?? p.TreePath,
            Status = "D",
            LamportTs = mark.LamportTs,
            SourceNodeId = mark.SourceNodeId ?? Guid.Empty,
            CreatedAt = p.CreatedAt,
            UpdatedAt = p.UpdatedAt,
            DeletedAt = mark.CreatedAt,
            Protected = p.Protected ?? false,
            ProtectionHint = p.ProtectionHint
        };
        var body = await PayloadToBodyAsync(articleId, p);
        var tags = (p.ConceptTags ?? []).ToList();
        var precomputedEmbeddings = await conceptTagService.PrecomputeNewTagEmbeddingsAsync(tags);

        using var conn = connFactory.CreateConnection();
        using var tx = conn.BeginWriteTransaction();
        if (await folderRepo.TrashPlaceAsync(articleId, tx) is { } place)
            (article.TrashFolderId, article.TreePath) = (place.FolderId, place.Path);
        await articleRepo.CreateAsync(article, tx);
        await articleRepo.SetTextVersionAsync(articleId, new RowVersion(evt.LamportTs, evt.NodeId), tx);
        await bodyRepo.UpsertAsync(body, tx);
        await conceptTagService.SetForArticleAsync(articleId, tags, precomputedEmbeddings, tx);
        tx.Commit();
    }
}
