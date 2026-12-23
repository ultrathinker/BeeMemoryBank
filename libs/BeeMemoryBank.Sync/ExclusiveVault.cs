using BeeMemoryBank.Core.Services;

namespace BeeMemoryBank.Sync;

/// <summary>What an operation that needs the bank to itself holds off, besides the sync sessions, the event writes and the heavy operations.</summary>
public sealed record ExclusiveVaultOptions
{
    /// <summary>How long each step waits for the ones in flight.</summary>
    public static readonly TimeSpan DefaultWait = TimeSpan.FromSeconds(120);

    /// <summary>
    /// Holds local writes off and waits for the ones in flight (the exclusive side of the authoring barrier): an operation that changes a
    /// key, or replaces the content under the writers. Null on a host that authors nothing.
    /// </summary>
    public Func<TimeSpan, CancellationToken, Task<IDisposable>>? HoldAuthoring { get; init; }

    /// <summary>The node's sync loop, when it has one: paused. Sync sessions of any other caller are held off whether or not it is given.</summary>
    public SyncScheduler? Scheduler { get; init; }

    public TimeSpan Wait { get; init; } = DefaultWait;

    /// <summary>The wait of <see cref="HoldAuthoring"/>, when it differs from <see cref="Wait"/>.</summary>
    public TimeSpan? AuthoringWait { get; init; }

    /// <summary>The caller already holds the heavy-operation lock (<see cref="ExclusiveVault.HoldHeavyAsync"/>) and gives it back itself.</summary>
    public bool HeavyOperationHeld { get; init; }
}

/// <summary>A step of <see cref="ExclusiveVault.EnterAsync"/> whose wait ran out; everything taken before it was given back.</summary>
public sealed class ExclusiveVaultBusyException(string step, Exception? inner = null)
    : TimeoutException($"The node is busy: {step} did not finish in time. Nothing was changed; try again in a moment.", inner)
{
    public string Step { get; } = step;
}

/// <summary>
/// The one order in which everything that rewrites or replaces the bank as a whole (a key rotation, a wipe or a seed of a blind node, a
/// network restore, encrypting the node) holds the others off. Each step is taken only when whoever is waited for at it can still get
/// everything it needs to finish: what a later step closes is still open to it.
///
/// <list type="number">
/// <item>the key-operation lock, where a key changes (the caller's: it never waits);</item>
/// <item>the heavy-operation lock: a log compaction holds it while it authors its checkpoint;</item>
/// <item>the sync loop paused (the cycle running finishes, and may still author);</item>
/// <item>every sync session finished (a session needs the authoring barrier and the event gate for its events);</item>
/// <item>the authoring barrier, exclusive (<see cref="ExclusiveVaultOptions.HoldAuthoring"/>): before the event gate, because a local write
/// holds it while it waits for that gate;</item>
/// <item>the event-write gate closed;</item>
/// <item>the database connections, where the file is replaced or the tables are wiped (the caller's, in its own flow:
/// <c>DbConnectionFactory.BeginQuiesce</c> and <c>WaitDrainedAsync</c>).</item>
/// </list>
///
/// <para>The pause of the sync loop is shared (a flow that already holds one may run an operation that asks again); the sessions' gate and
/// the heavy-operation lock are what keep two of these operations apart.</para>
///
/// <para>Every wait has a limit and takes the cancellation. The caller that writes events while it holds the gate marks its flow
/// (<see cref="EventWriteGate.EnterOwnerFlow"/>) itself: a mark set in here would not reach it.</para>
/// </summary>
public static class ExclusiveVault
{
    /// <summary>
    /// The first step on its own, for an operation that reads and checks the bank before it takes the rest (a key rotation): nothing that
    /// replaces or bulk-rewrites the database runs between the check and the change. The later <see cref="EnterAsync"/> is told it is held.
    /// </summary>
    public static async Task<IDisposable> HoldHeavyAsync(TimeSpan? wait = null, CancellationToken ct = default)
    {
        if (!await HeavyOperationLock.Instance.WaitAsync(wait ?? ExclusiveVaultOptions.DefaultWait, ct))
            throw new ExclusiveVaultBusyException("another heavy operation");
        return new HeavyHold();
    }

    private sealed class HeavyHold : IDisposable
    {
        private int _released;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _released, 1) == 0) HeavyOperationLock.Instance.Release();
        }
    }

    public static async Task<ExclusiveVaultHold> EnterAsync(ExclusiveVaultOptions options, CancellationToken ct = default)
    {
        var hold = new ExclusiveVaultHold();
        try
        {
            if (!options.HeavyOperationHeld)
            {
                if (!await HeavyOperationLock.Instance.WaitAsync(options.Wait, ct))
                    throw new ExclusiveVaultBusyException("another heavy operation");
                hold.HoldsHeavy = true;
            }
            if (options.Scheduler is { } scheduler)
                hold.Loop = await Bounded("the sync loop", options.Wait, ct, token => scheduler.PauseAsync(token));
            hold.Sessions = await Bounded("a sync session", options.Wait, ct, token => EventWriteGate.SyncSessions.QuiesceAsync(token));
            if (options.HoldAuthoring is { } authoring)
                hold.Authoring = await Bounded("a local write", options.AuthoringWait ?? options.Wait, ct,
                    token => authoring(options.AuthoringWait ?? options.Wait, token));
            hold.Events = await Bounded("an event write", options.Wait, ct, token => EventWriteGate.Instance.QuiesceAsync(token));
            return hold;
        }
        catch
        {
            hold.Dispose();
            throw;
        }
    }

    private static async Task<IDisposable> Bounded(
        string step, TimeSpan wait, CancellationToken ct, Func<CancellationToken, Task<IDisposable>> enter)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(wait);
        try
        {
            return await enter(limit.Token);
        }
        catch (OperationCanceledException ex) when (!ct.IsCancellationRequested)
        {
            throw new ExclusiveVaultBusyException(step, ex);
        }
        catch (TimeoutException ex)
        {
            throw new ExclusiveVaultBusyException(step, ex);
        }
    }
}

/// <summary>What <see cref="ExclusiveVault.EnterAsync"/> took; disposing gives the heavy-operation lock back first, then opens the gates.</summary>
public sealed class ExclusiveVaultHold : IDisposable
{
    internal IDisposable? Authoring;
    internal IDisposable? Loop;
    internal IDisposable? Sessions;
    internal IDisposable? Events;
    internal bool HoldsHeavy;

    /// <summary>Lets writes go on while the sync loop stays paused (a follow-up that writes but must not sync yet).</summary>
    public void ReleaseWrites()
    {
        Interlocked.Exchange(ref Events, null)?.Dispose();
        Interlocked.Exchange(ref Authoring, null)?.Dispose();
    }

    /// <summary>
    /// The bank is rewritten: writes and sync go on (the follow-up may author events), the heavy-operation lock stays until this is disposed.
    /// </summary>
    public void Resume()
    {
        ReleaseWrites();
        Interlocked.Exchange(ref Sessions, null)?.Dispose();
        Interlocked.Exchange(ref Loop, null)?.Dispose();
    }

    public void Dispose()
    {
        if (HoldsHeavy)
        {
            HoldsHeavy = false;
            HeavyOperationLock.Instance.Release();
        }
        Resume();
    }
}
