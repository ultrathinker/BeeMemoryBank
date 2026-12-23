using System.ComponentModel;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Encodings.Web;
using BeeMemoryBank.Api.Tools;
using BeeMemoryBank.Core.Services;
using BeeMemoryBank.Embeddings;
using ModelContextProtocol.Server;

namespace BeeMemoryBank.Api.McpTools;

[McpServerToolType]
public class BeeSearchTools(
    SearchService searchService,
    HybridSearchService hybridSearchService,
    McpResponseManager responseManager,
    SessionService session)
{
    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        WriteIndented = false,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    private const string LimitDescription = "Max number of articles (and of folders) to return. Default 50, at most 1000.";

    private const string CountsDescription =
        "'total' is how many articles matched and 'limit' how many are listed at most; 'truncated': true means some were left out " +
        "('totalFolders' is given when folders were). 'pending' (how many articles) or 'indexBuilding' means the keyword index is " +
        "still catching up, so matches from bodies may be missing.";

    [McpServerTool(Name = "bee_search")]
    [Description(
        "Search both articles (by title) AND folders (by name/path), case-insensitive. Fast metadata search.\n" +
        "Returns { folders: [...], articles: [...], total, limit } — folders are included by design so you can locate " +
        "a folder without knowing its full path. Use this first; if you need to match body text, use bee_search_content.\n" +
        CountsDescription)]
    public async Task<string> Search(
        [Description("Search keywords, case-insensitive. Matches against article titles and folder names/paths.")] string keywords,
        [Description(LimitDescription)] int? limit = null)
    {
        if (string.IsNullOrWhiteSpace(keywords))
            return "Error: keywords must be provided";

        var found = await Tool().ByTitleAsync(keywords, limit);
        return responseManager.ProcessResponse(Render(found, withNotice: false));
    }

    [McpServerTool(Name = "bee_search_content")]
    [Description(
        "Ranked search inside article body content, plus title/folder matches for the same keywords " +
        "(merged in, same as bee_search). mode: 'hybrid' (default — used when the parameter is omitted) " +
        "combines exact-term matching (BM25) with meaning-based similarity via reciprocal rank fusion; " +
        "'keyword' is exact-term matching only; 'semantic' is meaning-based only (needs embeddings to have " +
        "been generated on this node). Passing an unrecognized mode value is an error — it does not " +
        "silently fall back to hybrid the way omitting it does.\n" +
        "If the vault is locked, or ranked/semantic search is unavailable on this node, degrades to a plain " +
        "title/metadata-only search rather than failing outright — the 'notice' field explains when this " +
        "happened; a null 'notice' means the requested mode ran normally.\n" +
        "Returns JSON: { folders: [{ path, name }], articles: [{ id, title, treePath }], total, limit, notice }. " +
        "Without 'limit' the 20 best body matches are ranked. " + CountsDescription)]
    public async Task<string> SearchContent(
        [Description("Search keywords to find in article body text, case-insensitive.")] string keywords,
        [Description("Search mode: 'hybrid' (default), 'keyword', or 'semantic'. Omit for hybrid; an unrecognized value is an error.")]
        string? mode = null,
        [Description(LimitDescription)] int? limit = null)
    {
        if (string.IsNullOrWhiteSpace(keywords))
            return "Error: keywords must be provided";

        if (!SearchTool.TryParseMode(mode, out var parsedMode))
            return $"Error: invalid mode '{mode}'. Valid values: hybrid, keyword, semantic.";

        var found = await Tool().InContentAsync(keywords, parsedMode, limit);
        return responseManager.ProcessResponse(Render(found, withNotice: true));
    }

    private SearchTool Tool() => new(searchService, hybridSearchService, session);

    private static string Render(SearchAnswer found, bool withNotice)
    {
        var answer = new JsonObject
        {
            ["folders"] = JsonSerializer.SerializeToNode(found.Folders.Select(f => new { path = f.Path, name = f.Name }), JsonOpts),
            ["articles"] = JsonSerializer.SerializeToNode(
                found.Articles.Select(a => new { id = a.Id, title = a.Title, treePath = a.TreePath }), JsonOpts),
        };
        if (withNotice) answer["notice"] = found.Notice;
        answer["total"] = found.TotalArticles;
        answer["limit"] = found.Limit;
        if (found.TotalFolders > found.Folders.Count) answer["totalFolders"] = found.TotalFolders;
        if (found.TotalFolders > found.Folders.Count || found.TotalArticles > found.Articles.Count) answer["truncated"] = true;
        if (found.Pending is { } pending) answer["pending"] = pending;
        else if (found.IndexBuilding) answer["indexBuilding"] = true;
        return answer.ToJsonString(JsonOpts);
    }
}
