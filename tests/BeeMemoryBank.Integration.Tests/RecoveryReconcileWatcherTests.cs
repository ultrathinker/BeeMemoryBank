using BeeMemoryBank.Api.Services.Recovery;
using BeeMemoryBank.Core.Interfaces;
using BeeMemoryBank.Core.Services;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace BeeMemoryBank.Integration.Tests;

public sealed class RecoveryReconcileWatcherTests
{
    [Fact]
    public async Task OuterLoopRestart_PreservesObservedFingerprint_AndReconcilesWhenKeyChanges()
    {
        var session = new SessionService(null!);
        var dek1 = new byte[32];
        dek1[0] = 1;
        var dek2 = new byte[32];
        dek2[0] = 2;
        session.UnlockWithDek(dek1);

        var reconciled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var scopeCalls = 0;
        var faultInjected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var services = new ServiceCollection();
        services.AddScoped<IRecoveryReconciler>(_ => new SignalReconciler(() => reconciled.TrySetResult()));
        using var provider = services.BuildServiceProvider();

        var scopeFactory = new FaultOnceScopeFactory(provider.GetRequiredService<IServiceScopeFactory>(), () =>
        {
            var n = Interlocked.Increment(ref scopeCalls);
            // Call 1: WaitUsableAsync on tick 1 -> records dek1 fingerprint as reconciledFor.
            // Call 2: WaitUsableAsync on tick 2 -> faults the outer loop and swaps DEK to dek2.
            if (n == 2)
            {
                session.SwapMasterDek(dek2);
                faultInjected.TrySetResult();
                throw new InvalidOperationException("simulated outer fault");
            }
        });

        var watcher = new RecoveryReconcileWatcher(scopeFactory, session, NullLogger<RecoveryReconcileWatcher>.Instance)
        {
            CheckInterval = TimeSpan.FromMilliseconds(20),
            OuterFaultInitialDelay = TimeSpan.FromMilliseconds(20),
        };

        using var cts = new CancellationTokenSource();
        await watcher.StartAsync(cts.Token);
        try
        {
            await faultInjected.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var winner = await Task.WhenAny(reconciled.Task, Task.Delay(TimeSpan.FromSeconds(1)));
            winner.Should().Be(reconciled.Task,
                "a restart of the outer loop must not forget the previously observed key fingerprint");
        }
        finally
        {
            cts.Cancel();
            await watcher.StopAsync(CancellationToken.None);
            watcher.Dispose();
            session.Lock();
        }
    }

    private sealed class SignalReconciler(Action onReconcile) : IRecoveryReconciler
    {
        public Task ReconcileAsync(CancellationToken ct)
        {
            onReconcile();
            return Task.CompletedTask;
        }
    }

    private sealed class FaultOnceScopeFactory(IServiceScopeFactory inner, Action onCreateScope) : IServiceScopeFactory
    {
        public IServiceScope CreateScope()
        {
            onCreateScope();
            return inner.CreateScope();
        }
    }
}
