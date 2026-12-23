using BeeMemoryBank.Core.Interfaces;
using BeeMemoryBank.Core.Services;
using Microsoft.Extensions.DependencyInjection;

namespace BeeMemoryBank.Sync.Search;

/// <summary>
/// What a replaced database means for the search: what is recorded as indexed and embedded, the persisted index and the one in memory, the
/// vectors and the results kept ready all speak of the content of before.
/// </summary>
internal sealed class SearchDatabaseReplacedHook(IServiceProvider services, IArticleRepository articles, SearchIndexLifecycleService lifecycle,
    SearchQueryCache? queryCache = null) : IDatabaseReplacedHook
{
    public async Task AfterDatabaseReplacedAsync(IReadOnlyCollection<long> replacedAccounts, CancellationToken ct)
    {
        try
        {
            await articles.ClearSearchStateUnscopedAsync();
            // The persisted segments and the index in memory. Where the index processor runs, it does this between two of its batches, so that
            // none writes a piece of the old index afterwards.
            if (services.GetService<PendingIndexProcessor>() is { } processor) await processor.RebuildAsync(ct);
            else await lifecycle.TriggerFullRebuildAsync(ct);
        }
        finally
        {
            // What is in memory goes whether or not the database could be written; the next cycle starts as a new process would, and the vectors
            // are read again. The segments on disk are not taken up while this step is owed (SearchIndexLifecycleService).
            lifecycle.ResetAfterDatabaseReplaced();
            queryCache?.Clear();
        }
    }
}
