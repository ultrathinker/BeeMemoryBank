using System.Text.Json;
using BeeMemoryBank.Core.Interfaces;
using BeeMemoryBank.Core.Models;
using BeeMemoryBank.Core.Services;
using BeeMemoryBank.Crypto;
using Microsoft.Extensions.Logging;

namespace BeeMemoryBank.Sync;

public partial class EventApplier
{
    // The folder operations of other nodes. Each is recorded and the rows are computed from all that is recorded, the same
    // in any order of arrival (FolderRepository). FolderAccessService caches resolved PATHS, so it is cleared after each: a
    // rule on an old path would otherwise keep being enforced against a path that no longer exists.
    private async Task ApplyFolderCreateAsync(SyncEvent evt)
    {
        var p = Deserialize<FolderCreatePayload>(evt.Payload);
        await ApplyFolderChangeAsync(new FolderChange(FolderChangeKind.Create, p.FolderId, p.Path, VersionOf(evt)), p.UpdatedAt);
    }

    private async Task ApplyFolderRenameAsync(SyncEvent evt)
    {
        var p = Deserialize<FolderRenamePayload>(evt.Payload);
        await ApplyFolderChangeAsync(new FolderChange(FolderChangeKind.Relocate, p.FolderId, p.OldPath, VersionOf(evt))
        {
            NewPath = p.NewPath,
            Moved = p.Kind switch { "move" => true, "rename" => false, _ => null },
            Key = p.FolderKey,
        }, p.UpdatedAt);
    }

    private async Task ApplyFolderDeleteAsync(SyncEvent evt)
    {
        var p = Deserialize<FolderDeletePayload>(evt.Payload);
        await ApplyFolderChangeAsync(
            new FolderChange(FolderChangeKind.Delete, p.FolderId, p.Path, VersionOf(evt)) { Key = p.FolderKey }, p.DeletedAt);
    }

    private async Task ApplyFolderChangeAsync(FolderChange change, DateTime at)
    {
        await folderRepo.InWriteTransactionAsync(tx => folderRepo.ApplyFolderChangesAsync([change], at, tx));
        FolderAccessService.InvalidateAll();
    }

    private static RowVersion VersionOf(SyncEvent evt) => new(evt.LamportTs, evt.NodeId);

    private async Task ApplyMediaCreateAsync(SyncEvent evt)
    {
        var p = Deserialize<MediaEventPayload>(evt.Payload);

        var existing = await mediaRepo.GetByIdAsync(p.MediaId, includeDeleted: true);
        if (existing != null)
        {
            // Sent again: the first delivery may have set the row aside and failed before linking it.
            if (p.ArticleId is { } named)
                await mediaRepo.AttachAwaitingAsync(named);
            // Who uploaded a file does not change: another node's copy of its media_create changes neither that nor the
            // version. A link from a node without a superadmin's right is judged by it.
            if (existing.SourceNodeId != evt.NodeId)
                return;
            await MakeWaitingLinksAsync(p.MediaId);
            if (!ConflictResolver.IncomingWins(
                    RowVersion.Of(existing.LamportTs, existing.SourceNodeId),
                    new RowVersion(evt.LamportTs, evt.NodeId)))
                return;
            // Media ciphertext is immutable; only advance LWW metadata so later
            // delete events with stale timestamps are rejected correctly.
            await mediaRepo.UpdateLamportTsAsync(p.MediaId, evt.LamportTs, evt.NodeId);
            return;
        }

        // A purge of the article took everything attached to it up to the purge, whatever has become of the article since.
        if (p.ArticleId is { } purged
            && await IsPurgedAsync(purged.ToString(), new RowVersion(evt.LamportTs, evt.NodeId), HardDeleteService.ArticleTrace))
            return;

        var media = new Media
        {
            Id = p.MediaId,
            ArticleId = p.ArticleId,
            FileName = p.FileName,
            ContentType = p.ContentType,
            FileSize = p.FileSize,
            EncryptedDek = Convert.FromBase64String(p.EncryptedDekB64),
            DekIV = Convert.FromBase64String(p.DekIvB64),
            IV = Convert.FromBase64String(p.IvB64),
            Status = "A",
            LamportTs = evt.LamportTs,
            SourceNodeId = evt.NodeId,
            CreatedAt = p.CreatedAt,
            Kind = p.Kind,
            // Stamped from the blob store just below, once the bytes are guaranteed to be in it.
            CiphertextSha256 = p.CiphertextSha256
        };

        // Media ciphertext lives in the content-addressed blob store — no .enc file is written.
        // Ensure the blob is present and stamp its hash onto the row:
        //   • protocol-2 event: the transport already shipped the blob, so ResolveCiphertextAsync
        //     reads it back and StoreAsync is an idempotent no-op returning the same hash;
        //   • protocol-1 (inline-ciphertext) event: this is where those bytes first enter the blob
        //     store, and StoreAsync gives the row the hash the event did not carry.
        // Resolve BEFORE the insert so a not-yet-arrived protocol-2 blob fails the whole apply (the
        // event is retried once the bytes land) rather than leaving a row that points at nothing.
        var ciphertext = await ResolveCiphertextAsync(p.CiphertextB64, p.CiphertextSha256);
        media.CiphertextSha256 = await blobRepo.StoreAsync(ciphertext);

        // The article is not here: not yet, or purged and perhaps written again by a newer edit still on its way. Waiting for
        // it here would hold back every later event of this peer, that edit included; the upload waits instead.
        Guid? awaited = null;
        if (p.ArticleId is { } owner && await articleRepo.GetByIdAsync(owner, includeDeleted: true) == null)
        {
            awaited = owner;
            media.ArticleId = null;
            media.UploadedBy = Media.AwaitingByCreate(owner);
            media.CreatedAt = DateTime.UtcNow; // the orphan cleanup counts from here
        }

        await mediaRepo.CreateAsync(media);
        // Another apply may have brought the article since it was looked for, and linked what waited before this row did.
        if (awaited is { } article)
            await mediaRepo.AttachAwaitingAsync(article);
        await MakeWaitingLinksAsync(p.MediaId);
    }

    private async Task ApplyMediaDeleteAsync(SyncEvent evt)
    {
        var p = Deserialize<MediaDeletePayload>(evt.Payload);
        var existing = await mediaRepo.GetByIdAsync(p.MediaId, includeDeleted: true);
        if (existing == null || existing.Status == "D") return;

        // LWW check: skip stale delete events
        if (!ConflictResolver.IncomingWins(
                RowVersion.Of(existing.LamportTs, existing.SourceNodeId),
                new RowVersion(evt.LamportTs, evt.NodeId)))
            return;

        await mediaRepo.SoftDeleteAsync(p.MediaId);
    }
}
