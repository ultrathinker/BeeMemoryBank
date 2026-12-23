using BeeMemoryBank.Core.Models;

namespace BeeMemoryBank.Core.Interfaces;

public interface IFolderAclRepository
{
    Task<List<FolderAclEntry>> GetByUserIdAsync(int userId);
    Task AddAsync(FolderAclEntry entry);
    /// <summary>
    /// Removes the person's rules of this folder. For a folder that is there, also what rules of earlier folders at its path left behind
    /// (they apply to it); for a deleted folder, only its own.
    /// </summary>
    Task RemoveByUserAndFolderAsync(int userId, Guid folderId);
    Task<List<int>> GetUserIdsByFolderIdAsync(Guid folderId);
    Task SetReadOnlyAsync(int userId, Guid folderId, AclEffect effect, bool isReadOnly);

    /// <summary>
    /// Every per-user rule on a live folder, for active non-superadmin users only, with the user's
    /// name and the folder's current path resolved by the same query (one round trip, no per-row
    /// lookups). Feeds the folder-marks overview; see <see cref="FolderAclMarkRow"/> for what is
    /// left out and why.
    /// </summary>
    Task<List<FolderAclMarkRow>> ListMarkRowsAsync();

    /// <summary>
    /// The explicit choice of what a person may see (<see cref="AccessModes"/>). <see cref="AccessModes.All"/> removes every allow rule of the
    /// person, the read-only ones too (deny rules stay); <see cref="AccessModes.Listed"/> changes no rule.
    /// </summary>
    Task SetAccessModeAsync(int userId, string accessMode);
}
