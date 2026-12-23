using System.Collections.Concurrent;
using BeeMemoryBank.Core.Interfaces;
using BeeMemoryBank.Core.Models;
using Microsoft.Extensions.DependencyInjection;

namespace BeeMemoryBank.Core.Services;

public class FolderAccessService
{
    private static readonly ConcurrentDictionary<string, (HashSet<string> denyPaths, HashSet<string> allowPaths, HashSet<string> readOnlyPaths, DateTime loadedAt)> _cache = new();
    private static readonly TimeSpan CacheTtl = TimeSpan.FromSeconds(60);

    // A rule set that was being read while something invalidated the cache may already be out of date: every invalidation moves the
    // generation of its database (or of all of them), and a set is stored only if neither moved since its reading started. The gate makes
    // "compare and store" and "move and remove" exclusive of each other.
    private static readonly object CacheGate = new();
    private static readonly Dictionary<string, long> DatabaseGenerations = new(StringComparer.Ordinal);
    private static long _generation;

    /// <summary>Deny prefix that blocks every path — <c>MatchesAnyPrefix</c> short-circuits on "/".</summary>
    private const string DenyEverything = "/";

    private readonly IServiceProvider _serviceProvider;

    public FolderAccessService(IServiceProvider serviceProvider)
    {
        _serviceProvider = serviceProvider;
    }

    /// <summary>
    /// Cache keys are namespaced by database. The dictionary is process-wide static (it has to
    /// outlive the scoped service instances that read it), while user ids restart at 1 in every
    /// database — so without this prefix two vaults open in one process would answer for each
    /// other's users. Production runs one vault per process; the test suite does not.
    /// </summary>
    private string CacheKeyPrefix =>
        _serviceProvider.GetService<IDbConnectionFactory>()?.DatabaseId ?? "default";

    private string UserCacheKey(int userId) => $"{CacheKeyPrefix}|u:{userId}";

    public async Task<(HashSet<string> denyPaths, HashSet<string> allowPaths)> GetAccessInfoAsync(int? userId, int? agentId = null)
    {
        var (deny, allow, _) = await GetFullAccessInfoAsync(userId);
        return (deny, allow);
    }

