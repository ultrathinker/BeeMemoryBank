using System.Text.Json;
using System.Text.Json.Nodes;
using BeeMemoryBank.Api.Helpers;
using BeeMemoryBank.Api.Tools;
using BeeMemoryBank.Core.Models;

namespace BeeMemoryBank.Api.Services;

/// <summary>
/// The chat's answers to its read tools. Each is at most <see cref="ChatToolLimits.MaxAnswerBytes"/>: cut between whole items (or, for an
/// article body, between characters), saying how much is left out and how to get at it. Never broken JSON, and no mention of a tool the
/// chat does not have.
/// </summary>
internal static class ChatToolAnswers
{
    // Room for everything around the items: names, counts, the notice.
    private const int ItemsBytes = ChatToolLimits.MaxAnswerBytes - 1536;
    // Maximum characters kept for a single string field in a list/search/tree item so one huge title or path can never block paging.
    private const int MaxItemFieldChars = 512;

    public static string Search(SearchAnswer found)
    {
        var used = 0;
        var folders = Fit(found.Folders.Select(f => new { path = Shorten(f.Path), name = Shorten(f.Name) }), ItemsBytes / 3, ref used);
        var articles = Fit(found.Articles.Select(a => new { id = a.Id, title = Shorten(a.Title), treePath = Shorten(a.TreePath) }), ItemsBytes, ref used);

        var answer = new JsonObject { ["folders"] = folders, ["articles"] = articles, ["total"] = found.TotalArticles, ["limit"] = found.Limit };
        var notes = new List<string>();
        if (found.Notice is not null) notes.Add(found.Notice);
        if (found.TotalFolders > folders.Count) answer["totalFolders"] = found.TotalFolders;
        if (found.TotalFolders > folders.Count || found.TotalArticles > articles.Count)
        {
            answer["truncated"] = true;
            notes.Add($"{found.TotalArticles - articles.Count} more article(s) and {found.TotalFolders - folders.Count} more folder(s) not shown; narrow the keywords.");
        }
        if (found.IndexBuilding) answer["indexBuilding"] = true;
        if (found.Pending is { } pending) answer["pending"] = pending;
        if (notes.Count > 0) answer["notice"] = string.Join(" ", notes);
        return answer.ToJsonString(ChatToolLimits.Json);
    }

    public static string List(IReadOnlyList<Article> page, int total, int offset, int? limit)
    {
        var used = 0;
        var articles = Fit(page.Select(a => new
        {
            id = a.Id,
            title = Shorten(a.Title),
            treePath = Shorten(a.TreePath),
            status = a.Status,
            createdAt = a.CreatedAt,
            updatedAt = a.UpdatedAt,
            changedAt = a.ChangedAt,
            version = ArticleVersionNumber.Of(a),
        }), ItemsBytes, ref used);
        var answer = new JsonObject { ["articles"] = articles, ["total"] = total, ["offset"] = offset };
        if (limit is not null) answer["limit"] = limit;
        var left = total - offset - articles.Count;
        answer["truncated"] = left > 0;
        if (left > 0)
            answer["notice"] = $"{left} more article(s) not shown; narrow the path (treePath) or continue with offset={offset + articles.Count}.";
        return answer.ToJsonString(ChatToolLimits.Json);
    }

    public static string Tree(TreePathsResult tree)
    {
        // Folders first, so that a single folder full of articles does not hide the ones after it; then their articles.
        var used = 0;
        var paths = new JsonArray();
        var entries = new List<(JsonObject Json, TreePathEntry Entry)>();
        foreach (var entry in tree.Paths)
        {
            var json = new JsonObject
            {
                ["path"] = Shorten(entry.Path), ["isSystem"] = entry.IsSystem, ["isRemote"] = entry.IsRemote, ["articles"] = new JsonArray(),
            };
            var size = ChatToolLimits.Bytes(json.ToJsonString(ChatToolLimits.Json)) + 24;
            if (paths.Count > 0 && used + size > ItemsBytes * 2 / 3) break;
            used += size;
            paths.Add(json);
            entries.Add((json, entry));
        }

        var full = false;
        var articlesLeftOut = tree.Paths.Skip(entries.Count).Sum(p => p.Articles.Count);
        var shownArticles = 0;
        foreach (var (json, entry) in entries)
        {
            var articles = (JsonArray)json["articles"]!;
            foreach (var a in entry.Articles)
            {
                if (full) break;
                var item = JsonSerializer.SerializeToNode(new { id = a.Id, title = Shorten(a.Title) }, ChatToolLimits.Json)!;
                var size = ChatToolLimits.Bytes(item.ToJsonString(ChatToolLimits.Json)) + 1;
                if (used + size > ItemsBytes) { full = true; break; }
                used += size;
                articles.Add(item);
                shownArticles++;
            }
            var omitted = entry.Articles.Count - articles.Count;
            if (omitted > 0) json["articlesOmitted"] = omitted;
            articlesLeftOut += omitted;
        }

        var answer = new JsonObject
        {
            ["paths"] = paths,
            ["total"] = tree.Total,
            ["totalArticles"] = tree.TotalArticles,
            ["offset"] = tree.Offset,
        };
        if (tree.Depth is not null) answer["depth"] = tree.Depth;
        if (tree.Limit is not null) answer["limit"] = tree.Limit;

        var foldersLeftOut = Math.Max(0, tree.Total - tree.Offset - paths.Count);
        answer["truncated"] = foldersLeftOut > 0 || articlesLeftOut > 0;
        if (foldersLeftOut > 0 || articlesLeftOut > 0)
        {
            string omittedText;
            if (foldersLeftOut > 0 && tree.Offset == 0 && tree.TotalArticles >= shownArticles)
                omittedText = $"{foldersLeftOut} more folder(s) and {tree.TotalArticles - shownArticles} more article(s) not shown";
            else if (foldersLeftOut > 0 && articlesLeftOut > 0)
                omittedText = $"{foldersLeftOut} more folder(s) (and their articles) and {articlesLeftOut} more article(s) from this page not shown";
            else if (foldersLeftOut > 0)
                omittedText = $"{foldersLeftOut} more folder(s) (and their articles) not shown";
            else
                omittedText = $"{articlesLeftOut} more article(s) not shown";

            answer["notice"] = $"{omittedText}; narrow the path, set depth, " +
                               $"continue with offset={tree.Offset + paths.Count}, or list one folder with bee_list_articles.";
        }
        return answer.ToJsonString(ChatToolLimits.Json);
    }

