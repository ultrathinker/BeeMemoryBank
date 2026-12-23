using BeeMemoryBank.Core.Models;

namespace BeeMemoryBank.Sync;

public partial class EventApplier
{
    /// <summary>
    /// The purge audit names <paramref name="identifier"/> at a version this write does not beat (a tie is the purge's).
    /// </summary>
    private async Task<bool> IsPurgedAsync(string identifier, RowVersion write, string? traceType = null) =>
        await IsAnyPurgedAsync([identifier], write, traceType);

    private async Task<bool> IsAnyPurgedAsync(IReadOnlyCollection<string> identifiers, RowVersion write, string? traceType)
    {
        if (identifiers.Count == 0) return false;
        var purges = await eventLogRepo.GetHardDeleteVersionsAsync(identifiers, traceType);
        return purges.Any(purge => !ConflictResolver.IncomingWins(purge, write));
    }

    /// <summary>
    /// What the entity id cannot tell: a write into a folder that a newer purge emptied (the purging node may never have
    /// heard of the article or subfolder), and a late event of a purged folder row, which would otherwise fall back to the
    /// path and reach the live folder that has it now. It only drops the event: these events come from any peer, and
    /// nothing is erased on their word.
    /// </summary>
    private async Task<bool> IsBuriedByPurgeAsync(SyncEvent view)
    {
        var write = new RowVersion(view.LamportTs, view.NodeId);
        switch (view.EventType)
        {
            case EventTypes.ArticleCreate:
            case EventTypes.ArticleUpdate:
                var path = Deserialize<ArticleEventPayload>(view.Payload).TreePath;
                return await IsAnyPurgedAsync(PathAndAncestors(path), write, HardDeleteService.FolderTrace);
            case EventTypes.FolderCreate:
            {
                var p = Deserialize<FolderCreatePayload>(view.Payload);
                if (await folderRepo.GetByIdAsync(p.FolderId, includeDeleted: true) != null) return false;
                // A folder id is never reused: once purged, no create of it is taken again, whatever its number.
                return await HasTraceAsync(p.FolderId)
                    || await IsAnyPurgedAsync(PathAndAncestors(p.Path), write, HardDeleteService.FolderTrace);
            }
            case EventTypes.FolderRename:
            {
                var p = Deserialize<FolderRenamePayload>(view.Payload);
                return await IsOfPurgedFolderAsync(p.FolderId, p.OldPath, write);
            }
            case EventTypes.FolderDelete:
            {
                var p = Deserialize<FolderDeletePayload>(view.Payload);
                return await IsOfPurgedFolderAsync(p.FolderId, p.Path, write);
            }
            default:
                return false;
        }
    }

    private async Task<bool> HasTraceAsync(Guid folderId) =>
        (await eventLogRepo.GetHardDeleteVersionsAsync([folderId.ToString()])).Count > 0;

    /// <summary>
    /// A rename or deletion of a folder row that was purged here. Dropped when the purge is not older than it, and also when
    /// a live folder has its path: looked up by path, it would act on that folder, which is another one.
    /// </summary>
    private async Task<bool> IsOfPurgedFolderAsync(Guid folderId, string path, RowVersion write)
    {
        if (await folderRepo.GetByIdAsync(folderId, includeDeleted: true) != null || !await HasTraceAsync(folderId)) return false;
        return await IsPurgedAsync(folderId.ToString(), write) || await folderRepo.GetByPathAsync(path) != null;
    }

    private static List<string> PathAndAncestors(string? path)
    {
        var paths = new List<string>();
        while (!string.IsNullOrEmpty(path) && path != "/")
        {
            paths.Add(path);
            path = path[..Math.Max(path.LastIndexOf('/'), 0)];
        }
        return paths;
    }
}
