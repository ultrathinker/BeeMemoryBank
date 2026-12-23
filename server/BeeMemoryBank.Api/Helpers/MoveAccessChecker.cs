using BeeMemoryBank.Core.Interfaces;
using BeeMemoryBank.Core.Models;
using BeeMemoryBank.Core.Services;

namespace BeeMemoryBank.Api.Helpers;

/// <summary>
/// Checks whether moving an article from one folder to another grants read access to any active
/// non-superadmin user that previously could not read it, using the same rules as
/// <see cref="FolderAccessService"/>. Never exposes names to non-superadmin callers.
/// </summary>
internal static class MoveAccessChecker
{
    public static async Task<bool> WidensAccessAsync(
        string fromPath,
        string toPath,
        IServiceProvider services)
    {
        var canonicalFrom = TreePathCanonicalizer.TryCanonicalize(fromPath) ?? "/";
        var canonicalTo = TreePathCanonicalizer.TryCanonicalize(toPath);
        if (canonicalTo is null || string.Equals(canonicalFrom, canonicalTo, StringComparison.Ordinal))
            return false;

        var holder = services.GetRequiredService<CallerScopeHolder>();
        var widens = false;

        await holder.RunAsSystemAsync(async () =>
        {
            var userRepo = services.GetRequiredService<IUserRepository>();
            var roleRepo = services.GetRequiredService<IRoleRepository>();
            var roleAclRepo = services.GetRequiredService<IRoleAclRepository>();
            var userAclRepo = services.GetRequiredService<IFolderAclRepository>();
            var folderRepo = services.GetRequiredService<IFolderRepository>();

            var folderCache = new Dictionary<Guid, Folder?>();
            async Task<Folder?> ResolveFolderAsync(Guid folderId)
            {
                if (folderCache.TryGetValue(folderId, out var cached)) return cached;
                return folderCache[folderId] = await folderRepo.GetByIdAsync(folderId, includeDeleted: true);
            }

            var rolesByName = (await roleRepo.ListAsync())
                .Where(r => !string.Equals(r.Name, UserRoles.Superadmin, StringComparison.OrdinalIgnoreCase))
                .ToDictionary(r => r.Name, StringComparer.OrdinalIgnoreCase);

            var roleRules = new Dictionary<string, List<IFolderRule>>(StringComparer.OrdinalIgnoreCase);
            foreach (var role in rolesByName.Values)
                roleRules[role.Name] = [.. await roleAclRepo.GetByRoleNameAsync(role.Name)];

            var users = (await userRepo.ListActiveAsync())
                .Where(u => u.Role != UserRoles.Superadmin);
            foreach (var user in users)
            {
                if (!rolesByName.TryGetValue(user.Role, out var role)) continue; // missing role fails closed

                var rules = new List<IFolderRule>(roleRules[role.Name]);
                rules.AddRange(await userAclRepo.GetByUserIdAsync(user.Id));
                var sets = await FolderRuleResolver.ResolveAsync(
                    rules,
                    role.AccessMode == AccessModes.Listed || user.AccessMode == AccessModes.Listed,
                    ResolveFolderAsync);

                var before = !FolderAccessService.IsAccessDenied(sets.Deny, sets.Allow, canonicalFrom);
                var after = !FolderAccessService.IsAccessDenied(sets.Deny, sets.Allow, canonicalTo);
                if (!before && after)
                {
                    widens = true;
                    return;
                }
            }
        });

        return widens;
    }
}