    /// <summary>Whether an already-built article answer fits within a single chat tool response.</summary>
    public static bool FitsInOneAnswer(JsonObject answer) =>
        ChatToolLimits.Bytes(answer.ToJsonString(ChatToolLimits.Json)) <= ChatToolLimits.MaxAnswerBytes;

    /// <summary>
    /// An article answer whose body starts at <paramref name="offset"/> and ends where the limit is reached. A short article asked from
    /// its start comes exactly as it is.
    /// </summary>
    public static string Article(JsonObject answer, string body, int offset)
    {
        if (offset == 0 && FitsInOneAnswer(answer)) return answer.ToJsonString(ChatToolLimits.Json);

        offset = Math.Clamp(offset, 0, body.Length);
        if (offset > 0 && offset < body.Length && char.IsLowSurrogate(body[offset])) offset--;

        string Part(int length)
        {
            var end = offset + length;
            if (end < body.Length && end > offset && char.IsHighSurrogate(body[end - 1])) end--;
            answer["content"] = body[offset..end];
            answer["contentOffset"] = offset;
            answer["contentLength"] = body.Length;
            answer["truncated"] = end < body.Length;
            answer.Remove("nextOffset");
            answer.Remove("notice");
            if (end < body.Length)
            {
                answer["nextOffset"] = end;
                answer["notice"] = $"Only part of the body is shown (characters {offset}-{end} of {body.Length}). Call bee_get_article again with " +
                                   $"offset={end} for the rest. Do not rewrite this article with bee_update_article from a part of it; " +
                                   "use bee_replace_in_article or bee_append_to_article.";
            }
            return answer.ToJsonString(ChatToolLimits.Json);
        }

        // The longest part that still fits (escaping makes the size of a part unknown until it is written).
        int low = 0, high = Math.Min(body.Length - offset, ChatToolLimits.MaxAnswerBytes);
        while (low < high)
        {
            var middle = (low + high + 1) / 2;
            if (ChatToolLimits.Bytes(Part(middle)) <= ChatToolLimits.MaxAnswerBytes) low = middle;
            else high = middle - 1;
        }
        var rendered = Part(low);
        if (ChatToolLimits.Bytes(rendered) <= ChatToolLimits.MaxAnswerBytes) return rendered;

        // Metadata alone (for example a huge tags list) exceeded the answer budget: return a compact envelope within the limit.
        var compact = new JsonObject
        {
            ["id"] = answer["id"]?.DeepClone(),
            ["title"] = Shorten(answer["title"]?.GetValue<string>()),
            ["contentOffset"] = offset,
            ["contentLength"] = body.Length,
            ["truncated"] = true,
            ["notice"] = "Article metadata exceeded the chat answer size limit and was omitted. Use bee_replace_in_article or bee_append_to_article to edit this article.",
        };
        return compact.ToJsonString(ChatToolLimits.Json);
    }

    private static string? Shorten(string? text, int max = MaxItemFieldChars)
    {
        if (text is null || text.Length <= max) return text;
        var cut = max - 1;
        if (cut > 0 && char.IsHighSurrogate(text[cut - 1])) cut--;
        return string.Concat(text.AsSpan(0, cut), "\u2026");
    }

    // Takes items while the bytes used so far stay within the budget (always taking at least the first shortened item so paging advances).
    private static JsonArray Fit<T>(IEnumerable<T> items, int budget, ref int used)
    {
        var taken = new JsonArray();
        foreach (var item in items)
        {
            var node = JsonSerializer.SerializeToNode(item, ChatToolLimits.Json)!;
            var size = ChatToolLimits.Bytes(node.ToJsonString(ChatToolLimits.Json)) + 1;
            if (taken.Count > 0 && used + size > budget) break;
            used += size;
            taken.Add(node);
        }
        return taken;
    }
}
