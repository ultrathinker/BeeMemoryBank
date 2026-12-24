using BeeMemoryBank.Storage.Sqlite;

namespace BeeMemoryBank.Sync;

/// <summary>One run of events received from another node (<see cref="EventApplier.BeginReceiveBatch"/>).</summary>
public sealed class EventReceiveBatch(ReceiveBatch? connections, IDisposable folders, Action<EventReceiveBatch> ended) : IDisposable
{
    // The longest a batch stands still for one local write; a person's edit takes some tens of milliseconds.
    private static readonly TimeSpan MostGiven = TimeSpan.FromMilliseconds(250);

    private long _seen = -1;

    internal bool Ended { get; private set; }

    /// <summary>Everything applied so far is on disk when this returns.</summary>
    public void Persist() => connections?.Persist();

    internal async ValueTask GiveWayAsync() => _seen = await EventWriteGate.Instance.LetAuthoringGoFirstAsync(_seen, MostGiven);

    public void Dispose()
    {
        Ended = true;
        try
        {
            ended(this);
            folders.Dispose();
        }
        finally
        {
            connections?.Dispose();
        }
    }
}
