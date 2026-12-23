using BeeMemoryBank.Core.Interfaces;
using BeeMemoryBank.Core.Models;
using BeeMemoryBank.Core.Services;
using Dapper;

namespace BeeMemoryBank.Api.Dream;

/// <summary>
/// Computes which active non-superadmin people and roles start or stop seeing the note(s) of a move advice before
/// Apply runs, with the same calculation as <see cref="FolderAccessService"/> (<see cref="FolderRuleResolver"/>): role rules and
/// per-user rules together, the access mode of both, superadmins unrestricted, and missing roles failing closed.
/// </summary>
internal static class DreamMoveAccess
{
    public static async Task<IReadOnlyList<DreamAdviceDto>> AttachAsync(
        IReadOnlyList<DreamAdviceRecord> records,
        IReadOnlyList<DreamAdviceDto> dtos,
        IServiceProvider services)
    {
        var targets = new List<(int Index, DreamAdviceRecord Record, string ToPath, IReadOnlyList<Guid> ArticleIds)>();
        var allArticleIds = new HashSet<Guid>();
        for (var i = 0; i < records.Count && i < dtos.Count; i++)
        {
            var r = records[i];
            if (r.Status != DreamAdviceStatus.New || r.ApplyMode != DreamApplyMode.Code) continue;
            var action = r.Payload.Action;
            if (action.Type is not (DreamActionType.MoveArticle or DreamActionType.MoveArticles)) continue;
            if (TreePathCanonicalizer.TryCanonicalize(action.ToPath) is not { } toPath) continue;

            var ids = action.Type == DreamActionType.MoveArticle
                ? (action.ArticleId is { } id ? [id] : Array.Empty<Guid>())
                : (action.ArticleIds ?? []).Distinct().ToArray();
            if (ids.Length == 0) continue;

            targets.Add((i, r, toPath, ids));
            foreach (var articleId in ids) allArticleIds.Add(articleId);
        }

        if (targets.Count == 0) return dtos;

        var holder = services.GetRequiredService<CallerScopeHolder>();
        var result = dtos.ToList();

        await holder.RunAsSystemAsync(async () =>
        {
            var db = services.GetRequiredService<IDbConnectionFactory>();
            var userRepo = services.GetRequiredService<IUserRepository>();
            var roleRepo = services.GetRequiredService<IRoleRepository>();
            var roleAclRepo = services.GetRequiredService<IRoleAclRepository>();
            var userAclRepo = services.GetRequiredService<IFolderAclRepository>();
            var folderRepo = services.GetRequiredService<IFolderRepository>();

            var articlePaths = await LoadArticlePathsAsync(db, allArticleIds);
            var folders = new Dictionary<Guid, Folder?>();

            async Task<Folder?> FolderAsync(Guid folderId)
            {
                if (folders.TryGetValue(folderId, out var cached)) return cached;
                return folders[folderId] = await folderRepo.GetByIdAsync(folderId, includeDeleted: true);
            }

            var roles = (await roleRepo.ListAsync())
                .Where(r => !string.Equals(r.Name, UserRoles.Superadmin, StringComparison.OrdinalIgnoreCase))
                .ToList();

            var roleRules = new Dictionary<string, (Role Role, List<RoleAclEntry> Rules)>(StringComparer.OrdinalIgnoreCase);
            var effectiveRoles = new List<(Role Role, HashSet<string> Deny, HashSet<string> Allow)>(roles.Count);
            foreach (var role in roles)
            {
                var rules = await roleAclRepo.GetByRoleNameAsync(role.Name);
                roleRules[role.Name] = (role, rules);
                var sets = await FolderRuleResolver.ResolveAsync(rules, role.AccessMode == AccessModes.Listed, FolderAsync);
                effectiveRoles.Add((role, sets.Deny, sets.Allow));
            }

            var users = (await userRepo.ListActiveAsync())
                .Where(u => u.Role != UserRoles.Superadmin)
                .ToList();

            var effectiveUsers = new List<(User User, string Name, HashSet<string> Deny, HashSet<string> Allow)>();
            foreach (var user in users)
            {
                if (!roleRules.TryGetValue(user.Role, out var roleEntry)) continue; // missing role fails closed: sees nothing before or after

                var rules = new List<IFolderRule>(roleEntry.Rules);
                rules.AddRange(await userAclRepo.GetByUserIdAsync(user.Id));
                var sets = await FolderRuleResolver.ResolveAsync(rules,
                    roleEntry.Role.AccessMode == AccessModes.Listed || user.AccessMode == AccessModes.Listed, FolderAsync);

                var display = string.IsNullOrWhiteSpace(user.DisplayName) ? user.Username : user.DisplayName;
                effectiveUsers.Add((user, display, sets.Deny, sets.Allow));
            }

            foreach (var (index, _, toPath, articleIds) in targets)
            {
                var fromPaths = articleIds
                    .Select(id => articlePaths.GetValueOrDefault(id))
                    .Where(p => p is not null)
                    .Select(p => p!)
                    .Distinct(StringComparer.Ordinal)
                    .OrderBy(p => p, StringComparer.Ordinal)
                    .ToList();

                var changes = new List<DreamMoveAccessChange>();
                foreach (var fromPath in fromPaths)
                {
                    if (string.Equals(fromPath, toPath, StringComparison.Ordinal)) continue;

                    var gainedRoles = new List<DreamAccessRole>();
                    var lostRoles = new List<DreamAccessRole>();
                    foreach (var (role, deny, allow) in effectiveRoles)
                    {
                        var before = !FolderAccessService.IsAccessDenied(deny, allow, fromPath);
                        var after = !FolderAccessService.IsAccessDenied(deny, allow, toPath);
                        if (!before && after) gainedRoles.Add(new DreamAccessRole(role.Name, string.IsNullOrWhiteSpace(role.DisplayName) ? role.Name : role.DisplayName));
                        else if (before && !after) lostRoles.Add(new DreamAccessRole(role.Name, string.IsNullOrWhiteSpace(role.DisplayName) ? role.Name : role.DisplayName));
                    }

                    var gainedUsers = new List<DreamAccessSubject>();
                    var lostUsers = new List<DreamAccessSubject>();
                    foreach (var (user, name, deny, allow) in effectiveUsers)
                    {
                        var before = !FolderAccessService.IsAccessDenied(deny, allow, fromPath);
                        var after = !FolderAccessService.IsAccessDenied(deny, allow, toPath);
                        if (!before && after) gainedUsers.Add(new DreamAccessSubject(user.Id, name));
                        else if (before && !after) lostUsers.Add(new DreamAccessSubject(user.Id, name));
                    }

                    gainedRoles.Sort((a, b) => StringComparer.OrdinalIgnoreCase.Compare(a.DisplayName, b.DisplayName));
                    lostRoles.Sort((a, b) => StringComparer.OrdinalIgnoreCase.Compare(a.DisplayName, b.DisplayName));
                    gainedUsers.Sort((a, b) =>
                    {
                        var cmp = StringComparer.OrdinalIgnoreCase.Compare(a.Name, b.Name);
                        return cmp != 0 ? cmp : a.Id.CompareTo(b.Id);
                    });
                    lostUsers.Sort((a, b) =>
                    {
                        var cmp = StringComparer.OrdinalIgnoreCase.Compare(a.Name, b.Name);
                        return cmp != 0 ? cmp : a.Id.CompareTo(b.Id);
                    });

                    if (gainedRoles.Count > 0 || lostRoles.Count > 0 || gainedUsers.Count > 0 || lostUsers.Count > 0)
                        changes.Add(new DreamMoveAccessChange(fromPath, toPath, gainedUsers, lostUsers, gainedRoles, lostRoles));
                }

                result[index] = result[index] with { MoveAccess = changes };
            }
        });

        return result;
    }

    private static async Task<Dictionary<Guid, string>> LoadArticlePathsAsync(IDbConnectionFactory db, IReadOnlyCollection<Guid> articleIds)
    {
        var paths = new Dictionary<Guid, string>();
        using var conn = db.CreateConnection();
        foreach (var batch in articleIds.Chunk(250))
        {
            var spellings = batch.SelectMany(id => new[] { id.ToString("D"), id.ToString("D").ToUpperInvariant() }).ToArray();
            var rows = await conn.QueryAsync<(string Id, string TreePath)>(
                """
                SELECT a.id AS Id, COALESCE(f.path, '/') AS TreePath
                FROM tbl_article a LEFT JOIN tbl_folder f ON f.id = a.folder_id
                WHERE a.status = 'A' AND a.id IN @spellings
                """, new { spellings });
            foreach (var (idText, treePath) in rows)
                if (Guid.TryParse(idText, out var id))
                    paths[id] = treePath;
        }
        return paths;
    }
}
