using BeeMemoryBank.Core.Models;
using BeeMemoryBank.Storage.Sqlite;
using BeeMemoryBank.Sync;
using FluentAssertions;
using Xunit;

namespace BeeMemoryBank.Sync.Tests;

/// <summary>What a log no longer holds but the data does: the ids recorded before rows go, and the positions a join inherits.</summary>
public class CoveredEventsTests : IAsyncLifetime
{
    private sealed class Fixture : SyncTestFixture { }

    private readonly Fixture _node = new();

    public Task InitializeAsync() => _node.InitializeAsync();

    public Task DisposeAsync() => _node.DisposeAsync();

    /// <summary>A network restore imports the rows of the backup as they are on the wire: a sealed one keeps no clear type.</summary>
    [Fact]
    public async Task ASealedRowWithNoLocalType_IsRecordedToo()
    {
        var evt = new SyncEvent
        {
            EventId = Guid.NewGuid(), NodeId = Guid.NewGuid(), LamportTs = 1, EventType = EventTypes.Sealed, Payload = "{}",
            Signature = new byte[64], ProtocolVersion = 4, CreatedAt = DateTime.UtcNow,
        };
        await _node.EventLogRepo.AppendAsync(evt);

        using (var conn = _node.Factory.CreateConnection())
            await CoveredEvents.RecordAsync(conn, null);

        (await CoveredEvents.ContainsAsync(_node.Factory, evt.EventId)).Should().BeTrue();
    }

    [Fact]
    public async Task AnInheritedPositionMovesForwardOnce_AndAPulledOneNever()
    {
        var positions = new SyncPositionRepository(_node.Factory);
        var inherited = Guid.NewGuid();
        var pulled = Guid.NewGuid();
        await positions.UpsertAsync(new SyncPosition { RemoteNodeId = inherited, LastSequenceNum = 5, UpdatedAt = SyncPosition.NeverPulled });
        await positions.UpsertAsync(new SyncPosition { RemoteNodeId = pulled, LastSequenceNum = 5, UpdatedAt = DateTime.UtcNow });

        (await positions.TryAdoptAsync(inherited, 4)).Should().BeFalse("never backwards");
        (await positions.TryAdoptAsync(inherited, 9)).Should().BeTrue();
        (await positions.TryAdoptAsync(inherited, 12)).Should().BeFalse("it is this node's own now");
        (await positions.TryAdoptAsync(pulled, 9)).Should().BeFalse();

        (await positions.GetAsync(inherited))!.LastSequenceNum.Should().Be(9);
    }
}
