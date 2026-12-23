using Microsoft.Extensions.Logging;

namespace BeeMemoryBank.Core.Services;

/// <summary>
/// Keeps a <c>BackgroundService</c> loop running after an unexpected exception escapes its own
/// iteration handling: logs the failure with the service name and waits with capped exponential
/// backoff before the caller re-enters its loop.
/// </summary>
public static class BackgroundLoopGuard
{
    public static readonly TimeSpan InitialDelay = TimeSpan.FromSeconds(5);
    public static readonly TimeSpan MaxDelay = TimeSpan.FromMinutes(5);

    /// <summary>
    /// Computes the restart delay for the given 1-based consecutive failure count, capped at
    /// <see cref="MaxDelay"/>.
    /// </summary>
    public static TimeSpan BackoffDelay(int failureCount, TimeSpan? initial = null, TimeSpan? max = null)
    {
        var baseDelay = initial ?? InitialDelay;
        var cap = max ?? MaxDelay;
        if (failureCount <= 1) return baseDelay <= cap ? baseDelay : cap;
        // Clamp exponent so Math.Pow never overflows after long-running repeated faults.
        var multiplier = Math.Pow(2, Math.Min(failureCount - 1, 20));
        var ms = Math.Min(baseDelay.TotalMilliseconds * multiplier, cap.TotalMilliseconds);
        return TimeSpan.FromMilliseconds(ms);
    }

    /// <summary>
    /// Logs an unexpected failure with the service name and delays with capped exponential backoff.
    /// Returns <c>true</c> if the loop should continue, or <c>false</c> if <paramref name="ct"/>
    /// was cancelled during the delay.
    /// </summary>
    public static async Task<bool> DelayAfterFaultAsync(
        ILogger? logger,
        string serviceName,
        Exception ex,
        int consecutiveFailures,
        CancellationToken ct,
        TimeSpan? initial = null,
        TimeSpan? max = null)
    {
        var delay = BackoffDelay(consecutiveFailures, initial, max);
        logger?.LogError(
            ex,
            "{Service} encountered an unhandled exception (failure {Failure}); restarting loop in {Delay}",
            serviceName,
            consecutiveFailures,
            delay);
        try
        {
            await Task.Delay(delay, ct).ConfigureAwait(false);
            return !ct.IsCancellationRequested;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return false;
        }
    }
}
