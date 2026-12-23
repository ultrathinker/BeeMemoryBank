using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using BeeMemoryBank.Api.Services;
using BeeMemoryBank.Core.Exceptions;
using BeeMemoryBank.Core.Interfaces;
using BeeMemoryBank.Core.Models;
using BeeMemoryBank.Core.Services;
using BeeMemoryBank.Crypto;
using BeeMemoryBank.Storage.Sqlite;
using BeeMemoryBank.Sync;
using BeeMemoryBank.Sync.DekRotation;
using Dapper;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace BeeMemoryBank.Integration.Tests;

/// <summary>
/// A key rotation has the bank to itself: it waits for the sync cycle in flight, local writes wait for it and none is left under the old key,
/// and it reports "Completed" only once its locks are free.
/// </summary>
[Collection(HeavyOperationCollection.Name)]
public class DekRotationExclusionTests : IAsyncLifetime
{
    private const string Password = "exclusionPwd1!";

    /// <summary>Holds the rotation in its clean-up (the compaction that runs after it), where "Completed" is still to come.</summary>
    private sealed class CleanUpGate
    {
        public volatile bool Armed;
        public readonly TaskCompletionSource Reached = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly TaskCompletionSource Release = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task HoldAsync()
        {
            if (!Armed) return;
            Reached.TrySetResult();
            await Release.Task.WaitAsync(TimeSpan.FromSeconds(30));
        }
    }

    private readonly CleanUpGate _gate = new();
    private readonly BmbWebApplicationFactory _factory = new();
    private HttpClient _client = null!;

    public async Task InitializeAsync()
    {
        _client = _factory.CreateClient();
        await _factory.InitializeNodeAsync(password: Password);
        (await _client.PostAsJsonAsync("/api/session/login", new { username = "admin", password = Password })).EnsureSuccessStatusCode();
        await Session.PostUnlockCatchUp;
        _factory.Services.GetRequiredService<DekRotationService>().BeforePostRotationCompactionForTests = _gate.HoldAsync;
    }

    public Task DisposeAsync()
    {
        _gate.Release.TrySetResult();
        _client.Dispose();
        _factory.Dispose();
        return Task.CompletedTask;
    }

    private SessionService Session => _factory.Services.GetRequiredService<SessionService>();

    private async Task<int> EpochAsync()
    {
        using var conn = _factory.Services.GetRequiredService<DbConnectionFactory>().CreateConnection();
        return await conn.ExecuteScalarAsync<int>("SELECT dek_epoch FROM tbl_node_identity");
    }

    private async Task<string> ProposeAsync()
    {
        var response = await _client.PostAsJsonAsync("/api/dek-rotation/propose", new { masterPassword = Password });
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        return (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("commitEventId").GetGuid().ToString();
    }

    private async Task AcceptAsync(string commitEventId) =>
        (await _client.PostAsJsonAsync("/api/dek-rotation/accept", new { commitEventId, masterPassword = Password }))
            .StatusCode.Should().Be(HttpStatusCode.Accepted);

    private async Task<DekRotationFlowStep> StepAsync()
    {
        var progress = await (await _client.GetAsync("/api/dek-rotation/progress")).Content.ReadFromJsonAsync<JsonElement>();
        return Enum.Parse<DekRotationFlowStep>(progress.GetProperty("currentStep").GetString()!);
    }

    private async Task WaitForCompletedAsync()
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(60);
        DekRotationFlowStep step;
        while ((step = await StepAsync()) != DekRotationFlowStep.Completed)
        {
            step.Should().NotBe(DekRotationFlowStep.Failed);
            (DateTime.UtcNow < deadline).Should().BeTrue("the rotation did not complete, it is at " + step);
            await Task.Delay(20);
        }
    }

