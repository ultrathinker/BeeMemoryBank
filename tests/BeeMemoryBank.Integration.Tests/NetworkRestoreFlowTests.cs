using System.Security.Cryptography;
using System.Text.Json;
using BeeMemoryBank.Api.Services;
using BeeMemoryBank.Api.Models;
using BeeMemoryBank.Core.Services;
using BeeMemoryBank.Core.Interfaces;
using BeeMemoryBank.Core.Models;
using BeeMemoryBank.Storage.Sqlite;
using BeeMemoryBank.Sync;
using Dapper;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace BeeMemoryBank.Integration.Tests;

/// <summary>
/// A network restore from the start of the flow to its end, on a node that holds its own restore file (the node that started it), with nothing
/// running beside it: "Continue without backup", the lock at the end, and what the state row says.
/// </summary>
[Collection(HeavyOperationCollection.Name)]
public sealed class NetworkRestoreFlowTests(SealedNodeTemplate template) : IClassFixture<SealedNodeTemplate>
{
    private sealed class Flow : IDisposable
    {
        public required SealedNode Node { get; init; }
        public required ServiceProvider Services { get; init; }
        public required RestoreInitiatorService Service { get; init; }
        public required SnapshotService Snapshots { get; init; }
        public required List<string> FollowUps { get; init; }
        public required SyncEvent Event { get; init; }
        public required RestoreNetworkEventPayload Payload { get; init; }

        public void Dispose()
        {
            Services.Dispose();
            Node.Dispose();
        }
    }

