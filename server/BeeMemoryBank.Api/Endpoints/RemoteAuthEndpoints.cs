using BeeMemoryBank.Api.Helpers;
using BeeMemoryBank.Api.Middleware;
using BeeMemoryBank.Api.Models;
using BeeMemoryBank.Core.Exceptions;
using BeeMemoryBank.Core.Interfaces;
using BeeMemoryBank.Core.Models;
using BeeMemoryBank.Core.Services;

namespace BeeMemoryBank.Api.Endpoints;

/// <summary>
/// Endpoints for issuing and serving cross-instance "remote API tokens".
/// A remote token is exchanged once for a user login (username + password)
/// and then used as a long-lived bearer token (90-day rolling TTL) so the
/// other BMB node can poll mirrored folders without storing the password.
///
/// Read-only by design — the remote node polls; nothing writes through this token.
/// </summary>
public static class RemoteAuthEndpoints
{
    public static void MapRemoteAuthEndpoints(this WebApplication app)
    {
        app.MapPost("/api/auth/remote-token", async (
            RemoteTokenIssueRequest req,
            UserService userService,
            IRemoteApiTokenRepository tokenRepo,
            IAuditLogRepository auditRepo) =>
        {
            if (string.IsNullOrWhiteSpace(req.Username) || string.IsNullOrWhiteSpace(req.Password))
                return Results.BadRequest(new ErrorResponse("username and password are required"));

            // Handles both local accounts (password_hash) and replicated accounts copied from the
            // accounts node (key slot door), burning one Argon2id verification on missing/unusable
            // accounts and checking IsBeingRemoved only after the derivation so response time does
            // not reveal whether the username exists.
            var user = await userService.AuthenticateAsync(req.Username, req.Password);
            if (user is null || !user.IsActive || user.IsBeingRemoved)
                return Results.Json(new ErrorResponse("Invalid credentials"), statusCode: 401);

            var token = RemoteTokenHelper.GenerateToken();
            var record = new RemoteApiToken
            {
                Id = Guid.NewGuid(),
                UserId = user.Id,
                TokenHash = RemoteTokenHelper.Hash(token),
                Label = req.Label,
                CreatedAt = DateTime.UtcNow,
                ExpiresAt = DateTime.UtcNow.AddDays(90)
            };
            await tokenRepo.CreateAsync(record);

            // A 90-day read key was just minted: record who it belongs to and its label/expiry, never the token itself.
            var labelText = string.IsNullOrWhiteSpace(req.Label) ? "" : $", label '{req.Label.Trim()}'";
            await auditRepo.LogAsync("remote_api_token", record.Id.ToString("D"), "remote_token_issued", "api",
                $"Remote API token issued for user {user.Username} (#{user.Id}){labelText}, expires {record.ExpiresAt:yyyy-MM-dd}");

            // Token is shown ONCE — the client stores it locally, encrypted.
            return Results.Ok(new
            {
                token,
                expiresAt = record.ExpiresAt,
                userId = user.Id,
                username = user.Username,
                displayName = user.DisplayName,
                isSuperadmin = user.Role == UserRoles.Superadmin
            });
        }).WithTags("RemoteAuth");

        app.MapGet("/api/folders/accessible", async (HttpContext ctx,
            IFolderRepository folderRepo,
            IArticleRepository articleRepo,
            FolderAccessService folderAccess,
            SessionService session) =>
        {
            // Auth: this endpoint expects a remote bearer token (CallerIdentity set by middleware).
            var (userId, _, isSuperadmin) = CallerIdentity.Extract(ctx);
            if (userId is null)
                return Results.Json(new ErrorResponse("Unauthorized"), statusCode: 401);
            // Even folder metadata (paths, article counts) is sensitive — refuse
            // to disclose it while the vault is locked.
            if (!session.IsUnlocked)
                return Results.Json(new ErrorResponse("Owner session is locked"), statusCode: 423);

            var folders = await folderRepo.GetAllActiveAsync();

            HashSet<string> denyPaths = [], allowPaths = [], roPaths = [];
            if (!isSuperadmin)
                (denyPaths, allowPaths, roPaths) = await folderAccess.GetFullAccessInfoAsync(userId);

            var visibleFolders = folders
                .Where(f => isSuperadmin || !FolderAccessService.IsAccessDenied(denyPaths, allowPaths, f.Path))
                .Where(f => f.RemoteSubscriptionId == null) // only local-original folders are mirrorable
                .ToList();

            // Per-folder article count via a SQL COUNT(*) scoped to each folder's own subtree
            // (ArticleRepository.CountAsync), instead of loading every article in the vault into
            // memory (articleRepo.ListAsync() with no filter) just to re-count them here. Ambient
            // CallerScopeHolder.Scope was set by CallerScopeMiddleware from this same
            // userId/isSuperadmin (see its own ACL resolution), so CountAsync's SQL-pushed ACL
            // predicate applies the exact same deny/allow rules the old in-memory
            // articles.Count(...) implicitly got from ListAsync()'s own ambient-scope filtering —
            // this reproduces the prior counts exactly, not just "a reasonable count".
            var folderCounts = new List<(Folder Folder, int Count)>();
            foreach (var f in visibleFolders)
                folderCounts.Add((f, await articleRepo.CountAsync(f.Path)));

            var result = folderCounts
                .Select(fc => new
                {
                    id = fc.Folder.Id,
                    path = fc.Folder.Path,
                    name = fc.Folder.Name,
                    isReadOnly = !isSuperadmin && FolderAccessService.IsReadOnlyForCaller(roPaths, fc.Folder.Path),
                    articleCount = fc.Count
                })
                .OrderBy(f => f.path)
                .ToList();

            return Results.Ok(new { folders = result });
        }).WithTags("RemoteAuth");

        // Snapshot endpoint: returns the full state of a folder + descendants.
        // MVP simplification — every friend-side poll re-fetches the snapshot
        // (cheap because article bodies are TEXT already decrypted by the
        // session). Future optimisation: /changes since cursor for diffs only.
        app.MapGet("/api/folders/by-path/snapshot", async (HttpContext ctx,
            IFolderRepository folderRepo,
            IArticleRepository articleRepo,
            ArticleService articleSvc,
            IArticleVersionRepository versionRepo,
            SessionService session,
            FolderAccessService folderAccess,
            string path) =>
        {
            var (userId, _, isSuperadmin) = CallerIdentity.Extract(ctx);
            if (userId is null) return Results.Json(new ErrorResponse("Unauthorized"), statusCode: 401);
            if (!session.IsUnlocked) return Results.Json(new ErrorResponse("Owner session is locked"), statusCode: 423);
            if (string.IsNullOrWhiteSpace(path)) return Results.BadRequest(new ErrorResponse("path is required"));

            // Per-path ACL state — needed for both the root check and the
            // recursive filter below.
            HashSet<string> deny = [], allow = [], readOnly = [];
            if (!isSuperadmin)
            {
                (deny, allow, readOnly) = await folderAccess.GetFullAccessInfoAsync(userId);
                if (FolderAccessService.IsAccessDenied(deny, allow, path))
                    return Results.Json(new ErrorResponse("Access denied"), statusCode: 403);
            }

            var root = await folderRepo.GetByPathAsync(path);
            if (root is null) return Results.NotFound(new ErrorResponse($"Folder {path} not found"));

            var allFolders = await folderRepo.GetAllActiveAsync();
            var prefix = root.Path.TrimEnd('/') + "/";
            // SECURITY: filter sub-folders by caller ACL — without this we leak
            // descendants the caller doesn't have read access to (e.g. allow on
            // /Public, deny on /Public/Secrets — without filtering, /Public/Secrets
            // would still go on the wire).
            var subtreeFolders = allFolders
                .Where(f => f.Id == root.Id || f.Path.StartsWith(prefix, StringComparison.Ordinal))
                .Where(f => isSuperadmin || !FolderAccessService.IsAccessDenied(deny, allow, f.Path))
                .Select(f => new
                {
                    id = f.Id, path = f.Path, name = f.Name, parentPath = f.ParentPath,
                    lamportTs = f.LamportTs, createdAt = f.CreatedAt, updatedAt = f.UpdatedAt
                })
                .ToList();

            // ListAsync(path) filters at SQL layer via LIKE prefix — much
            // cheaper than loading the whole vault into memory and filtering in
            // LINQ, which lets an unauthenticated caller force a full-vault
            // materialization per request.
            var subtreeArticles = await articleRepo.ListAsync(path);
            subtreeArticles = subtreeArticles
                .Where(a => isSuperadmin || !FolderAccessService.IsAccessDenied(deny, allow, a.TreePath))
                .ToList();
            // DoS cap — snapshot endpoint is a security-sensitive entry point.
            // Pagination is on the TODO list; for now, refuse oversized snapshots
            // and ask the caller to subscribe to a deeper subtree.
            const int MaxArticlesPerSnapshot = 500;
            if (subtreeArticles.Count > MaxArticlesPerSnapshot)
                return Results.Json(new ErrorResponse(
                    $"Folder contains {subtreeArticles.Count} articles, exceeds limit of {MaxArticlesPerSnapshot}. " +
                    "Subscribe to a more specific subfolder."), statusCode: 413);

            var articlePayload = new List<object>();
            long maxLamport = root.LamportTs;
            var lastEditors = await versionRepo.GetNewestOwnAsync([.. subtreeArticles.Select(a => a.Id)]);
            foreach (var a in subtreeArticles)
            {
                // Null says the article could not be read: a mirror keeps what it has. A vault locked meanwhile reads
                // none of the rest, so the whole answer is refused like a locked one.
                string? content = null;
                try { content = await articleSvc.GetContentAsync(a.Id); }
                catch (SessionLockedException) { return Results.Json(new ErrorResponse("Owner session is locked"), statusCode: 423); }
                catch { /* skip articles we can't decrypt */ }
                articlePayload.Add(new
                {
                    id = a.Id, title = a.Title, treePath = a.TreePath,
                    content, lamportTs = a.LamportTs,
                    createdAt = a.CreatedAt, updatedAt = a.UpdatedAt,
                    // Who made this node's last edit, when it knows (the mirror shows it as the article's editor).
                    updatedBy = ArticleUpdatedBy.Of(a, lastEditors.GetValueOrDefault(a.Id))
                });
                if (a.LamportTs > maxLamport) maxLamport = a.LamportTs;
            }

            return Results.Ok(new
            {
                rootPath = root.Path,
                folders = subtreeFolders,
                articles = articlePayload,
                cursor = maxLamport
            });
        }).WithTags("RemoteAuth");

        // Light freshness probe — returns (lamportTs, updatedAt) without body.
        // Used by friend-side UI for the "newer version available" toast.
        app.MapGet("/api/articles/{id:guid}/version", async (Guid id, HttpContext ctx,
            IArticleRepository articleRepo,
            FolderAccessService folderAccess) =>
        {
            var (userId, _, isSuperadmin) = CallerIdentity.Extract(ctx);
            if (userId is null) return Results.Json(new ErrorResponse("Unauthorized"), statusCode: 401);

            var article = await articleRepo.GetByIdUnfilteredAsync(id);
            if (article is null) return Results.NotFound(new ErrorResponse("Article not found"));

            if (!isSuperadmin)
            {
                var (deny, allow, _) = await folderAccess.GetFullAccessInfoAsync(userId);
                if (FolderAccessService.IsAccessDenied(deny, allow, article.TreePath))
                    return Results.NotFound(new ErrorResponse("Article not found"));
            }
            return Results.Ok(new { id = article.Id, version = article.LamportTs, updatedAt = article.UpdatedAt });
        }).WithTags("RemoteAuth");
    }
}
