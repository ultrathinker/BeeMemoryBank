using System.Text.Json;
using System.Text.Json.Nodes;
using BeeMemoryBank.Api.Helpers;
using BeeMemoryBank.Core.Interfaces;
using BeeMemoryBank.Core.Models;
using BeeMemoryBank.Core.Services;

namespace BeeMemoryBank.Api.Tools;

/// <summary>
/// An article as <c>bee_get_article</c> gives it: <see cref="Status"/> says whether the body is in <see cref="Content"/> and, if not, why.
/// <see cref="Article"/> is null only for <see cref="ArticleContentPolicy.Status.NotFound"/> — then <see cref="Deleted"/> is the row of a
/// soft-deleted article the caller may see.
/// </summary>
internal sealed record ArticleView(
    ArticleContentPolicy.Status Status, Article? Article, Article? Deleted, List<string> Tags, int RelatedCount, int RelatedStrength,
    string? UpdatedBy, string? Content);

/// <summary>The body of <c>bee_get_article</c>, for MCP and the built-in chat alike.</summary>
internal sealed class ArticleReadTool(
    ArticleService articleService, SessionService session, FolderAccessService folderAccess, IConceptTagRepository conceptTags,
    IArticleVersionRepository versionRepo)
{
    public async Task<ArticleView> GetAsync(Guid id, bool includeContent, CallerIdentity caller)
    {
        var gate = await ArticleContentPolicy.ResolveAsync(
            id, includeContent, caller.UserId, caller.AgentId, caller.IsSuperadmin, articleService, session, folderAccess);

        if (gate.Status == ArticleContentPolicy.Status.NotFound)
        {
            // Distinguish "soft-deleted" from "never existed" for callers with access to the article's folder;
            // GetMetadataAsync(includeDeleted:true) still enforces folder-scope access inside the repository, so this cannot
            // leak existence across an access boundary.
            var deleted = await articleService.GetMetadataAsync(id, includeDeleted: true);
            return new ArticleView(gate.Status, null, deleted is { Status: not "A" } ? deleted : null, [], 0, 0, null, null);
        }

        var article = gate.Article!;
        var tags = await conceptTags.GetByArticleIdAsync(id);
        var (relatedCount, relatedStrength) = await conceptTags.GetRelatedTagSummaryAsync(id);
        return new ArticleView(gate.Status, article, null, tags, relatedCount, relatedStrength,
            await ArticleUpdatedBy.OfAsync(article, versionRepo), gate.Content);
    }

    /// <summary>One article of a list, without its body.</summary>
    public static object ListEntry(Article a) => new
    {
        id = a.Id,
        title = a.Title,
        treePath = a.TreePath,
        status = a.Status,
        createdAt = a.CreatedAt,
        updatedAt = a.UpdatedAt,
        changedAt = a.ChangedAt,
        version = ArticleVersionNumber.Of(a),
    };

    /// <summary>One folder of the tree with its direct articles.</summary>
    public static object TreeEntry(TreePathEntry p) => new
    {
        path = p.Path,
        isSystem = p.IsSystem,
        isRemote = p.IsRemote,
        articles = p.Articles.Select(a => (object)new { id = a.Id, title = a.Title }).ToList(),
    };

    /// <summary>
    /// The answer as JSON. The shapes that withhold the body keep <c>content</c> as an explicit null and say why; 'version' is on every
    /// shape; 'updatedBy' and 'files' are absent, not null, when there is nothing to name.
    /// </summary>
    /// <param name="includeContent">Whether the body was asked for.</param>
    /// <param name="protectedNotice">What the caller is told about a password-protected body.</param>
    public static JsonObject ToJson(ArticleView view, bool includeContent, string protectedNotice, object[]? files, JsonSerializerOptions options)
    {
        var a = view.Article!;
        var o = new JsonObject
        {
            ["id"] = a.Id,
            ["title"] = a.Title,
            ["treePath"] = a.TreePath,
            ["tags"] = JsonSerializer.SerializeToNode(view.Tags, options),
            ["relatedCount"] = view.RelatedCount,
            ["relatedStrength"] = view.RelatedStrength,
        };
        switch (view.Status)
        {
            case ArticleContentPolicy.Status.Protected:
                o["content"] = null;
                o["isProtected"] = true;
                o["notice"] = protectedNotice;
                break;
            case ArticleContentPolicy.Status.Locked:
                o["content"] = null;
                o["isLocked"] = true;
                o["notice"] = "The vault is locked. Unlock it to read article content; metadata is still available.";
                break;
            case ArticleContentPolicy.Status.AccessDenied:
                o["content"] = null;
                o["accessDenied"] = true;
                o["notice"] = "You don't have permission to read this article's content.";
                break;
            default:
                if (includeContent && view.Content is not null) o["content"] = view.Content;
                if (files is not null) o["files"] = JsonSerializer.SerializeToNode(files, options);
                break;
        }
        if (view.Status is ArticleContentPolicy.Status.Ok or ArticleContentPolicy.Status.Protected)
        {
            o["createdAt"] = JsonSerializer.SerializeToNode(a.CreatedAt, options);
            o["updatedAt"] = JsonSerializer.SerializeToNode(a.UpdatedAt, options);
        }
        o["version"] = ArticleVersionNumber.Of(a);
        if (view.UpdatedBy is not null) o["updatedBy"] = view.UpdatedBy;
        return o;
    }
}
