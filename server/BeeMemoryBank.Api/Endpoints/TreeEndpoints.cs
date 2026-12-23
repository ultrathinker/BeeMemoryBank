using BeeMemoryBank.Api.Helpers;
using BeeMemoryBank.Api.Models;
using BeeMemoryBank.Core.Interfaces;
using BeeMemoryBank.Core.Models;
using BeeMemoryBank.Core.Services;

namespace BeeMemoryBank.Api.Endpoints;

public static class TreeEndpoints
{
    /// <summary>
    /// The two answers the folder marks are drawn from depend on WHO asks (the caller's own read-only folders, or the
    /// superadmin's overview of other people's rights). They must never be stored by the browser or a cache and replayed to
    /// whoever signs in next in the same browser. First in the filter chain, so the refusals carry it too; the Web proxy
    /// relays <c>Cache-Control</c> from the API.
    /// </summary>
    private static ValueTask<object?> NoStore(EndpointFilterInvocationContext context, EndpointFilterDelegate next)
    {
        context.HttpContext.Response.Headers.CacheControl = "no-store";
        return next(context);
    }

    public static void MapTreeEndpoints(this WebApplication app)
    {
        app.MapGet("/api/tree", async (HttpContext ctx, TreeService svc, CallerScopeHolder scopeHolder) =>
        {

            // Folders come from FolderRepository already filtered by ambient scope
            // to the navigable set (readable paths + ancestor stubs for AllowList).
            // TreeService builds the parent→children map from that set, so for an
            // AllowList user with "/Work/Project2" the tree correctly contains
            //   "/"                -> ["/Work"]      (ancestor stub)
            //   "/Work"            -> ["/Work/Project2"]   (ancestor stub, siblings hidden)
            //   "/Work/Project2"   -> [...]          (fully readable)
            var tree = await svc.GetTreeAsync();

            // Defence-in-depth: drop any key/child that is not navigable (should already be filtered).
            var scope = scopeHolder.Scope;
            if (!scope.IsSuperadmin)
            {
                var keysToRemove = tree.Keys.Where(k => !scope.IsNavigable(k)).ToList();
                foreach (var key in keysToRemove)
                    tree.Remove(key);

                foreach (var entry in tree)
                    entry.Value.RemoveAll(child => !scope.IsNavigable(child));
            }

            return Results.Ok(tree);
        }).RequireInternalKey().WithTags("Tree");

        app.MapGet("/api/tree/children", async (HttpContext ctx, TreeService svc, CallerScopeHolder scopeHolder, IConceptTagRepository conceptTagRepo, FolderAccessService folderAccess, IFolderRepository folderRepo, string path = "/") =>
        {

            var scope = scopeHolder.Scope;
            if (!scope.IsNavigable(path))
                return Results.NotFound(new ErrorResponse($"Path '{path}' not found"));

            var result = await svc.GetChildrenAsync(path);

            var articleResponses = new List<ArticleResponse>();
            var articleIds = result.Articles.Select(a => a.Id).ToList();
            var tagMap = await conceptTagRepo.GetByArticleIdsAsync(articleIds);
            foreach (var a in result.Articles)
            {
                var conceptTags = tagMap.GetValueOrDefault(a.Id, new List<string>());
                articleResponses.Add(ArticleResponse.From(a, conceptTags));
            }

            var isReadOnly = false;
            if (!scope.IsSuperadmin)
            {
                var (userId, _, _) = CallerIdentity.Extract(ctx);
                if (userId is int uid)
                {
                    var (_, _, readOnlyPaths) = await folderAccess.GetFullAccessInfoAsync(uid);
                    isReadOnly = FolderAccessService.IsReadOnlyForCaller(readOnlyPaths, path);
                }
            }

            var currentFolder = await folderRepo.GetByPathAsync(path);
            var isCurrentSystem = currentFolder?.IsSystem == true;

            var response = new TreeChildrenResponse(
                result.Path,
                result.Folders.Select(f => new FolderInfoResponse(f.Id, f.Path, f.Name, f.ArticleCount, f.CreatedAt, f.UpdatedAt, f.IsSystem, f.IsRemote)).ToList(),
                articleResponses,
                isReadOnly,
                isCurrentSystem);
            return Results.Ok(response);
        }).RequireInternalKey().WithTags("Tree");

        // Lightweight endpoint UIs use to decorate folder lists and to gate
        // single-folder write actions without re-listing the whole tree.
        app.MapGet("/api/access/readonly-paths", async (HttpContext ctx, FolderAccessService folderAccess) =>
        {

            var (userId, _, isSuperadmin) = CallerIdentity.Extract(ctx);
            if (isSuperadmin || userId is null)
                return Results.Ok(new { paths = Array.Empty<string>() });

            var (_, _, readOnlyPaths) = await folderAccess.GetFullAccessInfoAsync(userId);
            return Results.Ok(new { paths = readOnlyPaths.OrderBy(p => p).ToArray() });
        }).AddEndpointFilter(NoStore).RequireInternalKey().WithTags("Access");

        // The folder-rights overview behind the marks in the tree: every folder that has a rule set
        // DIRECTLY on it, with the users and roles those rules name. Rules live on users and roles,
        // so this is the one place that turns them around into "per folder". It names other people
        // and what they may or may not see, so it is gated EXACTLY like /api/restrictions/* (the
        // Users and Roles pages that Edit links to): superadmin, and never an agent token. Everyone
        // else gets their own state from /api/access/readonly-paths above and never reaches this.
        app.MapGet("/api/access/folder-marks", async (IFolderAclRepository userRules, IRoleAclRepository roleRules) =>
        {
            var rows = await userRules.ListMarkRowsAsync();
            rows.AddRange(await roleRules.ListMarkRowsAsync());
            return Results.Ok(new { folders = FolderMarks.Build(rows) });
        }).AddEndpointFilter(NoStore).RequireInternalKey().RequireSuperadmin().RequireNonAgent().WithTags("Access");

        app.MapGet("/api/access/folder-permissions", async (HttpContext ctx, FolderAccessService folderAccess, string path) =>
        {
            if (string.IsNullOrWhiteSpace(path))
                return Results.BadRequest(new ErrorResponse("path is required"));

            var (userId, _, isSuperadmin) = CallerIdentity.Extract(ctx);
            if (isSuperadmin)
                return Results.Ok(new { path, canRead = true, canWrite = true, isReadOnly = false });
            if (userId is null)
                return Results.Ok(new { path, canRead = false, canWrite = false, isReadOnly = false });

            var (deny, allow, ro) = await folderAccess.GetFullAccessInfoAsync(userId);
            var canRead = !FolderAccessService.IsAccessDenied(deny, allow, path);
            var isReadOnly = canRead && FolderAccessService.IsReadOnlyForCaller(ro, path);
            return Results.Ok(new { path, canRead, canWrite = canRead && !isReadOnly, isReadOnly });
        }).RequireInternalKey().WithTags("Access");

        app.MapGet("/api/folders/search", async (HttpContext ctx, IFolderRepository folderRepo, string? q = null, int limit = 12) =>
        {

            if (string.IsNullOrWhiteSpace(q))
                return Results.Ok(Array.Empty<object>());
            if (q.Length > SearchService.MaxQueryLength)
                return Results.BadRequest(new ErrorResponse(
                    $"Search query is too long ({q.Length} characters, max {SearchService.MaxQueryLength})."));

            limit = Math.Clamp(limit, 1, 100);
            var folders = await folderRepo.SearchAsync(q);

            folders = folders
                .OrderBy(f => f.Path.Length)
                .ThenBy(f => f.Path, StringComparer.OrdinalIgnoreCase)
                .ToList();

            var hasMore = folders.Count > limit;
            var results = folders.Take(limit).Select(f => new { id = f.Id, path = f.Path }).ToList();
            return Results.Ok(new { folders = results, hasMore });
        }).RequireInternalKey().WithTags("Tree");
    }
}
