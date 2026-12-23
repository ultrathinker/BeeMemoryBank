using System.Collections.Concurrent;
using BeeMemoryBank.Core.Services;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace BeeMemoryBank.Sync.Tests;

public class SyncSchedulerOuterLoopTests
{
    [Fact]
    public void BackoffDelay_GrowsExponentiallyAndCapsAtMax()
    {
        var initial = TimeSpan.FromSeconds(5);
        var max = TimeSpan.FromMinutes(5);

        BackgroundLoopGuard.BackoffDelay(1, initial, max).Should().Be(TimeSpan.FromSeconds(5));
        BackgroundLoopGuard.BackoffDelay(2, initial, max).Should().Be(TimeSpan.FromSeconds(10));
        BackgroundLoopGuard.BackoffDelay(3, initial, max).Should().Be(TimeSpan.FromSeconds(20));
        BackgroundLoopGuard.BackoffDelay(7, initial, max).Should().Be(max);
        BackgroundLoopGuard.BackoffDelay(1000, initial, max).Should().Be(max);
    }

    [Fact]
    public async Task OuterException_LogsServiceName_AndContinuesLoop()
    {
        var calls = 0;
        var secondCallSeen = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var logger = new RecordingLogger<SyncScheduler>();
        var scopeFactory = new FaultingScopeFactory(() =>
        {
            var n = Interlocked.Increment(ref calls);
            if (n == 1)
                throw new InvalidOperationException("simulated outer fault");
            secondCallSeen.TrySetResult();
            throw new InvalidOperationException("stop after verifying retry");
        });
        var trigger = new SyncTrigger();
        var scheduler = new SyncScheduler(scopeFactory, logger, trigger, httpClientFactory: null!)
        {
            OuterFaultInitialDelay = TimeSpan.FromMilliseconds(20)
        };

        using var cts = new CancellationTokenSource();
        await scheduler.StartAsync(cts.Token);
        try
        {
            var done = await Task.WhenAny(secondCallSeen.Task, Task.Delay(TimeSpan.FromSeconds(5)));
            done.Should().Be(secondCallSeen.Task,
                "an unhandled exception in the outer part of ExecuteAsync must log and restart the loop instead of stopping the service permanently");

            Volatile.Read(ref calls).Should().BeGreaterThanOrEqualTo(2);
            logger.Errors.Should().Contain(m => m.Contains(nameof(SyncScheduler), StringComparison.Ordinal));
        }
        finally
        {
            cts.Cancel();
            await scheduler.StopAsync(CancellationToken.None);
            scheduler.Dispose();
        }
    }

    private sealed class FaultingScopeFactory(Action onCreateScope) : IServiceScopeFactory
    {
        public IServiceScope CreateScope()
        {
            onCreateScope();
            throw new InvalidOperationException("unreachable");
        }
    }

    private sealed class RecordingLogger<T> : ILogger<T>
    {
        public ConcurrentQueue<string> Errors { get; } = new();

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (logLevel >= LogLevel.Error)
                Errors.Enqueue(formatter(state, exception));
        }
    }
}
