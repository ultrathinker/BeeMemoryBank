using BeeMemoryBank.Core.Models;

namespace BeeMemoryBank.Core.Interfaces;

/// <summary>What the stored vectors of one article were computed from.</summary>
public record EmbeddedState(byte[]? Fingerprint, string? ModelVersion, string? Matrix);

/// <summary>A node data key in its wrapped form (<c>tbl_node_data_key</c>).</summary>
public record WrappedSearchKey(byte[] Wrapped, byte[] Iv);

/// <summary>
/// What this node's keyword index and vectors were built from (<c>tbl_search_state</c>, migration 052). Node-local. An article is
/// waiting when its version is not the recorded one, so nothing that writes an article has to mark it.
///
/// <para>An index mark counts only for the in-memory index that wrote or confirmed it (its generation): after a restart or a
/// rebuild every article is waiting until the warm start has found its document in the loaded segments.</para>
///
/// <para>"Unscoped" methods check no caller scope. They are for the background workers, or hand out ids and counts only.</para>
/// </summary>
public interface ISearchStateRepository
{
    /// <summary>The name under which the fingerprint key is kept in <c>tbl_node_data_key</c>.</summary>
    public const string FingerprintKeyName = "search-fingerprint";

    /// <summary>One batch of articles the keyword index is behind on and that are due: fewest failures first, then newest.</summary>
    Task<List<Article>> GetIndexPendingAsync(Guid indexGeneration, int limit);

    /// <summary>Ids of the active, unprotected articles the keyword index cannot be trusted for, failing ones included.</summary>
    Task<List<Guid>> GetIndexPendingIdsUnscopedAsync(Guid indexGeneration, int limit);

    Task<int> CountIndexPendingUnscopedAsync(Guid indexGeneration);

    /// <summary>Articles whose document has to leave the index: deleted, protected, or gone from the database.</summary>
    Task<List<Guid>> GetIndexedToRemoveUnscopedAsync(Guid indexGeneration, int limit);

    /// <summary>Drops the index mark of an article whose document was removed from the index.</summary>
    Task ForgetIndexedUnscopedAsync(Guid id);

    /// <summary>The fingerprint of the text the index of this generation holds for the article, or null.</summary>
    Task<byte[]?> GetIndexedFingerprintUnscopedAsync(Guid id, Guid indexGeneration);

    /// <summary>
    /// Records that the index holds <paramref name="read"/> in the version it was READ in. An edit made since leaves the article
    /// waiting.
    /// </summary>
    Task MarkIndexedUnscopedAsync(Article read, Guid indexGeneration, byte[]? fingerprint);

    Task RecordIndexFailureUnscopedAsync(Guid id);

    /// <summary>Claims for this generation the documents the warm start loaded from disk.</summary>
    Task AdoptIndexedUnscopedAsync(IReadOnlyCollection<Guid> ids, Guid indexGeneration);

    /// <summary>Makes every failed article due again (a rebuild asked for by a person).</summary>
    Task ResetIndexRetriesUnscopedAsync();

    /// <summary>One batch of articles whose vectors are behind and that are due. Protected ones are included: theirs are cleared.</summary>
    Task<List<Article>> GetEmbeddingPendingAsync(string modelVersion, int limit);

    Task<EmbeddedState?> GetEmbeddedStateUnscopedAsync(Guid id);

    /// <summary>What identifies the current projection matrix, or null when there is none.</summary>
    Task<string?> GetProjectionMatrixStampUnscopedAsync();

    /// <summary>Records that all vectors of <paramref name="read"/> are written, for the version it was READ in.</summary>
    Task MarkEmbeddedUnscopedAsync(Article read, string modelVersion, string? matrix, byte[]? fingerprint);

    Task RecordEmbeddingFailureUnscopedAsync(Guid id);

    /// <summary>Forgets everything recorded: the whole bank is indexed and embedded again.</summary>
    Task ClearSearchStateUnscopedAsync();

    Task<WrappedSearchKey?> GetSearchKeyRowAsync();

    /// <summary>
    /// Stores the wrapped fingerprint key: a new row when <paramref name="replacing"/> is null (an existing row is kept),
    /// otherwise only over the row that still holds <paramref name="replacing"/>.
    /// </summary>
    Task SaveSearchKeyRowAsync(WrappedSearchKey key, byte[]? replacing);
}
