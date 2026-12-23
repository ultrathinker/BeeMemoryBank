// Folder ACL entry endpoints. ACL entries are node-local: they
// live only on this node and are not propagated via sync. See
// docs/architecture.md → Node Topology.

using BeeMemoryBank.Api.Helpers;
using BeeMemoryBank.Api.Models;
using BeeMemoryBank.Core.Interfaces;
using BeeMemoryBank.Core.Models;
using BeeMemoryBank.Core.Services;

namespace BeeMemoryBank.Api.Endpoints;

public static class RestrictionEndpoints
{
    public static void MapRestrictionEndpoints(this WebApplication app)
    {
        // Editing permissions is superadmin-only across the board, so the gate is declared on
        // the group instead of at the top of each handler.
        var userGroup = app.MapGroup("/api/restrictions/user").WithTags("Restrictions")
            .RequireInternalKey().RequireSuperadmin();
        // Same boundary /api/users, /api/roles and the role routes below enforce: an agent bearer
        // token must never be able to edit permissions, even when its owner is a superadmin.
        userGroup.AddEndpointFilter<RequireNonAgentFilter>();

        userGroup.MapGet("/{userId:int}", async (int userId, IFolderAclRepository repo, IFolderRepository folderRepo) =>
        {
            var entries = await repo.GetByUserIdAsync(userId);
            return Results.Ok(await FolderRuleViews.BuildAsync(entries.Select(e => ((IFolderRule)e, e.CreatedAt)), folderRepo));
        });

        // What the account itself says about the whole vault, beside what its role says: the dialog shows both, and asks before the last allow goes.
        userGroup.MapGet("/{userId:int}/access", async (int userId, IUserRepository userRepo, IRoleRepository roleRepo, IFolderAclRepository repo,
            IRoleAclRepository roleRules, IFolderRepository folderRepo, FolderAccessService folderAccess) =>
        {
            var user = await userRepo.GetByIdAsync(userId);
            if (user is null) return Results.Json(new ErrorResponse("User not found"), statusCode: 404);
            var role = await roleRepo.GetByNameAsync(user.Role);
            var rules = (await repo.GetByUserIdAsync(userId)).Select(e => (IFolderRule)e)
                .Concat(await roleRules.GetByRoleNameAsync(user.Role)).ToList();
            var (deny, _, _) = await folderAccess.GetFullAccessInfoAsync(userId);
            return Results.Ok(new
            {
                accessMode = user.AccessMode,
                roleAccessMode = role?.AccessMode ?? AccessModes.Listed,
                allowRules = await LiveAllowCountAsync(rules, folderRepo),
                seesNothing = deny.Contains("/")
            });
        });

        userGroup.MapPost("/{userId:int}/access", async (int userId, SetAccessModeRequest req, IUserRepository userRepo,
            FolderAccessService folderAccess, IAuditLogRepository audit, HttpContext ctx) =>
        {
            if (!AccessModes.IsValid(req.AccessMode))
                return Results.BadRequest(new ErrorResponse($"Access mode must be '{AccessModes.All}' or '{AccessModes.Listed}'."));
            var target = await userRepo.GetByIdAsync(userId);
            if (target is null) return Results.Json(new ErrorResponse("User not found"), statusCode: 404);
            if (target.Role == UserRoles.Superadmin)
                return Results.Json(new ErrorResponse("Superadmins always see the whole vault."), statusCode: 409);

            await folderAccess.SetUserAccessModeAsync(userId, req.AccessMode);
            await audit.LogAsync("user", userId.ToString(), "user_access_mode_changed", "web",
                req.AccessMode == AccessModes.All
                    ? $"User #{userId} was opened to the whole vault (allow rules removed) by user {RoleEndpoints.Actor(ctx)}"
                    : $"User #{userId} was limited to the listed folders by user {RoleEndpoints.Actor(ctx)}");
            return Results.NoContent();
        });

        userGroup.MapPost("/{userId:int}", async (int userId, AddAclEntryRequest req, IFolderAclRepository repo, IFolderRepository folderRepo, IUserRepository userRepo, FolderAccessService folderAccess, IAuditLogRepository audit, HttpContext ctx) =>
        {
            if (!TryParseEffect(req.Effect, out var effect))
                return Results.BadRequest(new ErrorResponse("Invalid effect. Use 'allow' or 'deny'."));

            var folder = await folderRepo.GetByIdAsync(req.FolderId);
            if (folder == null)
                return Results.Json(new ErrorResponse("Folder not found"), statusCode: 404);

            var target = await userRepo.GetByIdAsync(userId);
            if (target is null)
                return Results.Json(new ErrorResponse("User not found"), statusCode: 404);

            // Superadmins bypass every folder rule, so a row here would never be enforced — the
            // same reason rules are refused on the 'superadmin' role. Reads and deletes stay
            // open so an inert row left over from before a promotion can still be cleaned up.
            if (target.Role == UserRoles.Superadmin)
                return Results.Json(new ErrorResponse(
                    "Superadmins bypass all folder restrictions, so rules cannot be added for them. " +
                    "Give this person a different role first."), statusCode: 409);

            // Rules already on a custom-role user keep applying (what exists, applies — silently
            // inert rows are worse than visible ones), but new ones are refused: their
            // permissions are supposed to be readable off the role in one place.
            // Confirming an allow the person already had on a folder that was made again at its path is not a new rule.
            var confirming = effect == AclEffect.Allow && (await FolderRuleViews.BuildAsync(
                (await repo.GetByUserIdAsync(userId)).Select(e => ((IFolderRule)e, e.CreatedAt)), folderRepo)).Any(v => v.ConfirmFolderId == folder.Id);
            if (target.Role != UserRoles.User && !confirming)
                return Results.Json(new ErrorResponse(
                    $"This user's role is '{target.Role}'. Edit that role's folder rules instead — " +
                    "per-user rules are only for users on the built-in 'user' role."), statusCode: 409);

            // is_read_only is only meaningful for allow-entries; deny-entries ignore it.
            var isReadOnly = effect == AclEffect.Allow && req.IsReadOnly;
            var entry = new FolderAclEntry
            {
                UserId = userId,
                FolderId = req.FolderId,
                Effect = effect,
                IsReadOnly = isReadOnly,
                CreatedAt = DateTime.UtcNow
            };
            try
            {
                await repo.AddAsync(entry);
            }
            catch (Microsoft.Data.Sqlite.SqliteException ex) when (ex.SqliteErrorCode == 19)
            {
                return Results.Json(new ErrorResponse("ACL entry already exists"), statusCode: 409);
            }
            folderAccess.InvalidateCache(userId);
            await audit.LogAsync("user", userId.ToString(), "user_rule_added", "web",
                $"Rule {entry.Effect.ToString().ToLowerInvariant()}{(entry.IsReadOnly ? " (read-only)" : "")} on folder {folder.Path} added to user #{userId} by user {RoleEndpoints.Actor(ctx)}");
            return Results.Ok(new
            {
                entry.Id,
                folderId = entry.FolderId,
                folderPath = folder.Path,
                effect = entry.Effect.ToString().ToLowerInvariant(),
                isReadOnly = entry.IsReadOnly
            });
        });

        // Toggle is_read_only on an existing allow-entry.
        userGroup.MapPatch("/{userId:int}/{folderId:guid}", async (
            int userId,
            Guid folderId,
            UpdateAclReadOnlyRequest req,
            IFolderAclRepository repo,
            IFolderRepository folderRepo,
            FolderAccessService folderAccess,
            IAuditLogRepository audit,
            HttpContext ctx) =>
        {
            // Only allow-entries can be RO; deny-entries are unaffected.
            await repo.SetReadOnlyAsync(userId, folderId, AclEffect.Allow, req.IsReadOnly);
            folderAccess.InvalidateCache(userId);
            var changed = (await repo.GetByUserIdAsync(userId))
                .Where(e => e.FolderId == folderId && e.Effect == AclEffect.Allow && e.KeptPath is null).ToList();
            if (changed.Count > 0)
                await audit.LogAsync("user", userId.ToString(), "user_rule_changed", "web",
                    $"Rule on folder {await RulePathAsync(changed, folderId, folderRepo)} of user #{userId} " +
                    $"made {(req.IsReadOnly ? "read-only" : "read-write")} by user {RoleEndpoints.Actor(ctx)}");
            return Results.NoContent();
        });

        userGroup.MapDelete("/{userId:int}/{folderId:guid}", async (int userId, Guid folderId, IFolderAclRepository repo, IFolderRepository folderRepo,
            FolderAccessService folderAccess, IAuditLogRepository audit, HttpContext ctx) =>
        {
            // What goes is more than the rows of this folder (those earlier folders of its path left go too): compared before and after.
            var before = await repo.GetByUserIdAsync(userId);
            await repo.RemoveByUserAndFolderAsync(userId, folderId);
            folderAccess.InvalidateCache(userId);
            var after = (await repo.GetByUserIdAsync(userId)).Select(e => (e.FolderId, e.Effect, e.KeptPath)).ToHashSet();
            var removed = before.Where(e => !after.Contains((e.FolderId, e.Effect, e.KeptPath))).ToList();
            if (removed.Count > 0)
                await audit.LogAsync("user", userId.ToString(), "user_rule_removed", "web",
                    $"Rules ({string.Join(", ", removed.Select(e => e.Effect.ToString().ToLowerInvariant()))}) on folder " +
                    $"{await RulePathAsync(removed, folderId, folderRepo)} removed from user #{userId} by user {RoleEndpoints.Actor(ctx)}");
            return Results.NoContent();
        });

        // ---- role-scoped rules --------------------------------------------------------
        // Same shape as the user routes above (/api/restrictions/{type}/{id}) so the Web
        // folder-access dialog, which is already parameterised by type, drives both.
        var roleGroup = app.MapGroup("/api/restrictions/role").WithTags("Restrictions")
            .RequireInternalKey().RequireSuperadmin();
        roleGroup.AddEndpointFilter<RequireNonAgentFilter>();

        roleGroup.MapGet("/{roleName}", async (string roleName, RoleService roles, IFolderRepository folderRepo) =>
        {
            return await RoleEndpoints.TranslateAsync(async () =>
            {
                var rules = await roles.ListRulesAsync(roleName);
                var views = await FolderRuleViews.BuildAsync(rules.Select(r => ((IFolderRule)r.Entry, r.Entry.CreatedAt)), folderRepo);
                var canonicalName = rules.Count > 0 ? rules[0].Entry.RoleName : roleName;
                return Results.Ok(views.Select(v => new
                {
                    roleName = canonicalName,
                    folderId = v.FolderId,
                    folderPath = v.FolderPath,
                    effect = v.Effect,
                    isReadOnly = v.IsReadOnly,
                    createdAt = v.CreatedAt,
                    folderState = v.FolderState,
                    confirmFolderId = v.ConfirmFolderId
                }));
            });
        });

        roleGroup.MapGet("/{roleName}/access", async (string roleName, RoleService roles, IFolderRepository folderRepo) =>
        {
            return await RoleEndpoints.TranslateAsync(async () =>
            {
                var role = await roles.GetAsync(roleName) ?? throw new KeyNotFoundException($"Role '{roleName}' not found");
                var rules = await roles.ListRulesAsync(roleName);
                var allows = await LiveAllowCountAsync(rules.Select(r => (IFolderRule)r.Entry).ToList(), folderRepo);
                return Results.Ok(new
                {
                    accessMode = role.AccessMode,
                    roleAccessMode = role.AccessMode,
                    allowRules = allows,
                    seesNothing = role.AccessMode == AccessModes.Listed && allows == 0
                });
            });
        });

        roleGroup.MapPost("/{roleName}/access", async (string roleName, SetAccessModeRequest req, RoleService roles, IAuditLogRepository audit, HttpContext ctx) =>
        {
            return await RoleEndpoints.TranslateAsync(async () =>
            {
                await roles.SetAccessModeAsync(roleName, req.AccessMode);
                await audit.LogAsync("role", roleName, "role_access_mode_changed", "web",
                    req.AccessMode == AccessModes.All
                        ? $"Role '{roleName}' was opened to the whole vault (allow rules removed) by user {RoleEndpoints.Actor(ctx)}"
                        : $"Role '{roleName}' was limited to the listed folders by user {RoleEndpoints.Actor(ctx)}");
                return Results.NoContent();
            });
        });

        roleGroup.MapPost("/{roleName}", async (string roleName, AddAclEntryRequest req, RoleService roles, IFolderRepository folderRepo, IAuditLogRepository audit, HttpContext ctx) =>
        {
            if (!TryParseEffect(req.Effect, out var effect))
                return Results.BadRequest(new ErrorResponse("Invalid effect. Use 'allow' or 'deny'."));

            return await RoleEndpoints.TranslateAsync(async () =>
            {
                RoleAclEntry entry;
                try
                {
                    entry = await roles.AddRuleAsync(roleName, req.FolderId, effect, req.IsReadOnly);
                }
                catch (Microsoft.Data.Sqlite.SqliteException ex) when (ex.SqliteErrorCode == 19)
                {
                    // Lost the race against a concurrent identical add. RoleService pre-checks for
                    // this; only a simultaneous request reaches here.
                    return Results.Json(new ErrorResponse(
                        $"Role '{roleName}' already has a {req.Effect.ToLowerInvariant()} rule on that folder."),
                        statusCode: 409);
                }

                await audit.LogAsync("role", entry.RoleName, "role_rule_added", "web",
                    $"Rule {entry.Effect.ToString().ToLowerInvariant()} on folder {entry.FolderId} " +
                    $"added to role '{entry.RoleName}' by user {RoleEndpoints.Actor(ctx)}");
                // Same field set as the GET above: the Web client deserializes both into one DTO,
                // and a response missing folderPath/createdAt silently yields null/default there.
                var folder = await folderRepo.GetByIdAsync(entry.FolderId, includeDeleted: true);
                return Results.Ok(new
                {
                    roleName = entry.RoleName,
                    folderId = entry.FolderId,
                    folderPath = folder?.Path ?? "(deleted)",
                    effect = entry.Effect.ToString().ToLowerInvariant(),
                    isReadOnly = entry.IsReadOnly,
                    createdAt = entry.CreatedAt
                });
            });
        });

        roleGroup.MapPatch("/{roleName}/{folderId:guid}", async (string roleName, Guid folderId, UpdateAclReadOnlyRequest req, RoleService roles,
            IRoleAclRepository rules, IAuditLogRepository audit, HttpContext ctx) =>
        {
            return await RoleEndpoints.TranslateAsync(async () =>
            {
                await roles.SetRuleReadOnlyAsync(roleName, folderId, req.IsReadOnly);
                // Only an allow row of the folder can be switched; a rule kept by path stays as it is.
                if ((await rules.GetByRoleNameAsync(roleName)).Any(e => e.FolderId == folderId && e.Effect == AclEffect.Allow && e.KeptPath is null))
                    await audit.LogAsync("role", roleName, "role_rule_changed", "web",
                        $"Rule on folder {folderId} of role '{roleName}' made {(req.IsReadOnly ? "read-only" : "read-write")} by user {RoleEndpoints.Actor(ctx)}");
                return Results.NoContent();
            });
        });

        roleGroup.MapDelete("/{roleName}/{folderId:guid}", async (string roleName, Guid folderId, RoleService roles, IAuditLogRepository audit, HttpContext ctx) =>
        {
            return await RoleEndpoints.TranslateAsync(async () =>
            {
                await roles.RemoveRuleAsync(roleName, folderId);
                await audit.LogAsync("role", roleName, "role_rule_removed", "web",
                    $"Rule on folder {folderId} removed from role '{roleName}' by user {RoleEndpoints.Actor(ctx)}");
                return Results.NoContent();
            });
        });
    }

    /// <summary>Only the two effects there are: an allow and a deny (an enum parse would take a number too).</summary>
    private static bool TryParseEffect(string? value, out AclEffect effect)
    {
        effect = string.Equals(value, "deny", StringComparison.OrdinalIgnoreCase) ? AclEffect.Deny : AclEffect.Allow;
        return effect == AclEffect.Deny || string.Equals(value, "allow", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>How many of these rules show a folder today: an allow of a folder that is there.</summary>
    private static async Task<int> LiveAllowCountAsync(IReadOnlyList<IFolderRule> rules, IFolderRepository folders)
    {
        var count = 0;
        foreach (var rule in rules)
            if (rule.Effect == AclEffect.Allow && rule.KeptPath is null
                && await folders.GetByIdAsync(rule.FolderId, includeDeleted: true) is { Status: "A" })
                count++;
        return count;
    }

    private static async Task<string> RulePathAsync(IEnumerable<IFolderRule> rules, Guid folderId, IFolderRepository folders) =>
        rules.Select(r => r.KeptPath).FirstOrDefault(p => p is not null)
        ?? (await folders.GetByIdAsync(folderId, includeDeleted: true))?.Path
        ?? folderId.ToString();
}
