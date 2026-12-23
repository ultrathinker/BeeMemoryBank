using BeeMemoryBank.Core.Exceptions;
using BeeMemoryBank.Core.Interfaces;
using BeeMemoryBank.Core.Models;
using BeeMemoryBank.Core.Services;
using BeeMemoryBank.Crypto;
using BeeMemoryBank.Search.Indexing;
using BeeMemoryBank.Sync.Search;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace BeeMemoryBank.Sync;

/// <summary>
/// Background service for keeping the in-memory search index (<see cref="IndexBuilder"/>, via
/// <see cref="SearchIndexLifecycleService"/>) up to date with article content. Mirrors
/// <see cref="PendingEmbeddingProcessor"/>'s shape exactly: requires an unlocked session (skips the
/// cycle if locked), takes a batch of the articles the index is behind on (<see cref="ISearchStateRepository"/>: the article's
/// version is not the one recorded), decrypts each body via <see cref="ArticleService"/>, calls
/// <see cref="IndexBuilder.AddOrUpdateDocument"/>, and records the version it read. Deleted and protected articles are taken
/// out of the index. While batches still have work the next one follows after a short pause; otherwise after the interval.
///
/// <para>
/// Unlike embeddings, this ingestion also has two extra jobs on every cycle: (1) run the
/// unlock warm-start once (see <see cref="SearchIndexLifecycleService.EnsureWarmStartedAsync"/>,
/// invoked unconditionally every cycle the same way
/// <c>EmbeddingProjectionService.EnsureProjectionMatrixAsync</c> is -- both are idempotent no-ops
/// after the first successful run), and (2) persist a newly-sealed segment and any tombstones
/// IndexBuilder reports as a side effect of ingesting this cycle's batch.
/// </para>
///
/// <para>
/// Protected articles are skipped (never indexed): <see cref="IndexBuilder"/> has no opinion on
/// protection by design (its own doc comment says so explicitly) -- this processor is the caller
/// responsible for that filter, since a protected article's body is an opaque
/// passphrase-encrypted blob that would only ever contribute ciphertext noise terms to the index.
/// </para>
/// </summary>
public class PendingIndexProcessor(
    IServiceScopeFactory scopeFactory,
    ILogger<PendingIndexProcessor> logger,
    TimeSpan? interval = null,
    int? batchSize = null,
    TimeSpan? startDelay = null,
    TimeSpan? batchPause = null) : BackgroundService
{
    private readonly TimeSpan _interval = interval ?? TimeSpan.FromMinutes(5);
    private readonly int _batchSize = batchSize ?? 50;
    private readonly TimeSpan _startDelay = startDelay ?? TimeSpan.FromSeconds(30);

    // Short, not zero: a long backlog must not take the machine away from the people using it.
    private readonly TimeSpan _batchPause = batchPause ?? TimeSpan.FromSeconds(2);

    // Guards against the periodic tick and a manual DrainAllPendingAsync (or two concurrent
    // manual drains) running ProcessPendingCoreAsync at the same time. Two concurrent runs
    // would pull the same pending batch, both seal+persist the same hot-buffer
    // contents as separate segments with distinct GUIDs, and the next merge would find the same
    // article live in two sealed segments and throw (tombstoning invariant violation) --
    // permanently wedging the indexer until the duplicate manifest rows are pruned by hand.
    private readonly SemaphoreSlim _runLock = new(1, 1);

    // Ends the wait between batches early: a rebuild must not sit until the next interval.
    private readonly SemaphoreSlim _wake = new(0, 1);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var outerFailures = 0;
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
            await Task.Delay(_startDelay, stoppingToken);

            while (!stoppingToken.IsCancellationRequested)
            {
                await scopeFactory.WaitUsableAsync(stoppingToken);

                var moreToDo = false;
                try
                {
                    moreToDo = (await RunBatchAsync(stoppingToken)).Attempted > 0;
                }
                catch (VaultSealedException)
                {
                    // The database closed in the middle of the iteration (a lock): nothing failed; the next one waits for the unlock (spec 5.5).
                    logger.LogDebug("{Service} stopped an iteration: the database was closed", GetType().Name);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    logger.LogError(ex, "Error processing pending search index entries");
                }

                await _wake.WaitAsync(moreToDo ? _batchPause : _interval, stoppingToken);
            }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                if (!await BackgroundLoopGuard.DelayAfterFaultAsync(logger, nameof(PendingIndexProcessor), ex, ++outerFailures, stoppingToken))
                    break;
            }
        }
    }

    /// <summary>
    /// Runs one batch. Returns the number of pending items resolved, 0 if there was nothing to
    /// do, or -1 if another run (the periodic tick or a concurrent drain) is already in flight --
    /// callers that care about the difference (see <see cref="DrainAllPendingAsync"/>) should
    /// back off and retry rather than treating -1 the same as "nothing pending".
    /// </summary>
    public async Task<int> ProcessPendingAsync(CancellationToken ct) => (await RunBatchAsync(ct)).Resolved;

    /// <summary>
    /// Drops the whole keyword index and starts it again (the Admin page's button). Waits for a batch in flight, so that none
    /// writes a segment of the old index afterwards, and wakes the background loop.
    /// </summary>
    /// <returns>How many articles are waiting to be indexed.</returns>
    public async Task<int> RebuildAsync(CancellationToken ct)
    {
        await _runLock.WaitAsync(ct);
        try
        {
            using var scope = scopeFactory.CreateScope();
            return await scope.ServiceProvider.GetRequiredService<SearchIndexLifecycleService>().TriggerFullRebuildAsync(ct);
        }
        finally
        {
            _runLock.Release();
            try { _wake.Release(); }
            catch (SemaphoreFullException) { /* a wake-up is already on its way */ }
        }
    }

    // Attempted counts what the batch took up, failures included: they step aside for a while, so there may be more behind them.
    private async Task<(int Attempted, int Resolved)> RunBatchAsync(CancellationToken ct)
    {
        if (!await _runLock.WaitAsync(0, ct)) return (-1, -1);
        try
        {
            return await ProcessPendingCoreAsync(ct);
        }
        finally
        {
            _runLock.Release();
        }
    }

    private async Task<(int Attempted, int Resolved)> ProcessPendingCoreAsync(CancellationToken ct)
    {
        using var scope = scopeFactory.CreateScope();
        var session = scope.ServiceProvider.GetRequiredService<SessionService>();

        // The search index is built from decrypted article bodies -- same precondition as
        // embeddings' projection-matrix step. Skip the whole cycle (including warm-start, which
        // itself needs the master DEK to decrypt segments) while locked, same as
        // PendingEmbeddingProcessor does.
        if (!session.IsUnlocked) return default;

        var lifecycle = scope.ServiceProvider.GetRequiredService<SearchIndexLifecycleService>();
        await lifecycle.EnsureWarmStartedAsync(ct);

        var articleRepo = scope.ServiceProvider.GetRequiredService<IArticleRepository>();
        var generation = lifecycle.Builder.Generation;
        int attempted = 0;
        int resolved = 0;

        foreach (var id in await articleRepo.GetIndexedToRemoveUnscopedAsync(generation, _batchSize))
        {
            attempted++;
            await ChangeIndexAsync(lifecycle, () => lifecycle.Builder.RemoveDocument(id), ct);
            await articleRepo.ForgetIndexedUnscopedAsync(id);
            resolved++;
        }

        var pending = await articleRepo.GetIndexPendingAsync(generation, _batchSize);
        if (pending.Count == 0) return (attempted, resolved);

        logger.LogInformation("Processing {Count} articles with pending search index updates", pending.Count);

        var key = await SearchFingerprint.LoadKeyAsync(articleRepo, session);
        int indexed = 0;
        try
        {
            var articleService = scope.ServiceProvider.GetRequiredService<ArticleService>();
            foreach (Article article in pending)
            {
                if (ct.IsCancellationRequested || !session.IsUnlocked) break;
                // A restore or a rebuild replaced the index under this batch: the next one starts over.
                if (lifecycle.Builder.Generation != generation) break;
                attempted++;
                try
                {
                    var plaintext = await articleService.GetContentAsync(article.Id);
                    byte[]? fingerprint = null;

                    // The protected flag is not all there is: a node of an old release can send a locked body without it.
                    if (ProtectedContentCodec.IsProtected(plaintext))
                    {
                        await ChangeIndexAsync(lifecycle, () => lifecycle.Builder.RemoveDocument(article.Id), ct);
                    }
                    else
                    {
                        fingerprint = SearchFingerprint.Of(key, plaintext);
                        var held = await articleRepo.GetIndexedFingerprintUnscopedAsync(article.Id, generation);
                        // The same text is in the index already (a new title or tag): only the mark moves.
                        if (held is null || !held.AsSpan().SequenceEqual(fingerprint))
                        {
                            await ChangeIndexAsync(lifecycle,
                                () => lifecycle.Builder.AddOrUpdateDocument(article.Id, article.FolderId ?? Guid.Empty, plaintext), ct);
                            indexed++;
                        }
                    }

                    await articleRepo.MarkIndexedUnscopedAsync(article, generation, fingerprint);
                    resolved++;
                }
                catch (Exception ex) when (ex is not (VaultSealedException or SessionLockedException or OperationCanceledException))
                {
                    logger.LogWarning(ex, "Failed to index article {ArticleId}", article.Id);
                    await articleRepo.RecordIndexFailureUnscopedAsync(article.Id);
                }
            }
        }
        finally
        {
            Array.Clear(key);
        }

        if (indexed > 0)
            logger.LogInformation("Indexed articles: {Count}", indexed);

        return (attempted, resolved);
    }

    // One change of the in-memory index together with what it makes durable.
    private static async Task ChangeIndexAsync(
        SearchIndexLifecycleService lifecycle, Func<IReadOnlyList<SegmentTombstoneEvent>> change, CancellationToken ct)
    {
        int sealCountBefore = lifecycle.Builder.SealCount;
        int mergeCountBefore = lifecycle.Builder.MergeCount;
        IReadOnlyList<SegmentTombstoneEvent> tombstoneEvents = change();

        if (tombstoneEvents.Count > 0)
        {
            await lifecycle.PersistTombstonesAsync(tombstoneEvents, ct);
        }

        if (lifecycle.Builder.SealCount > sealCountBefore)
        {
            await lifecycle.PersistMostRecentlySealedSegmentAsync(ct);
        }

        // A single change can also trigger a merge (either directly, by crossing the seal-count threshold above, or via a
        // tombstone-fraction check run earlier inside the same call) -- persist that merge's output the same way a fresh
        // seal's is persisted just above, checking MergeCount before/after this one call rather than once per batch, so this
        // can never miss the merge that happened as a side effect of THIS change. See
        // SearchIndexLifecycleService.PersistMostRecentlyMergedSegmentAsync's own doc comment for the crash-safe
        // write-new-file/commit-transaction/delete-old-files ordering, and
        // IndexBuilder.GetMostRecentlyMergedSegmentForPersistence's doc comment for the one narrow,
        // unreachable-under-this-class's-own-defaults edge case (two merges inside one single call) this before/after check
        // cannot see.
        if (lifecycle.Builder.MergeCount > mergeCountBefore)
        {
            await lifecycle.PersistMostRecentlyMergedSegmentAsync(ct);
        }
    }

    /// <summary>
    /// One-shot catch-up: repeatedly runs <see cref="ProcessPendingAsync"/> back-to-back (no
    /// inter-batch delay) until a batch finds nothing to take up -- either because nothing is left
    /// pending, or because what is left has failed and waits for its next try (the periodic
    /// <see cref="ExecuteAsync"/> loop retries it then). Bounded by
    /// <paramref name="maxBatches"/> as a hard safety cap, not a target -- normal drains stop far
    /// earlier via the zero-progress check.
    /// </summary>
    public async Task<int> DrainAllPendingAsync(CancellationToken ct, int maxBatches = 200)
    {
        var total = 0;
        for (var i = 0; i < maxBatches && !ct.IsCancellationRequested; i++)
        {
            var (attempted, resolved) = await RunBatchAsync(ct);
            if (attempted == -1)
            {
                // Lock held by the periodic tick or a concurrent drain -- that's still making
                // progress, just not on this thread. Back off briefly and try again rather than
                // giving up as if there were nothing left pending.
                await Task.Delay(TimeSpan.FromSeconds(2), ct);
                continue;
            }
            if (attempted == 0) break;
            total += resolved;
        }
        return total;
    }
}