    private async Task<Flow> ArrangeAsync()
    {
        var node = await SealedNode.CreateAsync(template);
        var followUps = new List<string>();
        var snapshots = new SnapshotService(node.Dir, node.Factory, node.NodeRepo, new NullLamportClock(),
            replayShieldRepo: new RestoreReplayShieldRepository(node.Factory), whitelistRepo: new WhitelistRepository(node.Factory),
            keys: new SessionSnapshotKeyOperations(node.Session))
        {
            AfterRestoreAsync = () => { followUps.Add("ran"); return Task.CompletedTask; },
        };
        var snapshot = await snapshots.CreateAsync(filterSecrets: false, sign: false);
        using (var c = node.Factory.CreateConnection())
            c.Execute(@"INSERT INTO tbl_folder (id, path, name, status, lamport_ts, created_at, updated_at)
                        VALUES (@id, '/Written-after-the-snapshot', 'Written-after-the-snapshot', 'A', 1, '2026-01-01T00:00:00Z', '2026-01-01T00:00:00Z')",
                new { id = Guid.NewGuid() });

        var services = new ServiceCollection()
            .AddSingleton<IRestoreEventStateRepository>(new RestoreEventStateRepository(node.Factory))
            .AddSingleton<INodeIdentityRepository>(node.NodeRepo)
            .AddSingleton<IWhitelistRepository>(new WhitelistRepository(node.Factory))
            .AddSingleton<IEventLogRepository>(new EventLogRepository(node.Factory))
            .BuildServiceProvider();
        var service = new RestoreInitiatorService(snapshots, services.GetRequiredService<IServiceScopeFactory>(), node.Session,
            null!, node.Factory, new MaintenanceModeService(), NullLogger<RestoreInitiatorService>.Instance, node.Dir);

        var eventId = Guid.NewGuid();
        var pending = Path.Combine(node.Dir, "snapshots", "restore-pending");
        Directory.CreateDirectory(pending);
        var file = Path.Combine(pending, $"{eventId}.bin");
        File.Copy(snapshots.GetSnapshotPath(snapshot.FileName), file);
        var payload = new RestoreNetworkEventPayload(Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(file))),
            DateTime.UtcNow.ToString("O"), new FileInfo(file).Length, DateTime.UtcNow.AddDays(1).ToString("O"), "http://localhost", true);
        var restoreEvent = new SyncEvent
        {
            EventId = eventId, NodeId = (await node.NodeRepo.GetAsync())!.NodeId, LamportTs = 100, EventType = "restore_network",
            Payload = JsonSerializer.Serialize(payload), Signature = new byte[64], ProtocolVersion = 1, CreatedAt = DateTime.UtcNow,
        };
        await services.GetRequiredService<IEventLogRepository>().AppendAsync(restoreEvent);
        return new Flow { Node = node, Services = services, Service = service, Snapshots = snapshots, FollowUps = followUps, Event = restoreEvent, Payload = payload };
    }

    private static long FoldersWrittenSince(SealedNode node)
    {
        using var c = node.Factory.CreateConnection();
        return c.ExecuteScalar<long>("SELECT COUNT(*) FROM tbl_folder WHERE path = '/Written-after-the-snapshot'");
    }

    [Fact]
    public async Task Continue_without_backup_applies_the_restore_to_the_end()
    {
        using var flow = await ArrangeAsync();
        var states = flow.Services.GetRequiredService<IRestoreEventStateRepository>();
        var now = DateTime.UtcNow.ToString("O");
        await states.UpsertAsync(new RestoreEventStateRow(flow.Event.EventId.ToString(), RestoreEventState.Failed, null, false, null,
            "Insufficient disk space for backup", now, now));

        await flow.Service.ContinueWithoutBackupAsync(flow.Event.EventId.ToString(), SealedNodeTemplate.Password);

        flow.Service.GetProgress().CurrentStep.Should().Be(RestoreFlowStep.Completed);
        (await states.GetAsync(flow.Event.EventId.ToString()))!.State.Should().Be(RestoreEventState.Applied);
        FoldersWrittenSince(flow.Node).Should().Be(0, "the snapshot is what the node holds now");
    }

    [Fact]
    public async Task No_error_after_the_content_was_replaced_reports_the_restore_as_failed()
    {
        using var flow = await ArrangeAsync();
        flow.Snapshots.AfterCommit = () => throw new SqliteException("database is busy", 5);

        await flow.Service.AcceptRestoreAsync(flow.Event.EventId.ToString(), flow.Payload, flow.Event);

        var progress = flow.Service.GetProgress();
        progress.CurrentStep.Should().Be(RestoreFlowStep.Completed);
        progress.Warnings.Should().NotBeNullOrEmpty("the administrator hears that something after it did not work");
        (await flow.Services.GetRequiredService<IRestoreEventStateRepository>().GetAsync(flow.Event.EventId.ToString()))!.State
            .Should().Be(RestoreEventState.Applied);
        FoldersWrittenSince(flow.Node).Should().Be(0, "the content was replaced");
        flow.FollowUps.Should().ContainSingle("the step that failed costs itself only: the removals are still applied");
    }

    [Fact]
    public async Task A_restore_that_is_not_committed_leaves_no_mark_of_a_replaced_database()
    {
        using var flow = await ArrangeAsync();
        flow.Snapshots.BeforeCommit = () => throw new SqliteException("database is busy", 5);

        var run = () => flow.Service.AcceptRestoreAsync(flow.Event.EventId.ToString(), flow.Payload, flow.Event);

        await run.Should().ThrowAsync<SqliteException>();
        FoldersWrittenSince(flow.Node).Should().Be(1, "nothing was replaced");
        DatabaseReplaced.IsPending(flow.Node.Dir).Should().BeFalse("the next start has nothing to follow");
    }

    [Fact]
    public async Task A_restore_that_finds_the_node_busy_waits_for_it_instead_of_failing()
    {
        using var flow = await ArrangeAsync();
        var states = flow.Services.GetRequiredService<IRestoreEventStateRepository>();
        var eventId = flow.Event.EventId.ToString();
        flow.Service.VaultWait = TimeSpan.FromMilliseconds(200);
        flow.Service.BusyRetry = TimeSpan.FromMilliseconds(100);

        Task restore;
        await HeavyOperationLock.Instance.WaitAsync();
        try
        {
            restore = flow.Service.AcceptRestoreAsync(eventId, flow.Payload, flow.Event);
            await Task.Delay(TimeSpan.FromSeconds(3));
            restore.IsCompleted.Should().BeFalse("it waits for the other operation: " + restore.Exception?.GetBaseException().GetType().Name);
            (await states.GetAsync(eventId))!.State.Should().NotBe(RestoreEventState.Failed, "nothing is wrong with the restore");
        }
        finally
        {
            HeavyOperationLock.Instance.Release();
        }
        await restore;

        (await states.GetAsync(eventId))!.State.Should().Be(RestoreEventState.Applied);
        FoldersWrittenSince(flow.Node).Should().Be(0);
    }

    /// <summary>A node stopped during the wait must not be found in the middle of a replacement: the next start reads the row.</summary>
    [Fact]
    public async Task While_it_only_waits_for_the_node_its_row_says_pending_not_applying()
    {
        using var flow = await ArrangeAsync();
        var states = flow.Services.GetRequiredService<IRestoreEventStateRepository>();
        var eventId = flow.Event.EventId.ToString();

        Task? restore = null;
        await HeavyOperationLock.Instance.WaitAsync();
        try
        {
            restore = flow.Service.AcceptRestoreAsync(eventId, flow.Payload, flow.Event);
            for (var i = 0; i < 300 && flow.Service.GetProgress().CurrentStep != RestoreFlowStep.ApplyingSnapshot; i++)
                await Task.Delay(100);
            await Task.Delay(500);   // inside its wait for the heavy operation by now

            (await states.GetAsync(eventId))!.State.Should().Be(RestoreEventState.Pending);
        }
        finally
        {
            HeavyOperationLock.Instance.Release();
            if (restore is not null) await restore;
        }

        (await states.GetAsync(eventId))!.State.Should().Be(RestoreEventState.Applied);
    }

    [Fact]
    public async Task The_lock_at_the_end_does_not_wait_for_a_connection_of_the_restore_itself()
    {
        using var flow = await ArrangeAsync();
        var openAtLock = -1;
        flow.Node.Session.Locked += () => openAtLock = flow.Node.Factory.OpenConnections;

        await flow.Service.AcceptRestoreAsync(flow.Event.EventId.ToString(), flow.Payload, flow.Event);

        openAtLock.Should().Be(0, "a lock closes the database, which waits for every connection still open");
        (await flow.Services.GetRequiredService<IRestoreEventStateRepository>().GetAsync(flow.Event.EventId.ToString()))!.State
            .Should().Be(RestoreEventState.Applied, "also the node that started the restore records what became of it");
    }
}
