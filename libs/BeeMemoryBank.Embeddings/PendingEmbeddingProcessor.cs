using BeeMemoryBank.Core.Embeddings;
using BeeMemoryBank.Core.Exceptions;
using BeeMemoryBank.Core.Interfaces;
using BeeMemoryBank.Core.Services;
using BeeMemoryBank.Crypto;
using BeeMemoryBank.Sync.Search;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace BeeMemoryBank.Embeddings;

/// <summary>
/// Background service for processing articles with pending embeddings.
/// Runs only on nodes with can_generate_embeddings = true.
/// Generates and saves embedding projections for the articles whose vectors are behind (<see cref="ISearchStateRepository"/>).
/// While batches still have work the next one follows after a short pause; otherwise after the interval.
/// </summary>
public class PendingEmbeddingProcessor(
    IServiceScopeFactory scopeFactory,
    ILogger<PendingEmbeddingProcessor> logger,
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
    // manual drains) running ProcessPendingCoreAsync at the same time. Without this, two
    // concurrent runs could pull and re-process the same pending batch. PendingIndexProcessor has
    // the worse form of this hazard (duplicate segments that permanently crash the merge step);
    // here the same non-exclusive access would still mean duplicate embedding-generation work.
    private readonly SemaphoreSlim _runLock = new(1, 1);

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
                catch (ModelUnavailableException ex)
                {
                    logger.LogInformation("Embedding model is unavailable. Skipping pending embedding processing. Details: {Message}", ex.Message);
                }
                catch (VaultSealedException)
                {
                    // The database closed in the middle of the iteration (a lock): nothing failed; the next one waits for the unlock (spec 5.5).
                    logger.LogDebug("{Service} stopped an iteration: the database was closed", GetType().Name);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    logger.LogError(ex, "Error processing pending embeddings");
                }

                await Task.Delay(moreToDo ? _batchPause : _interval, stoppingToken);
            }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                if (!await BackgroundLoopGuard.DelayAfterFaultAsync(logger, nameof(PendingEmbeddingProcessor), ex, ++outerFailures, stoppingToken))
                    break;
            }
        }
    }

    /// <summary>
    /// Runs one batch. Returns the number processed, 0 if there was nothing to do, or -1 if
    /// another run (the periodic tick or a concurrent drain) is already in flight -- callers that
    /// care about the difference (see <see cref="DrainAllPendingAsync"/>) should back off and
    /// retry rather than treating -1 the same as "nothing pending".
    /// </summary>
    public async Task<int> ProcessPendingAsync(CancellationToken ct) => (await RunBatchAsync(ct)).Resolved;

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

        var nodeRepo = scope.ServiceProvider.GetRequiredService<INodeIdentityRepository>();
        var identity = await nodeRepo.GetAsync();
        if (identity == null || !identity.CanGenerateEmbeddings) return default;

        // Concept tag embeddings don't require session unlock — backfill unconditionally
        var conceptTagService = scope.ServiceProvider.GetRequiredService<ConceptTagService>();
        await conceptTagService.BackfillEmbeddingsAsync();

        // Article projections require an unlocked session (projection matrix is encrypted)
        if (!session.IsUnlocked) return default;

        var articleRepo = scope.ServiceProvider.GetRequiredService<IArticleRepository>();
        var projectionService = scope.ServiceProvider.GetRequiredService<EmbeddingProjectionService>();
        var embeddingGenerator = scope.ServiceProvider.GetRequiredService<IEmbeddingGenerator>();

        await projectionService.EnsureProjectionMatrixAsync();

        // A vector of another model or of a replaced matrix counts as behind, so both are picked up here by themselves.
        // ConceptTagService.BackfillEmbeddingsAsync does the equivalent check for concept tags a few lines up.
        var modelVersion = embeddingGenerator.Version;
        var pending = await articleRepo.GetEmbeddingPendingAsync(modelVersion, _batchSize);
        if (pending.Count == 0) return default;

        logger.LogInformation("Processing {Count} articles with pending embeddings", pending.Count);

        var matrix = await articleRepo.GetProjectionMatrixStampUnscopedAsync();
        var articleService = scope.ServiceProvider.GetRequiredService<ArticleService>();
        var key = await SearchFingerprint.LoadKeyAsync(articleRepo, session);

        int attempted = 0;
        int processed = 0;
        try
        {
            foreach (var article in pending)
            {
                if (ct.IsCancellationRequested) break;
                if (!session.IsUnlocked) break;
                attempted++;
                try
                {
                    // Decrypt the body for embedding generation
                    var plaintext = await articleService.GetContentAsync(article.Id);
                    var fingerprint = ProtectedContentCodec.IsProtected(plaintext) ? null : SearchFingerprint.Of(key, plaintext);
                    var state = await articleRepo.GetEmbeddedStateUnscopedAsync(article.Id);

                    // The same text, model and matrix (a new title or tag): the vectors stand, only the mark moves.
                    var stand = fingerprint is not null
                                && state?.Fingerprint is { } computed && computed.AsSpan().SequenceEqual(fingerprint)
                                && state.ModelVersion == modelVersion && state.Matrix == matrix
                                && article.EmbeddingProjection is { Length: > 0 };
                    if (!stand)
                        await projectionService.ProjectArticleAsync(article, plaintext);

                    // Only now, after every chunk is written, and for the version read above.
                    await articleRepo.MarkEmbeddedUnscopedAsync(article, modelVersion, matrix, fingerprint);
                    processed++;
                }
                catch (ModelUnavailableException)
                {
                    throw;
                }
                catch (Exception ex) when (ex is not (VaultSealedException or SessionLockedException or OperationCanceledException))
                {
                    logger.LogWarning(ex, "Failed to process article {ArticleId}", article.Id);
                    await articleRepo.RecordEmbeddingFailureUnscopedAsync(article.Id);
                }
            }
        }
        finally
        {
            Array.Clear(key);
        }

        if (processed > 0)
            logger.LogInformation("Processed embeddings: {Count}", processed);

        return (attempted, processed);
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
            var (attempted, processed) = await RunBatchAsync(ct);
            if (attempted == -1)
            {
                // Lock held by the periodic tick or a concurrent drain -- that's still making
                // progress, just not on this thread. Back off briefly and try again rather than
                // giving up as if there were nothing left pending.
                await Task.Delay(TimeSpan.FromSeconds(2), ct);
                continue;
            }
            if (attempted == 0) break;
            total += processed;
        }
        return total;
    }
}