    /// <summary>
    /// Resolves the caller's effective folder rules: the union of the rules attached to their
    /// role and their own per-user rules. Deny-wins prefix matching then runs unchanged over the
    /// merged sets (see <see cref="IsAccessDenied"/>), so a role deny can never be widened by a
    /// per-user allow, and a read-only marking from either source sticks.
    /// <para>
    /// Roles do NOT inherit from one another: a user's role rules come from exactly their own
    /// role. Superadmins bypass folder rules entirely and resolve to empty sets.
    /// </para>
    /// </summary>
    public async Task<(HashSet<string> denyPaths, HashSet<string> allowPaths, HashSet<string> readOnlyPaths)> GetFullAccessInfoAsync(int? userId)
    {
        if (userId is null)
        {
            // Fail closed. "No user id" means an agent whose owner could not be resolved, or no
            // authenticated identity at all — CallerScopeMiddleware already decided both of those
            // deny everything, and the endpoints that call this directly (ArticleEndpoints,
            // TreeEndpoints, CopyEndpoints, …) bypass the middleware's scope and use these sets
            // raw. Empty sets would mean "no restrictions" to IsAccessDenied, i.e. full vault
            // access for a caller we could not identify.
            return (DenyAllSet(), [], []);
        }

        var cacheKey = UserCacheKey(userId.Value);

        if (_cache.TryGetValue(cacheKey, out var cached) && DateTime.UtcNow - cached.loadedAt < CacheTtl)
            return (cached.denyPaths, cached.allowPaths, cached.readOnlyPaths);

        var database = CacheKeyPrefix;
        (long, long) generation;
        lock (CacheGate) generation = GenerationOf(database);

        var userRepo = _serviceProvider.GetRequiredService<IUserRepository>();
        var repo = _serviceProvider.GetRequiredService<IFolderAclRepository>();
        var roleRepo = _serviceProvider.GetRequiredService<IRoleRepository>();
        var roleAclRepo = _serviceProvider.GetRequiredService<IRoleAclRepository>();
        var folderRepo = _serviceProvider.GetRequiredService<IFolderRepository>();

        var denyPaths = new HashSet<string>(StringComparer.Ordinal);
        var allowPaths = new HashSet<string>(StringComparer.Ordinal);
        var readOnlyPaths = new HashSet<string>(StringComparer.Ordinal);

        var holder = _serviceProvider.GetRequiredService<CallerScopeHolder>();
        await holder.RunAsSystemAsync(async () =>
        {
            var user = await userRepo.GetByIdAsync(userId.Value);

            if (user is null)
            {
                // Deactivated or deleted underneath us. Fail closed rather than falling through
                // to "no rows found, therefore no restrictions".
                denyPaths.Add(DenyEverything);
            }
            else if (user.Role == UserRoles.Superadmin)
            {
                // Superadmins bypass folder rules everywhere (HttpCallerScope.IsSuperadmin, and
                // every direct caller of this method gates on isSuperadmin first). Resolving to
                // empty sets keeps that true even if stale per-user rows survived a promotion.
            }
            else
            {
                var role = await roleRepo.GetByNameAsync(user.Role);
                if (role is null)
                {
                    // tbl_user.role names a role that no longer exists. RoleService refuses to
                    // delete a role anyone still holds, so this should be unreachable — but if
                    // the row is ever lost, the safe reading of "unknown policy" is "no access",
                    // matching DenyAllScope and the unresolvable-agent branch of
                    // CallerScopeMiddleware.
                    denyPaths.Add(DenyEverything);
                }
                else
                {
                    var rules = new List<IFolderRule>(await roleAclRepo.GetByRoleNameAsync(role.Name));
                    rules.AddRange(await repo.GetByUserIdAsync(userId.Value));

                    // Listed by the role or by the person: with no allow left, nothing is visible. Losing a rule never widens what is seen.
                    var sets = await FolderRuleResolver.ResolveAsync(rules,
                        role.AccessMode == AccessModes.Listed || user.AccessMode == AccessModes.Listed,
                        id => folderRepo.GetByIdAsync(id, includeDeleted: true));
                    denyPaths.UnionWith(sets.Deny);
                    allowPaths.UnionWith(sets.Allow);
                    readOnlyPaths.UnionWith(sets.ReadOnly);
                }
            }
        });

        lock (CacheGate)
            if (GenerationOf(database) == generation)
                _cache[cacheKey] = (denyPaths, allowPaths, readOnlyPaths, DateTime.UtcNow);
        return (denyPaths, allowPaths, readOnlyPaths);
    }

    private static HashSet<string> DenyAllSet() =>
        new(StringComparer.Ordinal) { DenyEverything };

    public static bool IsAccessDenied(HashSet<string> denyPaths, HashSet<string> allowPaths, string? treePath)
    {
        if (string.IsNullOrEmpty(treePath))
            return true;

        // 1. Deny wins: if path matches any deny prefix → denied
        if (MatchesAnyPrefix(treePath, denyPaths))
            return true;

        // 2. No allow list → no whitelist (a restricted person with none has a deny on "/" already, see FolderRuleResolver)
        if (allowPaths.Count == 0)
            return false;

        // 3. Allow list is non-empty: path must match an allow prefix
        return !MatchesAnyPrefix(treePath, allowPaths);
    }

    // True when any write operation (create/update/delete/move/rename) on
    // treePath should be refused for this caller. Reuses IsAccessDenied as
    // the floor: anything denied for read is also denied for write. On top,
    // matching an allow-row with is_read_only=1 also yields "write denied".
    public static bool IsWriteDenied(
        HashSet<string> denyPaths,
        HashSet<string> allowPaths,
        HashSet<string> readOnlyPaths,
        string? treePath)
    {
        if (IsAccessDenied(denyPaths, allowPaths, treePath))
            return true;
        if (string.IsNullOrEmpty(treePath))
            return true;
        return MatchesAnyPrefix(treePath, readOnlyPaths);
    }

    // True when treePath matches an allow-with-is_read_only=1 entry.
    // Used together with IsAccessDenied so endpoints can return a distinct
    // "read-only" error message instead of generic "no permission".
    public static bool IsReadOnlyForCaller(HashSet<string> readOnlyPaths, string? treePath)
    {
        if (string.IsNullOrEmpty(treePath))
            return false;
        return MatchesAnyPrefix(treePath, readOnlyPaths);
    }

