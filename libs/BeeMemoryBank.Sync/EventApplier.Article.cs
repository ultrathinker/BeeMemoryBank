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
            logger.LogInformation(
                "ArticleCreate {ArticleId} dropped: tombstone version ({TombstoneTs}, {TombstoneNode}) wins over event ({EventTs}, {EventNode})",
                articleId, tombstone.LamportTs, tombstone.SourceNodeId, evt.LamportTs, evt.NodeId);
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

        // Folder auto-vivification stays outside the transaction below — same call as
        // ArticleService.CreateAsync makes, for the same reason (see its comment): an ancestor
        // folder vivified by an apply that later rolls back is an inert, harmless empty folder.
        var folder = await PlaceArticleAsync(p.TreePath, evt);
        article.FolderId = folder?.Id;
        article.TreePath = folder?.Path ?? "/";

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
                await articleRepo.CreateAsync(article, tx);
                await bodyRepo.UpsertAsync(body, tx);
                await conceptTagService.SetForArticleAsync(articleId, tags, precomputedEmbeddings, tx);
                tx.Commit();
            }
            catch
            {
                try { tx.Rollback(); } catch { /* SQLite may have already auto-rolled back; don't mask the real failure */ }
                throw;
            }
        }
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

    /// <summary>
    /// The folder an incoming article lands in, created if needed - or null for the root when the
    /// article's folder was deleted by a delete that outranks this event. Mirror image of the
    /// version check in ApplyFolderDeleteAsync, and it has to be: there a delete arriving after
    /// the edit moves the article to '/' only if the delete is the newer of the two, so here an
    /// edit arriving after the delete may revive the folder only if the edit is the newer one.
    /// Only the article's own folder is compared, as there; ancestors come back with it through
    /// EnsureExistsAsync, as a live subfolder keeps its parent there.
    /// </summary>
    private async Task<Folder?> PlaceArticleAsync(string treePath, SyncEvent evt)
    {
        if (treePath != "/" && await folderRepo.GetByPathAsync(treePath) == null)
        {
            var deleted = await folderRepo.GetLatestDeletedByPathAsync(treePath);
            var write = new RowVersion(evt.LamportTs, evt.NodeId);
            if (deleted != null &&
                !ConflictResolver.IncomingWins(RowVersion.Of(deleted.LamportTs, deleted.SourceNodeId), write))
                return null;
            // The deleted row may have been purged since: the purge audit keeps its version for this.
            if (await IsPurgedAsync(treePath, write, HardDeleteService.DeletedFolderPathTrace))
                return null;
        }
        await folderRepo.EnsureExistsAsync(treePath, evt.NodeId);
        return await folderRepo.GetByPathAsync(treePath);
    }

    private async Task ApplyArticleUpdateCoreAsync(SyncEvent evt)
    {
        var articleId = evt.ArticleId!.Value;
        var p = Deserialize<ArticleEventPayload>(evt.Payload);

        var tombstone = await tombstoneRepo.GetByEntityIdAsync(articleId);
        // Same rule as the create gate above, and it has to be the same or the two disagree about
        // the same pair of events depending only on which one arrived.
        if (tombstone != null &&
            !ConflictResolver.IncomingWins(
                RowVersion.Of(tombstone.LamportTs, tombstone.SourceNodeId),
                new RowVersion(evt.LamportTs, evt.NodeId)))
        {
            logger.LogInformation(
                "ArticleUpdate {ArticleId} dropped: tombstone version ({TombstoneTs}, {TombstoneNode}) wins over event ({EventTs}, {EventNode})",
                articleId, tombstone.LamportTs, tombstone.SourceNodeId, evt.LamportTs, evt.NodeId);
            return;
        }

        var existing = await articleRepo.GetByIdAsync(articleId, includeDeleted: true);
        if (existing == null)
        {
            // Article doesn't exist locally — create it
            await ApplyArticleCreateCoreAsync(evt);
            return;
        }

        // Named once because the history rows below have to record the SAME version this comparison just ruled
        // against - that row is how a human recovers the text the article no longer shows.
        var existingVersion = RowVersion.Of(existing.LamportTs, existing.SourceNodeId);
        var sender = (await whitelistRepo.GetByNodeIdAsync(evt.NodeId))?.DisplayName;

        if (ConflictResolver.IncomingWins(existingVersion, new RowVersion(evt.LamportTs, evt.NodeId)))
        {
            var existingBody = await bodyRepo.GetByArticleIdAsync(existing.Id);
            var replacedTitle = existing.Title;
            var replacedPath = existing.TreePath;
            // No text from before the protection, or from under the old password, may stay readable here: the event
            // that switches protection on says so by the flag turning on, a password change by its own member (an
            // ordinary edit of a protected article must not take its history away).
            var dropHistory = (!existing.Protected && p.Protected == true) || p.ProtectionReset == true;

            existing.Title = p.Title;
            existing.TreePath = p.TreePath;
            existing.Status = p.Status;
            existing.LamportTs = evt.LamportTs;
            existing.SourceNodeId = evt.NodeId;
            existing.UpdatedAt = p.UpdatedAt;
            // Only touch the lock flag when the sender actually knows about it (HasValue). A
            // pre-2026-06 node omits it (null) → keep the existing flag so a title-only edit from an
            // old peer can't strip protection off a body that is still a BMBENC1 ciphertext.
            if (p.Protected.HasValue)
            {
                existing.Protected = p.Protected.Value;
                existing.ProtectionHint = p.ProtectionHint;
            }

            // Folder auto-vivification stays outside the transaction — see the identical comment in
            // ApplyArticleCreateCoreAsync.
            var folder = await PlaceArticleAsync(p.TreePath, evt);
            existing.FolderId = folder?.Id;
            existing.TreePath = folder?.Path ?? "/";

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
                    await articleRepo.UpdateAsync(existing, tx);
                    await bodyRepo.UpsertAsync(body, tx);
                    await conceptTagService.SetForArticleAsync(articleId, tags, precomputedEmbeddings, tx);

                    if (dropHistory)
                    {
                        await conflictRepo.PurgeHistoryAsync(articleId, tx);
                    }
                    else if (existingBody != null && existingVersion.LamportTs > 0)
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

                    tx.Commit();
                }
                catch
                {
                    try { tx.Rollback(); } catch { /* SQLite may have already auto-rolled back; don't mask the real failure */ }
                    throw;
                }
            }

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

            // Written without having seen the article's own version, so parallel to it — unless the sender says
            // nothing about what it edited, which is then not claimed.
            var kind = p.BaseVersion == null ? ReplacedKind.UnknownNotShown : ReplacedKind.ConflictNotShown;
            using var conn = connFactory.CreateConnection();
            using var tx = conn.BeginWriteTransaction();
            try
            {
                if (textDiffers)
                    await conflictRepo.AddReplacedTextAsync(new ReplacedText(articleId, p.Title, p.TreePath,
                        incomingBody.Ciphertext, incomingBody.IV, incomingBody.EncryptedDek, incomingBody.DekIV,
                        sender, DateTime.UtcNow, kind), tx);
                await conflictRepo.CreateAsync(
                    ConflictCopy(incomingBody, new RowVersion(evt.LamportTs, evt.NodeId), p.Title, p.TreePath), tx);
                tx.Commit();
            }
            catch
            {
                try { tx.Rollback(); } catch { /* SQLite may have already auto-rolled back; don't mask the real failure */ }
                throw;
            }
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

        var existing = await articleRepo.GetByIdAsync(articleId, includeDeleted: true);
        if (existing == null)
        {
            // Out-of-order: DELETE arrived before CREATE. Without recording a tombstone here,
            // a later CREATE would resurrect the article unconditionally — the delete would
            // be permanently lost. Mirror the comment SoftDeletePlaceholderAsync pattern by
            // writing a tombstone with the delete's lamport so a late CREATE goes through
            // the LWW gate at the top of ApplyArticleCreateCoreAsync.
            await tombstoneRepo.CreateAsync(new Tombstone
            {
                ArticleId = articleId,
                CreatedAt = p.DeletedAt,
                ExpiresAt = p.DeletedAt.AddDays(60),
                LamportTs = evt.LamportTs,
                SourceNodeId = evt.NodeId
            });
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
            var recorded = RowVersion.Of(existing.LamportTs, existing.SourceNodeId);
            var arriving = new RowVersion(evt.LamportTs, evt.NodeId);
            if (ConflictResolver.IncomingWins(recorded, arriving))
            {
                await tombstoneRepo.CreateAsync(new Tombstone
                {
                    ArticleId = articleId,
                    CreatedAt = p.DeletedAt,
                    ExpiresAt = p.DeletedAt.AddDays(60),
                    LamportTs = evt.LamportTs,
                    SourceNodeId = evt.NodeId
                });
                await articleRepo.SetDeleteVersionAsync(articleId, arriving);
            }
            return;
        }

        // LWW check: only delete + tombstone if incoming event wins over existing state.
        // A stale delete that loses LWW must NOT create a tombstone — otherwise it would
        // block recreation of an article ID that was never actually deleted (60-day TTL).
        if (!ConflictResolver.IncomingWins(
                RowVersion.Of(existing.LamportTs, existing.SourceNodeId),
                new RowVersion(evt.LamportTs, evt.NodeId)))
            return;

        // Tombstone BEFORE soft-delete, not after. TombstoneRepository.CreateAsync is an
        // idempotent LWW upsert (ON CONFLICT ... WHERE excluded.lamport_ts > ...), safe to call
        // more than once. In the reverse order a crash in between leaves the article permanently
        // Status='D' with no tombstone: the early-return guard above (`existing.Status != "A"`)
        // fires on every retry before the tombstone write is reached, so the gap never self-heals —
        // and without a tombstone, an out-of-order CREATE for the same id resurrects the "deleted"
        // article. Tombstone first means a crash before the soft-delete leaves status 'A', so the
        // retry runs this whole method again from the top and completes it.
        await tombstoneRepo.CreateAsync(new Tombstone
        {
            ArticleId = articleId,
            CreatedAt = p.DeletedAt,
            ExpiresAt = p.DeletedAt.AddDays(60),
            LamportTs = evt.LamportTs,
            SourceNodeId = evt.NodeId
        });
        // The row carries the delete's version, not the last edit's — otherwise a peer update
        // older than this delete still wins ApplyArticleUpdateCoreAsync's comparison and resurrects
        // the article. The tombstone above guards the create path; this guards the update path.
        await articleRepo.SoftDeleteAsync(articleId, new RowVersion(evt.LamportTs, evt.NodeId));
    }
}
