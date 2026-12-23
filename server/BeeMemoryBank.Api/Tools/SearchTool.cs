using BeeMemoryBank.Core.Embeddings;
using BeeMemoryBank.Core.Models;
using BeeMemoryBank.Core.Services;
using BeeMemoryBank.Embeddings;

namespace BeeMemoryBank.Api.Tools;

/// <summary>What a search found: the first <see cref="Limit"/> folders and articles, how many there were in all, and what the caller
/// should know about the answer.</summary>
/// <param name="Pending">How many articles of the bank the keyword index is behind on; null when it is not, or when the caller may not
/// be told (<see cref="SearchResults.IndexPending"/>).</param>
internal sealed record SearchAnswer(
    List<Folder> Folders, List<Article> Articles, int TotalFolders, int TotalArticles, int Limit, bool IndexBuilding, int? Pending,
    string? Notice);

/// <summary>The body of <c>bee_search</c> and <c>bee_search_content</c>, for MCP and the built-in chat alike.</summary>
internal sealed class SearchTool(SearchService searchService, HybridSearchService hybridSearchService, SessionService session)
{
    public const int DefaultLimit = 50;
    public const int MaxLimit = 1000;

    // How many ranked body matches are taken when the caller asks for no more.
    private const int DefaultRanked = 20;

    public static bool TryParseMode(string? mode, out SearchMode parsed)
    {
        parsed = SearchMode.Hybrid;
        return string.IsNullOrEmpty(mode) || Enum.TryParse(mode, ignoreCase: true, out parsed);
    }

    public async Task<SearchAnswer> ByTitleAsync(string keywords, int? limit)
    {
        var results = await searchService.SearchAsync(keywords);
        return Answer(results, results.Articles, Clamp(limit), notice: null);
    }

    public async Task<SearchAnswer> InContentAsync(string keywords, SearchMode mode, int? limit)
    {
        var titleMatches = await searchService.SearchAsync(keywords);
        var applied = Clamp(limit);

        string? notice = null;
        List<Article> ranked;
        if (!session.IsUnlocked)
        {
            ranked = [];
            notice = "Vault is locked — searched titles/metadata only (body search skipped).";
        }
        else
        {
            try
            {
                ranked = await hybridSearchService.SearchAsync(keywords, mode, limit is null ? DefaultRanked : applied);
            }
            catch (Exception ex) when (ex is InvalidOperationException or ModelUnavailableException)
            {
                // Mirrors HybridSearchService.HybridAsync's own internal degrade for a missing/unavailable embedding pipeline -- but
                // that internal catch only covers Hybrid mode (Semantic-only mode has no keyword component to fall back to
                // internally), so this outer catch is what keeps a Semantic-mode call from failing outright when this node never
                // generates embeddings.
                ranked = [];
                notice = mode == SearchMode.Semantic
                    ? "Meaning-based search is unavailable on this node — searched titles/metadata only."
                    : "Ranked content search is unavailable — searched titles/metadata only.";
            }
        }

        var seen = new HashSet<Guid>(ranked.Select(a => a.Id));
        var merged = new List<Article>(ranked);
        merged.AddRange(titleMatches.Articles.Where(a => seen.Add(a.Id)));
        return Answer(titleMatches, merged, applied, notice);
    }

    private static int Clamp(int? limit) => Math.Clamp(limit ?? DefaultLimit, 1, MaxLimit);

    private static SearchAnswer Answer(SearchResults found, List<Article> articles, int limit, string? notice) =>
        new(found.Folders.Take(limit).ToList(), articles.Take(limit).ToList(), found.Folders.Count, articles.Count, limit,
            found.IndexBuilding, found.IndexPending is > 0 ? found.IndexPending : null, notice);
}