    private static bool MatchesAnyPrefix(string treePath, HashSet<string> prefixes)
    {
        foreach (var prefix in prefixes)
        {
            if (treePath.Equals(prefix, StringComparison.Ordinal))
                return true;
            if (prefix == "/")
                return true;
            if (treePath.StartsWith(prefix + "/", StringComparison.Ordinal))
                return true;
        }
        return false;
    }

    public void InvalidateCache(int? userId)
    {
        if (userId is null) return;
        var database = CacheKeyPrefix;
        var key = UserCacheKey(userId.Value);
        lock (CacheGate)
        {
            DatabaseGenerations[database] = GenerationOf(database).Item2 + 1;
            _cache.TryRemove(key, out _);
        }
    }

    // Under CacheGate.
    private static (long, long) GenerationOf(string database) => (_generation, DatabaseGenerations.GetValueOrDefault(database));

    /// <summary>
    /// Drops every cached entry of one database. The repository that writes folder rows calls it for every change of a folder's state or
    /// path: an allow grants only while its folder is there, so a deletion, a revival, a creation or a rename changes what rules mean, for
    /// people whose rules do not even name the folder.
    /// </summary>
    public static void InvalidateDatabase(string databaseId)
    {
        var prefix = databaseId + "|";
        lock (CacheGate)
        {
            DatabaseGenerations[databaseId] = GenerationOf(databaseId).Item2 + 1;
            foreach (var key in _cache.Keys)
                if (key.StartsWith(prefix, StringComparison.Ordinal))
                    _cache.TryRemove(key, out _);
        }
    }

    /// <summary>The explicit choice of what a person may see (<see cref="AccessModes"/>), in force at once.</summary>
    public async Task SetUserAccessModeAsync(int userId, string accessMode)
    {
        await _serviceProvider.GetRequiredService<IFolderAclRepository>().SetAccessModeAsync(userId, accessMode);
        InvalidateCache(userId);
    }

    /// <summary>
    /// Drops the cached rules of every active user holding this role. Editing a role's folder
    /// rules has to reach N users, and the cache is keyed per user — without this fan-out the
    /// change would take up to <see cref="CacheTtl"/> to appear, which is a security bug in the
    /// tightening direction and a support ticket in the loosening one.
    /// </summary>
    public async Task InvalidateRoleAsync(string roleName)
    {
        var userRepo = _serviceProvider.GetRequiredService<IUserRepository>();
        foreach (var userId in await userRepo.GetUserIdsByRoleAsync(roleName))
            InvalidateCache(userId);
    }

    public async Task InvalidateCacheForFolderAsync(Guid folderId)
        => await InvalidateCacheForFoldersAsync([folderId]);

    /// <summary>
    /// Invalidates everyone whose rules mention any of these folders — both users with a direct
    /// per-user row and users holding a role that has a row. Called when folders are moved,
    /// renamed or deleted, since the cached sets hold resolved PATHS, not folder ids.
    /// </summary>
    public async Task InvalidateCacheForFoldersAsync(IEnumerable<Guid> folderIds)
    {
        var repo = _serviceProvider.GetRequiredService<IFolderAclRepository>();
        var roleAclRepo = _serviceProvider.GetRequiredService<IRoleAclRepository>();
        var userRepo = _serviceProvider.GetRequiredService<IUserRepository>();

        var userIds = new HashSet<int>();
        var roleNames = new HashSet<string>(StringComparer.Ordinal);

        foreach (var folderId in folderIds)
        {
            foreach (var id in await repo.GetUserIdsByFolderIdAsync(folderId))
                userIds.Add(id);
            foreach (var roleName in await roleAclRepo.GetRoleNamesByFolderIdAsync(folderId))
                roleNames.Add(roleName);
        }

        foreach (var roleName in roleNames)
            foreach (var id in await userRepo.GetUserIdsByRoleAsync(roleName))
                userIds.Add(id);

        foreach (var userId in userIds)
            InvalidateCache(userId);
    }

