using System.Text.Json;
using BeeMemoryBank.Api.Helpers;
using BeeMemoryBank.Api.Tools;

namespace BeeMemoryBank.Api.Services;

public sealed partial class ChatToolDispatcher
{
    // ── READ tools: the bodies are BeeMemoryBank.Api.Tools (shared with MCP), the answers ChatToolAnswers ────────────

    // The most rows one answer can show is far below this: more are never read from the database.
    private const int ListPage = 500;

    private async Task<string> SearchAsync(JsonElement args)
    {
        var keywords = Text(args, "keywords");
        if (string.IsNullOrWhiteSpace(keywords))
            return ErrorJson("keywords is required");

        return ChatToolAnswers.Search(await Searches.ByTitleAsync(keywords, Number(args, "limit")));
    }

    private async Task<string> SearchContentAsync(JsonElement args)
    {
        var keywords = Text(args, "keywords");
        if (string.IsNullOrWhiteSpace(keywords))
            return ErrorJson("keywords is required");

        var mode = Text(args, "mode");
        if (!SearchTool.TryParseMode(mode, out var parsed))
            return ErrorJson($"invalid mode '{mode}'. Valid values: hybrid, keyword, semantic.");

        return ChatToolAnswers.Search(await Searches.InContentAsync(keywords, parsed, Number(args, "limit")));
    }

    private SearchTool Searches => new(searchService, hybridSearchService, session);

    private async Task<string> ListArticlesAsync(JsonElement args)
    {
        var treePath = Text(args, "treePath");
        var limit = Number(args, "limit") is { } l ? Math.Max(1, l) : (int?)null;
        var offset = Math.Max(0, Number(args, "offset") ?? 0);

        var page = await articleService.ListAsync(treePath, null, Math.Min(limit ?? ListPage, ListPage), offset);
        var total = await articleService.CountAsync(treePath);
        return ChatToolAnswers.List(page, total, offset, limit);
    }

    private async Task<string> GetTreeAsync(JsonElement args)
    {
        var tree = await treeService.GetTreePathsAsync(
            Text(args, "path"), Number(args, "depth"), Number(args, "limit"), Number(args, "offset") ?? 0);
        return ChatToolAnswers.Tree(tree);
    }

    private ArticleReadTool Reads => new(articleService, session, folderAccess, conceptTags, versionRepo);

    private async Task<string> GetArticleAsync(JsonElement args, HttpContext ctx)
    {
        if (!Guid.TryParse(Text(args, "id"), out var id))
            return ErrorJson("id (GUID) is required");

        // Default true; only an explicit JSON false disables the content read.
        var includeContent = !(args.TryGetProperty("content", out var cEl) && cEl.ValueKind == JsonValueKind.False);

        var view = await Reads.GetAsync(id, includeContent, CallerIdentity.Extract(ctx));
        if (view.Status == ArticleContentPolicy.Status.NotFound)
            return ErrorJson(view.Deleted is null ? $"article {id} not found" : $"article {id} was deleted");

        // No passphrase in the chat path (and none ever will be): a protected body stays opaque.
        var answer = ArticleReadTool.ToJson(view, includeContent,
            "This article is password-protected (second-layer encryption). Its body can only be unlocked by a human in the web/mobile UI.",
            files: null, ChatToolLimits.Json);
        return view.Content is { } body
            ? ChatToolAnswers.Article(answer, body, Number(args, "offset") ?? 0)
            : answer.ToJsonString(ChatToolLimits.Json);
    }

    // ── arguments ──────────────────────────────────────────────────────────

    private static string? Text(JsonElement args, string name) =>
        args.ValueKind == JsonValueKind.Object && args.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String
            ? v.GetString()
            : null;

    // A number, or the text of one (models send both).
    private static int? Number(JsonElement args, string name)
    {
        if (args.ValueKind != JsonValueKind.Object || !args.TryGetProperty(name, out var v)) return null;
        if (v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var n)) return n;
        return v.ValueKind == JsonValueKind.String && int.TryParse(v.GetString(), out var parsed) ? parsed : null;
    }
}
