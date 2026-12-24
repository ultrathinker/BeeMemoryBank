using System.Reflection;
using BeeMemoryBank.Core.Interfaces;
using BeeMemoryBank.Core.Services;
using BeeMemoryBank.Storage.Sqlite;

namespace BeeMemoryBank.Sync.Tests;

/// <summary>A write that fails on its way in must leave the process-wide event-write gate as it found it.</summary>
[Collection(ProcessGatesCollection.Name)]
public sealed class AuthoringGateTests : SyncTestFixture
{
    [Fact]
    public async Task AWriteRefusedAfterItEnteredTheGate_LeavesTheGateAgain()
    {
        await InitService.InitializeAsync("admin", "Node", "syncTestPassword");
        await Session.UnlockAsync("syncTestPassword");
        var log = DispatchProxy.Create<IEventLogRepository, FailingClockRead>();
        var reads = (FailingClockRead)(object)log;
        reads.Inner = EventLogRepo;
        var logger = new EventLogger(NodeRepo, log, Clock, new NullActorProvider(), new SyncTrigger(), Session,
            new BlobRepository(Factory));
        var begin = async () => (await logger.BeginAuthoringAsync()).Dispose();

        reads.Fail = true;
        await begin.Should().ThrowAsync<InvalidOperationException>();
        (await GateIsFreeAsync()).Should().BeTrue("the refused write holds nothing");

        // Inside another operation: the outer one keeps the gate, and only it.
        reads.Fail = false;
        using (await logger.BeginAuthoringAsync())
        {
            reads.Fail = true;
            await begin.Should().ThrowAsync<InvalidOperationException>();
            (await GateIsFreeAsync()).Should().BeFalse("the outer operation still runs");
        }
        (await GateIsFreeAsync()).Should().BeTrue();

        // And the next one takes it again: the nesting was counted right.
        reads.Fail = false;
        using (await logger.BeginAuthoringAsync())
            (await GateIsFreeAsync()).Should().BeFalse();
        (await GateIsFreeAsync()).Should().BeTrue();
    }

    private static async Task<bool> GateIsFreeAsync()
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromMilliseconds(500));
        try
        {
            using (await EventWriteGate.Instance.QuiesceAsync(limit.Token)) return true;
        }
        catch (OperationCanceledException)
        {
            return false;
        }
    }

    public class FailingClockRead : DispatchProxy
    {
        public IEventLogRepository Inner = null!;
        public bool Fail;

        protected override object? Invoke(MethodInfo? method, object?[]? args)
        {
            if (Fail && method!.Name == nameof(IEventLogRepository.GetMaxLamportTimestampAsync))
                throw new InvalidOperationException("The database is closed.");
            return method!.Invoke(Inner, args);
        }
    }
}