    /// <summary>
    /// Clears every cached entry, for every database. Used where the affected set is unknown or
    /// where the database itself was replaced wholesale — a node reset, a snapshot restore, a
    /// bulk import. Both of those reuse user ids starting from 1 under an unchanged database
    /// path, so the per-database key namespacing does NOT protect against them.
    /// <para>
    /// Static because it touches no instance state, which lets the singleton
    /// <c>SnapshotService</c> call it — injecting the scoped service into a singleton would
    /// fail scope validation.
    /// </para>
    /// <para>
    /// Never call this from a test fixture: it reaches into whatever other test class is running
    /// in parallel.
    /// </para>
    /// </summary>
    public static void InvalidateAll()
    {
        lock (CacheGate)
        {
            _generation++;
            _cache.Clear();
        }
    }

    public static List<Article> FilterArticles(List<Article> articles, HashSet<string> denyPaths, HashSet<string> allowPaths)
    {
        if (denyPaths.Count == 0 && allowPaths.Count == 0)
            return articles;

        return articles.Where(a => !IsAccessDenied(denyPaths, allowPaths, a.TreePath)).ToList();
    }

    public static List<Folder> FilterFolders(List<Folder> folders, HashSet<string> denyPaths, HashSet<string> allowPaths)
    {
        if (denyPaths.Count == 0 && allowPaths.Count == 0)
            return folders;

        return folders.Where(f => !IsAccessDenied(denyPaths, allowPaths, f.Path)).ToList();
    }

    // Returns the set of ancestor paths of each allowed path.
    // E.g. {"/Work/Project2"} → {"/", "/Work"}.
    // Ancestors are shown as empty navigation stubs in the folder tree so the user
    // can walk down to their allowed subtree without exposing sibling folders.
    public static HashSet<string> ComputeAncestors(HashSet<string> allowedPaths)
    {
        var ancestors = new HashSet<string>(StringComparer.Ordinal) { "/" };
        foreach (var path in allowedPaths)
        {
            if (string.IsNullOrEmpty(path) || path == "/") continue;
            var trimmed = path.TrimEnd('/');
            var idx = trimmed.IndexOf('/', 1);
            while (idx > 0)
            {
                ancestors.Add(trimmed[..idx]);
                idx = trimmed.IndexOf('/', idx + 1);
            }
        }
        return ancestors;
    }

    /// <summary>
    /// SQL translation of <see cref="IsAccessDenied"/>'s negation (i.e. "this row is visible"),
    /// built entirely from the same <paramref name="denyPaths"/>/<paramref name="allowPaths"/>
    /// sets <see cref="IsAccessDenied"/> reads — see <see cref="ICallerScope.BuildReadAclPredicate"/>
    /// for the full contract (null return, param-prefix namespacing, read-only exclusion).
    ///
    /// <para>
    /// A prefix of exactly "/" is <see cref="MatchesAnyPrefix"/>'s own universal-match special
    /// case (matches EVERY path, not just paths under "/") — mirrored here by short-circuiting
    /// instead of emitting a LIKE pattern for it: a deny row of "/" makes the whole predicate an
    /// unconditional "1 = 0" (deny always wins, no allow row can override it); an allow row of "/"
    /// makes the allow side unconditionally satisfied, i.e. treated as if allowPaths were empty.
    /// </para>
    /// </summary>
    public static AclSqlPredicate? BuildReadAclPredicate(
        HashSet<string> denyPaths, HashSet<string> allowPaths, string pathExpr, string paramPrefix)
    {
        if (denyPaths.Count == 0 && allowPaths.Count == 0)
            return null; // matches FilterArticles/FilterFolders' own early return: no restriction at all.

        if (denyPaths.Any(p => p == "/"))
            return new AclSqlPredicate("1 = 0", new Dictionary<string, object?>());

        var parameters = new Dictionary<string, object?>();
        var denyClause = BuildPrefixMatchClause(denyPaths, pathExpr, paramPrefix + "d", parameters);

        var allowIsUniversal = allowPaths.Any(p => p == "/");
        var allowClause = (allowPaths.Count > 0 && !allowIsUniversal)
            ? BuildPrefixMatchClause(allowPaths, pathExpr, paramPrefix + "a", parameters)
            : null;

        var parts = new List<string>();
        if (denyClause != null) parts.Add($"NOT ({denyClause})");
        if (allowClause != null) parts.Add($"({allowClause})");

        if (parts.Count == 0) return null; // both sides ended up unconditional -- no restriction.

        return new AclSqlPredicate(string.Join(" AND ", parts), parameters);
    }

