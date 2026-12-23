using System.Data;
using BeeMemoryBank.Core.Models;

namespace BeeMemoryBank.Core.Interfaces;

public interface IArticleVersionRepository
{
    Task<List<ArticleVersion>> GetByArticleIdAsync(Guid articleId);
    /// <summary>
    /// In one query, the newest row of each article that holds a text an edit made on this node replaced; only its
    /// author and time are read. An article with no such row, or one the caller may not see, is not in the answer.
    /// </summary>
    Task<Dictionary<Guid, ArticleVersion>> GetNewestOwnAsync(IReadOnlyCollection<Guid> articleIds);
    Task<ArticleVersion?> GetAsync(Guid articleId, int versionNumber);
    Task<ArticleVersion?> GetEarliestAfterAsync(Guid articleId, DateTime baselineAt);
    Task<int> GetMaxVersionNumberAsync(Guid articleId, IDbTransaction? transaction = null);
    Task CreateAsync(ArticleVersion version, IDbTransaction? transaction = null);
    Task DeleteOldVersionsAsync(Guid articleId, int keepCount, IDbTransaction? transaction = null);
    /// <summary>Deletes the copies of edits of this article that lost in sync.</summary>
    Task DeleteConflictCopiesAsync(Guid articleId, IDbTransaction transaction);
}
