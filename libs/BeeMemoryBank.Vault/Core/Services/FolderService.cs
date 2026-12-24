using System.Text.RegularExpressions;
using BeeMemoryBank.Core;
using BeeMemoryBank.Core.Interfaces;
using BeeMemoryBank.Core.Models;

namespace BeeMemoryBank.Core.Services;

public class FolderService(
    IFolderRepository folderRepo,
    IArticleRepository articleRepo,
    INodeIdentityRepository nodeRepo,
    ILamportClock clock,
    IEventLogger eventLogger,
    FolderAccessService folderAccessService,
    CallerScopeHolder scopeHolder)
{
    public async Task<Folder> CreateAsync(string path)
    {
        path = NormalizePath(path);

        if (path == "/")
            throw new InvalidOperationException("The root is there already: a new folder needs a name.");
        if (SystemFolders.IsReservedSystemPath(path))
            throw new InvalidOperationException(
                $"Folder name '{path}' is reserved for the system and cannot be created by users.");

        return await CreateInternalAsync(path, isSystem: false);
    }

    // Lazily create a reserved system folder (e.g. /_Drafts) the first time
    // backend code needs to write into it (failed offline-save, conflict draft,
    // restored from Hard Delete). Idempotent: returns the existing folder if it
    // already exists, upgrading a legacy row that lacks is_system=1.
    public async Task<Folder> EnsureSystemFolderAsync(string path)
    {
        path = NormalizePath(path);
        if (!SystemFolders.IsReservedSystemPath(path))
            throw new InvalidOperationException(
                $"Path '{path}' is not a registered system folder name.");

        var existing = await folderRepo.GetByPathAsync(path);
        if (existing != null)
        {
            if (!existing.IsSystem)
            {
                existing.IsSystem = true;
                await folderRepo.UpdateAsync(existing);
            }
            return existing;
        }
        return await CreateInternalAsync(path, isSystem: true);
    }

    private async Task<Folder> CreateInternalAsync(string path, bool isSystem)
    {
        // First: refused before anything is written while the new metadata key of a DEK rotation is not published, and held
        // until the event is logged so the rotation cannot commit in between (spec 4.4). Same at the top of every method below.
        using var authoring = await eventLogger.BeginAuthoringAsync();
        var existing = await folderRepo.GetByPathAsync(path);
        if (existing != null)
            throw new InvalidOperationException($"Folder already exists at path '{path}'.");

        var identity = await nodeRepo.GetAsync();
        var lamportTs = clock.Tick();
        var now = DateTime.UtcNow;
        var parentPath = GetParentPath(path);

        // Authorize the folder being created BEFORE anything is persisted. folderRepo.CreateAsync
        // below applies the same check, but only after the ancestors have already been written —
        // and nothing rolls those back, so a denied caller could still litter a restricted subtree
        // with folder names (plaintext metadata, visible to everyone).
        folderRepo.ThrowIfWriteDenied(path);

        var folder = new Folder
        {
            Id = Guid.NewGuid(),
            Path = path,
            Name = GetLastSegment(path),
            ParentPath = parentPath,
            Status = "A",
            LamportTs = lamportTs,
            SourceNodeId = identity?.NodeId,
            CreatedAt = now,
            UpdatedAt = now,
            IsSystem = isSystem
        };

        // The folder, its parents, its history and its event: all or nothing. The parents are made for it, unchecked: an
        // allow-list user creating the very folder their allow entry names (/Work/Project) may not see /Work.
        await folderRepo.InWriteTransactionAsync(async tx =>
        {
            if (await folderRepo.GetActiveByPathUnscopedAsync(path, tx) != null)
                throw new InvalidOperationException($"Folder already exists at path '{path}'.");
            await folderRepo.ApplyFolderChangesAsync(
                [new FolderChange(FolderChangeKind.Create, folder.Id, folder.Path, RowVersion.Of(lamportTs, identity?.NodeId))], now, tx);
            await eventLogger.LogFolderCreateAsync(folder, tx);
        });
        eventLogger.SignalSync();
        return folder;
    }

    /// <returns>The path the folder stands at afterwards.</returns>
    public async Task<string> RenameAsync(Guid folderId, string newName)
    {
        if (string.IsNullOrWhiteSpace(newName))
            throw new ArgumentException("Folder name cannot be empty.");
        // '/' and '\' are rejected here (not left to Canonicalize below) because newName must
        // stay a SINGLE path segment -- Canonicalize would happily accept "a/b" as two legal
        // segments and silently change what folder gets created/renamed instead of rejecting it.
        if (newName.Contains('/') || newName.Contains('\\') || newName == ".." || newName == ".")
            throw new ArgumentException("Folder name contains invalid characters.");
        if (newName.Length > 255)
            throw new ArgumentException("Folder name is too long (max 255 characters).");

        using var authoring = await eventLogger.BeginAuthoringAsync();
        var folder = await folderRepo.GetByIdAsync(folderId)
            ?? throw new KeyNotFoundException($"Folder {folderId} not found");

        if (folder.IsSystem)
            throw new InvalidOperationException(
                $"System folder '{folder.Path}' cannot be renamed.");

        if (folder.RemoteSubscriptionId.HasValue)
            throw new InvalidOperationException(
                $"Folder '{folder.Path}' is a remote mirror and cannot be renamed.");

        // Block when descendants include any remote mirror mount-point — the
        // subscription's stored MountPath would no longer match the new tree
        // location and the next poll would resurrect the old path / dupe.
        await EnsureNoRemoteDescendantsAsync(folder.Path, "renamed");

        var oldPath = folder.Path;
        var newParentPath = folder.ParentPath;
        // Route the assembled path through TreePathCanonicalizer — the single source of truth
        // for tree-path normalization — not a hand-rolled join: the checks above reject '/' and
        // '\' in newName but not control characters. EventApplier rejects non-canonical paths
        // from peers outright, so a non-canonical rename that succeeded here would be silently
        // discarded by every peer, permanently diverging the mesh.
        var newPath = TreePathCanonicalizer.Canonicalize((newParentPath ?? "") + "/" + newName);

        // Defence-in-depth: forbid renaming to a reserved system path (otherwise
        // a user could create `/MyFolder`, fill it, then rename → `/_Drafts` and
        // have the next EnsureSystemFolderAsync upgrade it to is_system=1.
        if (SystemFolders.IsReservedSystemPath(newPath))
            throw new InvalidOperationException(
                $"Cannot rename to reserved system path '{newPath}'.");

        var descendantIds = await folderRepo.ListIdsByPathPrefixAsync(oldPath);

        var lamportTs = clock.Tick();
        var updatedAt = DateTime.UtcNow;
        var identity = await nodeRepo.GetAsync();

        await ChangePathAsync(folderId, oldPath, newPath, newName, newParentPath, lamportTs, identity?.NodeId, updatedAt);

        // ACL cache holds resolved path strings; path changes here must invalidate dependent user caches.
        var allFolderIds = descendantIds.Prepend(folderId);
        await folderAccessService.InvalidateCacheForFoldersAsync(allFolderIds);
        return (await folderRepo.GetByIdAsync(folderId))?.Path ?? newPath;
    }

    /// <summary>What a caller is told when the parent it gave for a move is not a tree path.</summary>
    public const string BadMoveParent = "Path must start with '/' and may not contain '.' or '..' segments or control characters.";

    private static readonly Regex NumberedName = new(@" \(\d+\)$", RegexOptions.Compiled);

    /// <summary>The parent a move was given, in its canonical form; null when it is no tree path.</summary>
    public static string? MoveParent(string? newParentPath) =>
        newParentPath?.StartsWith('/') == true ? TreePathCanonicalizer.TryCanonicalize(newParentPath) : null;

    /// <summary>
    /// Where a move under <paramref name="newParentPath"/> puts the folder: by its own name, without the number it is shown
    /// with here while another has that name. Under the parent it has, the folder stays where it is. What a caller checks
    /// before the move has to be this path.
    /// </summary>
    /// <exception cref="ArgumentException"><paramref name="newParentPath"/> is no tree path.</exception>
    public async Task<string> MoveTargetAsync(Folder folder, string newParentPath)
    {
        var parent = MoveParent(newParentPath) ?? throw new ArgumentException(BadMoveParent);
        if (parent == (folder.ParentPath ?? "/")) return folder.Path;
        var name = GetLastSegment(folder.Path);
        if (NumberedName.IsMatch(name))
            await folderRepo.InWriteTransactionAsync(async tx => name = await folderRepo.AskedNameAsync(folder.Id, tx) ?? name);
        return parent.TrimEnd('/') + "/" + name;
    }

    /// <returns>The path the folder stands at afterwards.</returns>
    public async Task<string> MoveAsync(Guid folderId, string newParentPath)
    {
        // Canonicalize the caller-supplied parent path through TreePathCanonicalizer, or
        // "/Work/../.." or "//Archive" would go straight into tbl_folder.path via the TrimEnd('/')
        // join below. A non-canonical path is REJECTED by peers (EventApplier), so the move would
        // succeed locally and every peer would silently drop the FolderRename event — permanent
        // mesh divergence. Canonicalize also collapses "//" so the deny-prefix matcher (which
        // compares raw strings) can't be evaded by an extra slash.
        newParentPath = MoveParent(newParentPath) ?? throw new ArgumentException(BadMoveParent);

        using var authoring = await eventLogger.BeginAuthoringAsync();
        var folder = await folderRepo.GetByIdAsync(folderId)
            ?? throw new KeyNotFoundException($"Folder {folderId} not found");

        if (folder.IsSystem)
            throw new InvalidOperationException(
                $"System folder '{folder.Path}' cannot be moved.");

        if (folder.RemoteSubscriptionId.HasValue)
            throw new InvalidOperationException(
                $"Folder '{folder.Path}' is a remote mirror and cannot be moved.");

        await EnsureNoRemoteDescendantsAsync(folder.Path, "moved");

        var oldPath = folder.Path;
        var newPath = await MoveTargetAsync(folder, newParentPath);
        if (newPath == oldPath) return oldPath;
        var folderName = GetLastSegment(newPath);

        if (SystemFolders.IsReservedSystemPath(newPath))
            throw new InvalidOperationException(
                $"Cannot move to reserved system path '{newPath}'.");

        // Ordinal, like RenamePathAsync's descendant rewrite (TreePathSql): paths are case-sensitive,
        // so only a true descendant of oldPath would make the rewrite nest the folder into itself.
        if (newPath.StartsWith(oldPath + "/", StringComparison.Ordinal))
            throw new ArgumentException("Cannot move a folder into itself.");

        var descendantIds = await folderRepo.ListIdsByPathPrefixAsync(oldPath);

        var lamportTs = clock.Tick();
        var updatedAt = DateTime.UtcNow;
        var identity = await nodeRepo.GetAsync();

        await ChangePathAsync(folderId, oldPath, newPath, folderName, newParentPath, lamportTs, identity?.NodeId, updatedAt);

        // ACL cache holds resolved path strings; path changes here must invalidate dependent user caches.
        var allFolderIds = descendantIds.Prepend(folderId);
        await folderAccessService.InvalidateCacheForFoldersAsync(allFolderIds);
        return (await folderRepo.GetByIdAsync(folderId))?.Path ?? newPath;
    }

    /// <summary>
    /// What stands in the way of a rename or move to <paramref name="newPath"/>, so a caller can be told before it tries:
    /// a folder below that the caller may not change (which one is not said), or a neighbour that has the name. The change
    /// itself checks both again inside its transaction.
    /// </summary>
    public async Task<(bool ClosedSubfolder, bool NameTaken)> PathChangeBlockersAsync(Guid folderId, string newPath)
    {
        var folder = await folderRepo.GetByIdAsync(folderId);
        if (folder == null) return (false, false);
        try
        {
            await folderRepo.ThrowIfAnyDescendantWriteDeniedAsync(folder.Path);
        }
        catch (UnauthorizedAccessException)
        {
            return (true, false);
        }
        return (false, newPath != folder.Path && await folderRepo.GetByPathAsync(newPath) != null);
    }

    /// <summary>A rename or a move: the folder with everything below it, its history and its event, in one transaction.</summary>
    private async Task ChangePathAsync(Guid folderId, string oldPath, string newPath, string name, string? newParentPath,
        long lamportTs, Guid? nodeId, DateTime updatedAt)
    {
        // Before anything is looked up: a caller who may not write there learns nothing about what is there.
        folderRepo.ThrowIfWriteDenied(newPath);

        await folderRepo.InWriteTransactionAsync(async tx =>
        {
            if ((await folderRepo.GetActiveByPathUnscopedAsync(oldPath, tx))?.Id != folderId)
                throw new InvalidOperationException("The folder changed meanwhile; try again.");
            if (newPath != oldPath && await folderRepo.GetActiveByPathUnscopedAsync(newPath, tx) != null)
                throw new InvalidOperationException($"A folder named '{name}' already exists there.");

            await folderRepo.RenamePathAsync(oldPath, newPath, folderId, lamportTs, nodeId, updatedAt, tx);
            await eventLogger.LogFolderRenameAsync(folderId, oldPath, newPath, name, newParentPath, lamportTs, updatedAt, tx);
        });
        eventLogger.SignalSync();
    }

    /// <summary>
    /// Runs every guard <see cref="DeleteAsync"/> enforces, without changing anything: system
    /// folder, remote mirror, remote descendants, and the descendant write-ACL walk.
    ///
    /// <para>
    /// Exists because the REST delete endpoint deletes the folder's ARTICLES before it calls
    /// <see cref="DeleteAsync"/>. Any guard that only fires inside <see cref="DeleteAsync"/> is
    /// therefore reached too late: the caller gets a correct 403, but their articles are already
    /// gone — a denied request that still destroyed data. This covers the descendant write-ACL
    /// check too, which the endpoint's own descendant pre-check only covers for callers with no
    /// allow rows. Validate through this method BEFORE destroying anything.
    /// </para>
    /// </summary>
    public async Task EnsureDeletableAsync(Guid folderId)
    {
        var folder = await folderRepo.GetByIdAsync(folderId)
            ?? throw new KeyNotFoundException($"Folder {folderId} not found");

        if (folder.IsSystem)
            throw new InvalidOperationException(
                $"System folder '{folder.Path}' cannot be deleted.");

        if (folder.RemoteSubscriptionId.HasValue)
            throw new InvalidOperationException(
                $"Folder '{folder.Path}' is a remote mirror. Detach the subscription on the Remote Accounts page instead.");

        await EnsureNoRemoteDescendantsAsync(folder.Path, "deleted");

        // The authoritative descendant write-ACL check — the same one DeleteTreeAsync
        // runs, so the two can't drift. Superadmin/System scope is skipped inside the repository.
        await folderRepo.ThrowIfAnyDescendantWriteDeniedAsync(folder.Path);
    }

    public async Task DeleteAsync(Guid folderId)
    {
        using var authoring = await eventLogger.BeginAuthoringAsync();
        var folder = await folderRepo.GetByIdAsync(folderId)
            ?? throw new KeyNotFoundException($"Folder {folderId} not found");

        // Re-validated here rather than assumed: DeleteAsync is also called directly (MCP tools,
        // other services), not only through the endpoint that pre-checks.
        await EnsureDeletableAsync(folderId);

        var deletedAt = DateTime.UtcNow;
        // Shared op id tags this folder and its cascade-deleted subfolders, so
        // Restore can later recreate exactly the subtree that went down together.
        var cascadeOpId = Guid.NewGuid();

        // The whole cascade and its events are one transaction. An event for every folder that goes, not one for the subtree:
        // each keeps its own version, so what another node did to one of them meanwhile is compared with that one.
        await folderRepo.InWriteTransactionAsync(async tx =>
        {
            // Read again under the write lock: a rename that came in meanwhile would leave the subfolders behind.
            if ((await folderRepo.GetActiveByPathUnscopedAsync(folder.Path, tx))?.Id != folderId)
                throw new InvalidOperationException($"Folder '{folder.Path}' changed while it was being deleted. Try again.");

            var identity = await nodeRepo.GetAsync();
            await folderRepo.DeleteTreeAsync(folderId, folder.Path, cascadeOpId, deletedAt, async (id, path) =>
            {
                var version = await eventLogger.LogFolderDeleteAsync(id, path, deletedAt, tx);
                // A host that logs no events gives no version: the deletion still comes after what is there.
                return version == default ? RowVersion.Of(clock.Tick(), identity?.NodeId) : version;
            }, tx);
        });
        eventLogger.SignalSync();
    }

    // Single source of truth in TreePathCanonicalizer — rejects "." / ".."
    // / control chars / double slashes so a User scoped to /Public cannot
    // create "/Public/../Admin/Whatever" (literal-string namespace
    // pollution) and a peer cannot push such paths via sync.
    private static string NormalizePath(string path) =>
        TreePathCanonicalizer.Canonicalize(path);

    // Walks descendants of `path` and refuses the operation if any are flagged
    // as remote mirror roots. Detaching a subscription via the Remote Accounts
    // page is the only sanctioned way to remove a mirror.
    private async Task EnsureNoRemoteDescendantsAsync(string path, string verb)
    {
        // GetAllActiveAsync ACL-filters its result (FilterFolders) for the ambient scope. A
        // remote-mirror descendant hidden from THIS caller by a deny rule would then be invisible
        // to the FirstOrDefault below, letting a rename/move/delete silently corrupt or orphan a
        // mirror subscription the caller merely cannot see. This check protects data integrity
        // (a mirror's stored MountPath must track reality), not the caller's own read access, so
        // it runs against the TRUE, unfiltered folder set — system scope bounded to this read.
        // Same scope-swap pattern as FolderRepository.EnsureExistsCoreAsync's ancestor-stub lookup.
        var all = await scopeHolder.RunAsSystemAsync(() => folderRepo.GetAllActiveAsync());

        var prefix = path.TrimEnd('/') + "/";
        var blocker = all.FirstOrDefault(f =>
            f.RemoteSubscriptionId.HasValue
            && f.Path.StartsWith(prefix, StringComparison.Ordinal));
        if (blocker != null)
        {
            throw new InvalidOperationException(
                $"Folder '{path}' cannot be {verb} because it contains a remote-mirror subtree at '{blocker.Path}'. Detach it first.");
        }
    }

    private static string? GetParentPath(string path)
    {
        if (path == "/") return null;
        var trimmed = path.TrimEnd('/');
        var idx = trimmed.LastIndexOf('/');
        return idx <= 0 ? null : trimmed[..idx];
    }

    private static string GetLastSegment(string path)
    {
        var trimmed = path.TrimEnd('/');
        var idx = trimmed.LastIndexOf('/');
        return idx < 0 ? trimmed.TrimStart('/') : trimmed[(idx + 1)..];
    }
}