    /// <summary>
    /// FOLDER-specific variant of <see cref="BuildReadAclPredicate"/>: also matches an ancestor
    /// "stub" of an allowed subtree, mirroring <see cref="ICallerScope.IsNavigable"/> /
    /// <see cref="FilterFolders"/> exactly — see <see cref="ICallerScope.BuildFolderVisibilityPredicate"/>.
    /// </summary>
    public static AclSqlPredicate? BuildFolderVisibilityPredicate(
        HashSet<string> denyPaths, HashSet<string> allowPaths, string pathExpr, string paramPrefix)
    {
        var aclPredicate = BuildReadAclPredicate(denyPaths, allowPaths, pathExpr, paramPrefix);

        // Ancestor stubs only ever exist when there is an allow-list to compute them from (see
        // HttpCallerScope's own _ancestors field) -- without one, this collapses to the plain ACL
        // predicate, same as IsNavigable does when _ancestors is empty.
        if (allowPaths.Count == 0)
            return aclPredicate;

        var ancestors = ComputeAncestors(allowPaths);
        if (ancestors.Count == 0)
            return aclPredicate;

        // aclPredicate is null here only when BOTH sides ended up unconditional (allowPaths'
        // only entry is "/" and denyPaths is empty) -- i.e. genuinely unrestricted, matching
        // IsAccessDenied's own always-false result in that case, so there is nothing an ancestor
        // clause could add. Keep returning null (no filter at all) rather than needlessly
        // widening it.
        if (aclPredicate == null)
            return null;

        var parameters = new Dictionary<string, object?>(aclPredicate.Parameters);
        var ancestorTerms = new List<string>();
        var i = 0;
        foreach (var ancestor in ancestors)
        {
            var name = $"{paramPrefix}anc{i}";
            parameters[name] = ancestor;
            // Exact BINARY match -- the same ordinal comparison IsNavigable makes.
            ancestorTerms.Add($"{pathExpr} = @{name}");
            i++;
        }

        return new AclSqlPredicate($"(({aclPredicate.Sql}) OR ({string.Join(" OR ", ancestorTerms)}))", parameters);
    }

    private static string? BuildPrefixMatchClause(
        HashSet<string> prefixes, string pathExpr, string paramPrefix, Dictionary<string, object?> parameters)
    {
        if (prefixes.Count == 0) return null;

        var terms = new List<string>();
        var i = 0;
        foreach (var prefix in prefixes)
        {
            // The universal "/" prefix is handled by the caller before this is ever reached (it
            // collapses the whole clause to unconditional true/false in one direction) -- a
            // literal "/" here would otherwise need its own LIKE pattern for "descendant of root",
            // which is a much narrower (wrong) test than "matches everything".
            if (prefix == "/") continue;

            var exactParam = $"{paramPrefix}{i}";
            var loParam = $"{paramPrefix}{i}_lo";
            var hiParam = $"{paramPrefix}{i}_hi";
            var trimmed = prefix.TrimEnd('/');
            parameters[exactParam] = prefix;
            // "Descendant of prefix" as a BINARY range: every path starting with "prefix/" sorts in
            // ["prefix/", "prefix0"), because '0' is the byte right after '/'. That is an exact,
            // case-sensitive test -- the same ordinal comparison MatchesAnyPrefix makes, for every
            // script. (LIKE and NOCASE fold ASCII only, so a case-insensitive SQL test could never
            // agree with the in-memory one on non-Latin paths.) It also needs no LIKE escaping.
            parameters[loParam] = trimmed + "/";
            parameters[hiParam] = trimmed + "0";
            terms.Add($"({pathExpr} = @{exactParam} OR ({pathExpr} >= @{loParam} AND {pathExpr} < @{hiParam}))");
            i++;
        }

        return terms.Count == 0 ? null : string.Join(" OR ", terms);
    }
}