    [Fact]
    public async Task Completed_IsReportedOnlyAfterTheCleanUp_SoARequestRightAfterItIsNotRefused()
    {
        _gate.Armed = true;
        await AcceptAsync(await ProposeAsync());
        await _gate.Reached.Task.WaitAsync(TimeSpan.FromSeconds(60));

        (await StepAsync()).Should().NotBe(DekRotationFlowStep.Completed, "the clean-up is running and the rotation still holds its locks");

        _gate.Armed = false;
        _gate.Release.TrySetResult();
        await WaitForCompletedAsync();
        await AcceptAsync(await ProposeAsync());
        await WaitForCompletedAsync();
    }

    [Fact]
    public async Task ARotation_WaitsForTheSyncCycleInFlight()
    {
        var scheduler = _factory.Services.GetRequiredService<SyncScheduler>();
        // The lock a running cycle holds.
        var cycleLock = (SemaphoreSlim)typeof(SyncScheduler)
            .GetField("_syncLock", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!.GetValue(scheduler)!;
        var epoch = await EpochAsync();
        var commitEventId = await ProposeAsync();

        await cycleLock.WaitAsync();
        try
        {
            await AcceptAsync(commitEventId);
            await Task.Delay(TimeSpan.FromSeconds(3));
            (await EpochAsync()).Should().Be(epoch, "the cycle is still applying under the current key");
        }
        finally
        {
            cycleLock.Release();
        }

        await WaitForCompletedAsync();
        (await EpochAsync()).Should().Be(epoch + 1);
    }

    /// <summary>A caller that has stopped the loop for its own reasons may rotate: a pause is not something one holder has to itself.</summary>
    [Fact]
    public async Task ARotationAskedWhileTheLoopIsAlreadyPaused_GoesThrough()
    {
        var scheduler = _factory.Services.GetRequiredService<SyncScheduler>();
        var epoch = await EpochAsync();

        using (await scheduler.PauseAsync())
        {
            await AcceptAsync(await ProposeAsync());
            await WaitForCompletedAsync();
        }
        (await EpochAsync()).Should().Be(epoch + 1);
    }

    /// <summary>A sync cycle in flight may author an event: the rotation waits for the cycle before it holds writes off.</summary>
    [Fact]
    public async Task ARotationWaitingForTheSyncCycle_LeavesTheCycleFreeToWrite()
    {
        var scheduler = _factory.Services.GetRequiredService<SyncScheduler>();
        var cycleLock = (SemaphoreSlim)typeof(SyncScheduler)
            .GetField("_syncLock", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!.GetValue(scheduler)!;
        var commitEventId = await ProposeAsync();

        await cycleLock.WaitAsync();
        try
        {
            await AcceptAsync(commitEventId);
            await Task.Delay(TimeSpan.FromSeconds(3));
            await WriteArticleAsync().WaitAsync(TimeSpan.FromSeconds(15));
        }
        finally
        {
            cycleLock.Release();
        }
        await WaitForCompletedAsync();
    }

    /// <summary>A log compaction holds the heavy-operation lock while it authors its checkpoint.</summary>
    [Fact]
    public async Task ARotationWaitingForAHeavyOperation_LeavesThatOperationFreeToWrite()
    {
        var commitEventId = await ProposeAsync();

        await HeavyOperationLock.Instance.WaitAsync();
        try
        {
            await AcceptAsync(commitEventId);
            await Task.Delay(TimeSpan.FromSeconds(3));
            await WriteArticleAsync().WaitAsync(TimeSpan.FromSeconds(15));
        }
        finally
        {
            HeavyOperationLock.Instance.Release();
        }
        await WaitForCompletedAsync();
    }

    /// <summary>A publication and an unlock both come to finish one record: one does the work, and "Completed" is still reported.</summary>
    [Fact]
    public async Task ASecondFinisherOfAFinishedRotation_DoesNotSwallowItsCompleted()
    {
        var service = _factory.Services.GetRequiredService<DekRotationService>();
        using (var conn = _factory.Services.GetRequiredService<DbConnectionFactory>().CreateConnection())
        using (var tx = conn.BeginWriteTransaction())
        {
            DekRotationCompletionRecord.Write(conn, tx,
                new DekRotationCompletionRecord(Guid.NewGuid().ToString(), await EpochAsync(), 1, "admin", "none", 0));
            tx.Commit();
        }
        var rotationLock = (SemaphoreSlim)typeof(DekRotationService)
            .GetField("_executeLock", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!.GetValue(service)!;
        _gate.Armed = true;

        // Both have seen the record and wait for the rotation's lock.
        await rotationLock.WaitAsync();
        var first = service.FinishPendingCompletionAsync();
        var second = service.FinishPendingCompletionAsync();
        rotationLock.Release();

        await _gate.Reached.Task.WaitAsync(TimeSpan.FromSeconds(30));   // the one that did the work is in its clean-up
        await Task.Delay(TimeSpan.FromSeconds(2));                      // the other has come and found nothing to do
        _gate.Armed = false;
        _gate.Release.TrySetResult();
        await Task.WhenAll(first, second);

        (await StepAsync()).Should().Be(DekRotationFlowStep.Completed);
    }

    /// <summary>An auto-accept that finds its commit already settled is no newer rotation: it takes nothing from the one that is finishing.</summary>
    [Fact]
    public async Task AnAutoAcceptWithNothingToDo_DuringTheCleanUp_DoesNotSwallowCompleted()
    {
        var service = _factory.Services.GetRequiredService<DekRotationService>();
        var settled = await StagePeerCommitAsync();
        using (var scope = _factory.Services.CreateScope())
            await scope.ServiceProvider.GetRequiredService<IDekRotationStateRepository>()
                .UpdateStateAsync(settled.EventId.ToString(), DekRotationState.Applied);
        using (var conn = _factory.Services.GetRequiredService<DbConnectionFactory>().CreateConnection())
        using (var tx = conn.BeginWriteTransaction())
        {
            DekRotationCompletionRecord.Write(conn, tx,
                new DekRotationCompletionRecord(Guid.NewGuid().ToString(), await EpochAsync(), 1, "admin", "none", 0));
            tx.Commit();
        }
        _gate.Armed = true;

        var finisher = Task.Run(service.FinishPendingCompletionAsync);
        await _gate.Reached.Task.WaitAsync(TimeSpan.FromSeconds(30));   // in its clean-up, the rotation's lock given back
        await service.AutoAcceptCommitAsync(settled);
        _gate.Armed = false;
        _gate.Release.TrySetResult();
        await finisher;

        (await StepAsync()).Should().Be(DekRotationFlowStep.Completed);
    }

    /// <summary>The checks of a rotation and its rewrap see one database: nothing that replaces it runs between them.</summary>
    [Fact]
    public async Task ARotationWaitingForAHeavyOperation_HasNotYetReadOrCopiedTheDatabase()
    {
        var snapshots = _factory.Services.GetRequiredService<SnapshotService>().SnapshotsDir;
        var commitEventId = await ProposeAsync();
        var before = Directory.Exists(snapshots) ? Directory.GetFiles(snapshots).Length : 0;

        await HeavyOperationLock.Instance.WaitAsync();
        try
        {
            await AcceptAsync(commitEventId);
            await Task.Delay(TimeSpan.FromSeconds(5));
            (Directory.Exists(snapshots) ? Directory.GetFiles(snapshots).Length : 0).Should().Be(before,
                "the pre-rotation snapshot is taken of the database the rewrap will change");
        }
        finally
        {
            HeavyOperationLock.Instance.Release();
        }
        await WaitForCompletedAsync();
    }

    private Task WriteArticleAsync() => Task.Run(async () =>
    {
        using var scope = _factory.Services.CreateScope();
        await scope.ServiceProvider.GetRequiredService<ArticleService>().CreateAsync("meanwhile", "/meanwhile", [], "written meanwhile");
    });

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ArticlesWrittenAllThroughARotation_AreAllReadableAfterIt(bool thisNodeStartsIt)
    {
        var written = new ConcurrentDictionary<Guid, string>();
        using var stop = new CancellationTokenSource();
        var writers = Enumerable.Range(0, 3).Select(writer => Task.Run(async () =>
        {
            for (var i = 0; !stop.IsCancellationRequested; i++)
            {
                using var scope = _factory.Services.CreateScope();
                var body = $"writer {writer}, article {i}";
                try
                {
                    var article = await scope.ServiceProvider.GetRequiredService<ArticleService>()
                        .CreateAsync($"w{writer}-{i}", "/stream", [], body);
                    written[article.Id] = body;
                }
                catch (Exception ex) when (ex is SessionLockedException or TimeoutException)
                {
                    // Refused is fine; accepted and then unreadable is not.
                }
                await Task.Delay(5);
            }
        })).ToArray();

        var epoch = await EpochAsync();
        await Task.Delay(300);
        if (thisNodeStartsIt)
        {
            await AcceptAsync(await ProposeAsync());
            await WaitForCompletedAsync();
        }
        else
        {
            var commit = await StagePeerCommitAsync();
            await _factory.Services.GetRequiredService<DekRotationService>().AutoAcceptCommitAsync(commit);
        }
        await Task.Delay(300);
        await stop.CancelAsync();
        await Task.WhenAll(writers);

        (await EpochAsync()).Should().Be(epoch + 1);
        written.Should().NotBeEmpty();
        using var reading = _factory.Services.CreateScope();
        var articles = reading.ServiceProvider.GetRequiredService<ArticleService>();
        foreach (var (id, body) in written)
            (await articles.GetContentAsync(id)).Should().Be(body);
    }

    private async Task<SyncEvent> StagePeerCommitAsync()
    {
        using var scope = _factory.Services.CreateScope();
        var whitelist = scope.ServiceProvider.GetRequiredService<IWhitelistRepository>();
        var (peerPub, peerSeed) = Ed25519Signer.GenerateKeyPair();
        var peerId = Guid.NewGuid();
        await whitelist.CreateAsync(new WhitelistEntry
        {
            NodeId = peerId, DisplayName = "Initiator", Ed25519PublicKey = peerPub, Status = "A",
            CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow,
        });
        await whitelist.SetAutoAcceptDekRotationAsync(peerId.ToString(), true);

        var oldDek = Session.GetMasterDek();
        var (enc, iv) = MasterKeyManager.WrapMasterDek(RandomNumberGenerator.GetBytes(32), oldDek);
        Array.Clear(oldDek);
        var payload = new DekRotationCommitPayload(
            ProposedEventId: Guid.NewGuid().ToString(), NewDekEpoch: await EpochAsync() + 1, RotationTs: DateTime.UtcNow.ToString("O"),
            OriginatorNodeId: peerId.ToString(), EncryptedNewDek: Convert.ToBase64String(enc), Iv: Convert.ToBase64String(iv));
        var commit = new SyncEvent
        {
            EventId = Guid.NewGuid(), NodeId = peerId, LamportTs = 1_000_000, EventType = EventTypes.DekRotationCommit,
            Payload = JsonSerializer.Serialize(payload), ProtocolVersion = 1, CreatedAt = DateTime.UtcNow,
        };
        commit.Signature = Ed25519Signer.Sign(peerSeed, EventSignature.BuildPayload(commit));
        await scope.ServiceProvider.GetRequiredService<IEventLogRepository>().AppendAsync(commit);
        await scope.ServiceProvider.GetRequiredService<IDekRotationStateRepository>().UpsertAsync(new DekRotationStateRow(
            commit.EventId.ToString(), DekRotationState.Committing, payload.ProposedEventId, payload.RotationTs,
            null, null, null, null, null, null, null, DateTime.UtcNow.ToString("O"), DateTime.UtcNow.ToString("O")));
        return commit;
    }
}
