using System.Data;
using BeeMemoryBank.Core.Models;

namespace BeeMemoryBank.Core.Interfaces;

/// <summary>The texts an article no longer shows: the copies of edits that lost, and the history the sync applier writes.</summary>
public interface IConflictVersionRepository
{
    Task CreateAsync(ConflictVersion conflict, IDbTransaction? transaction = null);
    Task<List<ConflictVersion>> GetByArticleIdAsync(Guid articleId);
    /// <summary>Whether the copy of this very write is kept already; no text is read.</summary>
    Task<bool> ExistsVersionAsync(Guid articleId, long lamportTs, Guid sourceNodeId);
    Task<int> DeleteExpiredAsync(DateTime now);

    /// <summary>Adds a history row for a text an edit from another node replaced; the article keeps its newest 50.</summary>
    Task AddReplacedTextAsync(ReplacedText text, IDbTransaction transaction);

    /// <summary>Deletes every earlier text of the article: its history rows and its conflict copies.</summary>
    Task PurgeHistoryAsync(Guid articleId, IDbTransaction transaction);

    /// <summary>Protected articles whose earlier texts have not been checked on this node, at most <paramref name="limit"/>.</summary>
    Task<List<Guid>> ListProtectedToCheckAsync(int limit);
    /// <summary>The earlier texts kept for one article: its history rows and conflict copies.</summary>
    Task<List<HistoryBody>> ListHistoryAsync(Guid articleId);
    /// <summary>Remembers on this node that the article's earlier texts were checked.</summary>
    Task MarkHistoryCheckedAsync(Guid articleId);
    Task DeleteHistoryBodyAsync(HistoryBody body);
}
