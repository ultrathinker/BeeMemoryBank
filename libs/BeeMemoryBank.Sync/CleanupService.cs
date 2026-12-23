using BeeMemoryBank.Core.Interfaces;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace BeeMemoryBank.Sync;

/// <summary>
/// Background periodic cleanup service:
/// — purges ciphertexts of soft-deleted articles after 30 days
/// — deletes expired tombstones (60 days)
/// — deletes expired conflict versions (7 days)
/// — hard-deletes soft-deleted comments after 90 days
/// </summary>
public class CleanupService(
    IServiceScopeFactory scopeFactory,
    ILogger<CleanupService> logger,
    TimeSpan? interval = null) : BackgroundService
{
    private readonly TimeSpan _interval = interval ?? TimeSpan.FromHours(1);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var outerFailures = 0;
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
            // First run 10 seconds after startup
            await Task.Delay(TimeSpan.FromSeconds(10), stoppingToken);

            while (!stoppingToken.IsCancellationRequested)
            {
                await scopeFactory.WaitUsableAsync(stoppingToken);

                try
                {
                    await RunCleanupAsync(stoppingToken);
                }
                catch (VaultSealedException)
                {
                    // The database closed in the middle of the iteration (a lock): nothing failed; the next one waits for the unlock (spec 5.5).
                    logger.LogDebug("{Service} stopped an iteration: the database was closed", GetType().Name);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    logger.LogError(ex, "Error during cleanup");
                }

                await Task.Delay(_interval, stoppingToken);
            }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                if (!await BeeMemoryBank.Core.Services.BackgroundLoopGuard.DelayAfterFaultAsync(logger, nameof(CleanupService), ex, ++outerFailures, stoppingToken))
                    break;
            }
        }
    }

    /// <summary>One pass; internal for the tests, which do not wait for the start delay.</summary>
    internal async Task RunCleanupAsync(CancellationToken ct)
    {
        using var scope = scopeFactory.CreateScope();
        var now = DateTime.UtcNow;

        var bodyRepo = scope.ServiceProvider.GetRequiredService<IArticleBodyRepository>();
        var tombstoneRepo = scope.ServiceProvider.GetRequiredService<ITombstoneRepository>();
        var conflictRepo = scope.ServiceProvider.GetRequiredService<IConflictVersionRepository>();

        // Purge ciphertexts for articles soft-deleted more than 30 days ago
        var ciphertextCutoff = now.AddDays(-30);
        var purged = await bodyRepo.PurgeForDeletedArticlesOlderThanAsync(ciphertextCutoff);
        if (purged > 0)
            logger.LogInformation("Cleanup: purged {Count} ciphertexts (articles deleted before {Cutoff:yyyy-MM-dd})",
                purged, ciphertextCutoff);

        // Delete expired tombstones (older than 60 days)
        var tombstonesDeleted = await tombstoneRepo.DeleteExpiredAsync(now);
        if (tombstonesDeleted > 0)
            logger.LogInformation("Cleanup: deleted {Count} expired tombstones", tombstonesDeleted);

        // Delete expired conflict versions (older than 7 days)
        var conflictsDeleted = await conflictRepo.DeleteExpiredAsync(now);
        if (conflictsDeleted > 0)
            logger.LogInformation("Cleanup: deleted {Count} expired conflict versions", conflictsDeleted);

        // Purge soft-deleted comments older than 90 days
        var commentRepo = scope.ServiceProvider.GetRequiredService<ICommentRepository>();
        var commentsCutoff = now.AddDays(-90);
        var purgedComments = await commentRepo.PurgeSoftDeletedOlderThanAsync(commentsCutoff);
        if (purgedComments > 0)
            logger.LogInformation("Cleanup: purged {Count} soft-deleted comments (deleted before {Cutoff:yyyy-MM-dd})",
                purgedComments, commentsCutoff);

        var db = scope.ServiceProvider.GetService<IDbConnectionFactory>();
        // Before the clean-up looks for orphans: a link left waiting beside its attachment is made.
        if (db != null && scope.ServiceProvider.GetService<IMediaRepository>() is { } media
            && scope.ServiceProvider.GetService<IArticleRepository>() is { } articles)
            await WaitingLinks.MakeAllHereAsync(db, media, articles, logger);

        // Purge media for soft-deleted articles (30 days)
        await CleanupMediaAsync(scope, now);
        // Links whose attachment has not come in 30 days, and refused ones that keep nothing any more
        if (db != null)
            await WaitingLinks.ForgetOlderThanAsync(db, now.AddDays(-30));

        // Blob store garbage collection — LAST, after the purges above have removed the rows that
        // referenced blobs (bodies of long-deleted articles, expired conflict copies), so those
        // blobs are swept in this same pass rather than next hour's. The grace period is what
        // makes the sweep safe against in-flight writers and against a pushed blob whose event is
        // still one HTTP request away; see IBlobRepository.SweepUnreferencedAsync.
        var blobRepo = scope.ServiceProvider.GetRequiredService<IBlobRepository>();
        var sweptBlobs = await blobRepo.SweepUnreferencedAsync(now - BlobGracePeriod);
        if (sweptBlobs > 0)
            logger.LogInformation("Cleanup: swept {Count} unreferenced blobs", sweptBlobs);
    }

    /// <summary>
    /// How long a blob is immune to garbage collection after it is stored. Two hours is far
    /// beyond any real gap between "blob stored" and "referencing row committed" (a transaction,
    /// or two consecutive sync requests) while still short enough that the store never carries
    /// much dead weight. Exposed for tests.
    /// </summary>
    public static readonly TimeSpan BlobGracePeriod = TimeSpan.FromHours(2);

    private async Task CleanupMediaAsync(IServiceScope scope, DateTime now)
    {
        var mediaRepo = scope.ServiceProvider.GetService<IMediaRepository>();
        if (mediaRepo == null) return; // media feature not registered

        var mediaOptions = scope.ServiceProvider.GetService<Core.Services.MediaStorageOptions>();
        var mediaDir = mediaOptions?.MediaDir;
        if (string.IsNullOrEmpty(mediaDir)) return;

        // A row is picked first and removed one at a time, while sync and requests go on: each removal asks again, in the
        // deleting statement, and only a row that went takes its file and is counted.

        // Purge soft-deleted media (article was deleted > 30 days ago)
        var deletedCutoff = now.AddDays(-30);
        var expired = 0;
        foreach (var m in await mediaRepo.GetDeletedOlderThanAsync(deletedCutoff))
            if (await mediaRepo.DeleteExpiredAsync(m.Id, deletedCutoff, () => RemoveMediaFile(mediaDir, m.Id)))
                expired++;
        if (expired > 0)
            logger.LogInformation("Cleanup: purged {Count} deleted media files", expired);

        // Purge orphaned media (uploaded but never linked to an article, > 24 hours). A blind node stores a sealed article
        // without applying it, so nothing there ever links what waits for one: removing it would take it out of the copy.
        // Anywhere else, what waits for an article that is here is linked first.
        await mediaRepo.AttachAllAwaitingAsync();
        var orphanCutoff = now.AddHours(-24);
        var orphans = await mediaRepo.GetOrphanedOlderThanAsync(orphanCutoff);
        if (scope.ServiceProvider.GetService<INodeRole>() is { IsBlind: true })
            orphans.RemoveAll(m => Core.Models.Media.IsAwaiting(m.UploadedBy));
        var removed = 0;
        foreach (var m in orphans)
            if (await mediaRepo.DeleteOrphanAsync(m.Id, orphanCutoff, () => RemoveMediaFile(mediaDir, m.Id)))
                removed++;
        if (removed > 0)
            logger.LogInformation("Cleanup: purged {Count} orphaned media files", removed);
    }

    private void RemoveMediaFile(string mediaDir, Guid mediaId)
    {
        var encPath = Path.Combine(mediaDir, $"{mediaId}.enc");
        try { File.Delete(encPath); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            if (!File.Exists(encPath))
                logger.LogWarning(ex, "Media file already gone during cleanup: {Path}", encPath);
        }
    }
}
