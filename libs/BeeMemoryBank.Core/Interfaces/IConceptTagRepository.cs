using System.Data;
using BeeMemoryBank.Core.Models;

namespace BeeMemoryBank.Core.Interfaces;

public interface IConceptTagRepository
{
    Task<List<ConceptTagInfo>> GetAllAsync();
    Task<List<string>> GetByArticleIdAsync(Guid articleId, IDbTransaction? transaction = null);
    Task<Dictionary<Guid, List<string>>> GetByArticleIdsAsync(IEnumerable<Guid> articleIds);
    Task SetForArticleAsync(Guid articleId, List<string> conceptNames, IDbTransaction? transaction = null);

    /// <summary>
    /// The articles most related to <paramref name="articleId"/>, strongest first, at most <paramref name="limit"/>
    /// (clamped to 1..<see cref="RelatedArticle.MaxLimit"/>), restricted to what the caller may see.
    /// Shared tags count by rarity and nearness by meaning counts too: see <see cref="RelatedArticle"/>.
    /// </summary>
    /// <remarks>
    /// The article vectors are derived from article bodies and sit in the database in the clear, so a caller that
    /// serves a request while the vault is locked passes <c>includeMeaning: false</c>: the vector snapshot is then
    /// not read at all and the list is made of the tag part alone (the same rule as ranked search, which is skipped
    /// while locked). The default is true for callers that have no lock to honour (the phone, which has no vectors).
    /// </remarks>
    Task<List<RelatedArticle>> GetRelatedArticlesAsync(Guid articleId, int limit = RelatedArticle.DefaultLimit, bool includeMeaning = true);

    /// <summary>
    /// Cheap summary for article metadata: how many visible articles share at least one rare tag with
    /// <paramref name="articleId"/>, and how many rare tags they share in total. Reads tags only, never vectors.
    /// </summary>
    Task<(int Count, int SharedTagTotal)> GetRelatedTagSummaryAsync(Guid articleId);

    Task<List<(Guid Id, string Title, string TreePath)>> SearchByConceptAsync(string concept);

    // Tag management, embeddings and graph
    Task<List<ConceptTagInfo>> ListAsync(string? filter, int limit, int offset = 0);
    Task<List<ConceptTagWithEmbedding>> GetWithEmbeddingsAsync();
    /// <summary>
    /// The names of the tags that have a vector: those of <paramref name="among"/> that are spelled exactly so, or all of them
    /// when it is null. Reads no vector.
    /// </summary>
    Task<List<string>> GetEmbeddedNamesAsync(IReadOnlyCollection<string>? among = null);
    Task<List<ConceptGraphEdge>> GetGraphDataAsync();
    Task<List<ConceptGraphEdge>> GetNeighborGraphAsync(string tag);
    /// <summary>Runs <paramref name="work"/> in one write transaction: committed when it returns, rolled back when it throws.</summary>
    Task InWriteTransactionAsync(Func<IDbTransaction, Task> work);

    /// <summary>Refuses a rename, merge or deletion that the tags of this node do not allow; changes nothing.</summary>
    Task ThrowIfRenameRefusedAsync(string name, string newName, IDbTransaction transaction);
    Task ThrowIfMergeRefusedAsync(string source, string target, IDbTransaction transaction);
    Task ThrowIfDeleteRefusedAsync(string name, IDbTransaction transaction);

    // Operations on names, made at a version (this node's own or another's). They are recorded and their result is the same
    // whatever order they arrive in: an article's tags are its writer's names taken through the operations newer than its write.
    Task ApplyTagRenameAsync(string name, string newName, RowVersion version, IDbTransaction? transaction = null);
    Task ApplyTagMergeAsync(string source, string target, RowVersion version, IDbTransaction? transaction = null);
    Task ApplyTagDeleteAsync(string name, RowVersion version, IDbTransaction? transaction = null);

    /// <summary>An article write named these tags: they exist unless a newer operation took the name away.</summary>
    Task NoteTagsUsedAsync(IReadOnlyCollection<string> conceptNames, RowVersion written);

    Task UpdateEmbeddingAsync(string name, byte[] embedding, string modelVersion, IDbTransaction? transaction = null);

    Task<ConceptTagGraphData> GetHomeGraphAsync();
    Task<ConceptTagGraphData> SearchGraphAsync(string query, int depth, int maxNodes, string? treePath = null);
    Task<ConceptTagEdgeStats> GetEdgeStatsAsync();
    Task<ConceptTagEdgeRebuildReport> CheckAndRebuildEdgesAsync();
}
