using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using BeeMemoryBank.Api.Services;
using BeeMemoryBank.Core.Interfaces;
using BeeMemoryBank.Core.Models;
using BeeMemoryBank.Core.Services;
using BeeMemoryBank.Crypto;
using BeeMemoryBank.Storage.Sqlite;
using BeeMemoryBank.Sync;
using Dapper;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;

namespace BeeMemoryBank.Integration.Tests;

/// <summary>
/// A temporary failure while this node takes over a peer's key rotation (a write lock held past the timeout, a full disk) is "not yet", not
/// "failed": the node stays on the way to the new key and takes it over by itself. A rotation an older build recorded as failed is tried
/// again when the node is unlocked.
/// </summary>
[Collection(HeavyOperationCollection.Name)]
public class DekRotationDeferralTests : IAsyncLifetime
{
    private const string Password = "deferralPwd1!";

    /// <summary>
    /// Takes the database's write lock at the last moment before the rewrap opens its transaction (after everything that prepares it, which
    /// has its own way of saying "not yet"), and keeps it for <see cref="Held"/>.
    /// </summary>
    private sealed class LockBeforeRewrap : IDekRotationHook
    {
        /// <summary>Past the 30 s a statement waits for the write lock, the provider's last 5 s busy wait included.</summary>
        private static readonly TimeSpan Held = TimeSpan.FromSeconds(37);

        public string? DatabasePath;
        public Task Released = Task.CompletedTask;

        public async Task BeforeRewrapAsync(CancellationToken ct)
        {
            if (Interlocked.Exchange(ref DatabasePath, null) is not { } path) return;
            var holder = new SqliteConnection($"Data Source={path};Pooling=False");
            await holder.OpenAsync(ct);
            await holder.ExecuteAsync("BEGIN IMMEDIATE");
            Released = Task.Run(async () =>
            {
                await Task.Delay(Held);
                await holder.ExecuteAsync("COMMIT");
                await holder.DisposeAsync();
            });
        }
    }

    private sealed class HookedFactory(LockBeforeRewrap hook) : BmbWebApplicationFactory
    {
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            base.ConfigureWebHost(builder);
            builder.ConfigureTestServices(s => s.AddSingleton<IDekRotationHook>(hook));
        }
    }

    private readonly LockBeforeRewrap _lock = new();
    private readonly HookedFactory _factory;
    private HttpClient _client = null!;

    public DekRotationDeferralTests() => _factory = new HookedFactory(_lock);

    public async Task InitializeAsync()
    {
        _client = _factory.CreateClient();
        await _factory.InitializeNodeAsync(password: Password);
        await LoginAsync();
    }

    public Task DisposeAsync()
    {
        _client.Dispose();
        _factory.Dispose();
        return Task.CompletedTask;
    }

    private async Task LoginAsync()
    {
        (await _client.PostAsJsonAsync("/api/session/login", new { username = "admin", password = Password })).EnsureSuccessStatusCode();
        await Session.PostUnlockCatchUp;
    }

    private SessionService Session => _factory.Services.GetRequiredService<SessionService>();
    private DbConnectionFactory Db => _factory.Services.GetRequiredService<DbConnectionFactory>();

    private async Task<DekRotationState?> StateAsync(Guid eventId)
    {
        using var scope = _factory.Services.CreateScope();
        return (await scope.ServiceProvider.GetRequiredService<IDekRotationStateRepository>().GetAsync(eventId.ToString()))?.State;
    }

    private async Task<int> EpochAsync()
    {
        using var conn = Db.CreateConnection();
        return await conn.ExecuteScalarAsync<int>("SELECT dek_epoch FROM tbl_node_identity");
    }

    /// <summary>A rotation commit of an auto-accepted peer, in the log and recorded on this node in <paramref name="state"/>.</summary>
    private async Task<(SyncEvent Commit, byte[] NewDek)> StagePeerCommitAsync(DekRotationState state)
    {
        using var scope = _factory.Services.CreateScope();
        var whitelist = scope.ServiceProvider.GetRequiredService<IWhitelistRepository>();
        var events = scope.ServiceProvider.GetRequiredService<IEventLogRepository>();
        var states = scope.ServiceProvider.GetRequiredService<IDekRotationStateRepository>();

        var (peerPub, peerSeed) = Ed25519Signer.GenerateKeyPair();
        var peerId = Guid.NewGuid();
        await whitelist.CreateAsync(new WhitelistEntry
        {
            NodeId = peerId, DisplayName = "Initiator", Ed25519PublicKey = peerPub, Status = "A",
            CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow,
        });
        await whitelist.SetAutoAcceptDekRotationAsync(peerId.ToString(), true);

        var oldDek = Session.GetMasterDek();
        var newDek = RandomNumberGenerator.GetBytes(32);
        var (enc, iv) = MasterKeyManager.WrapMasterDek(newDek, oldDek);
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
        await events.AppendAsync(commit);
        await states.UpsertAsync(new DekRotationStateRow(
            commit.EventId.ToString(), state, payload.ProposedEventId, payload.RotationTs,
            null, state == DekRotationState.Failed ? "database is locked" : null, null, null, null, null, null,
            DateTime.UtcNow.ToString("O"), DateTime.UtcNow.ToString("O")));
        return (commit, newDek);
    }

    private async Task WaitForStateAsync(Guid eventId, DekRotationState expected, TimeSpan limit)
    {
        var deadline = DateTime.UtcNow + limit;
        while (await StateAsync(eventId) != expected && DateTime.UtcNow < deadline)
            await Task.Delay(100);
        (await StateAsync(eventId)).Should().Be(expected);
    }

    [Fact]
    public async Task WriteLockHeldDuringTheApply_IsADeferral_AndTheNodeTakesTheNewKeyByItself()
    {
        var service = _factory.Services.GetRequiredService<DekRotationService>();
        service.DeferredRetry.BaseDelay = TimeSpan.FromSeconds(2);
        var (commit, newDek) = await StagePeerCommitAsync(DekRotationState.Committing);
        _lock.DatabasePath = Db.FilePath;

        // The provider waits for the lock synchronously: the attempt needs a thread of its own.
        await Task.Run(() => service.AutoAcceptCommitAsync(commit)).ContinueWith(_ => { });
        await _lock.Released;

        _lock.DatabasePath.Should().BeNull("control: the attempt reached the rewrap and met the lock");
        (await StateAsync(commit.EventId)).Should().NotBe(DekRotationState.Failed, "a busy database is temporary");

        await WaitForStateAsync(commit.EventId, DekRotationState.Applied, TimeSpan.FromSeconds(60));
        Session.GetMasterDek().Should().Equal(newDek);
    }

    [Fact]
    public async Task TheServerPageList_ShowsAFailedRotation_UntilALaterKeyHasOvertakenIt()
    {
        var (commit, _) = await StagePeerCommitAsync(DekRotationState.Failed);

        var listed = await _client.GetFromJsonAsync<JsonElement>("/api/dek-rotation/peer-pending");

        var row = listed.EnumerateArray().Should().ContainSingle().Subject;
        row.GetProperty("eventId").GetString().Should().Be(commit.EventId.ToString());
        row.GetProperty("failed").GetBoolean().Should().BeTrue();

        using (var conn = Db.CreateConnection())
            await conn.ExecuteAsync("UPDATE tbl_node_identity SET dek_epoch = dek_epoch + 1");
        (await _client.GetFromJsonAsync<JsonElement>("/api/dek-rotation/peer-pending")).GetArrayLength().Should().Be(0);
    }

    [Fact]
    public async Task ARotationRecordedAsFailed_IsTriedAgain_AtTheNextUnlock()
    {
        var (commit, newDek) = await StagePeerCommitAsync(DekRotationState.Failed);

        (await _client.PostAsync("/api/session/lock", null)).EnsureSuccessStatusCode();
        await LoginAsync();

        await WaitForStateAsync(commit.EventId, DekRotationState.Applied, TimeSpan.FromSeconds(30));
        Session.GetMasterDek().Should().Equal(newDek);
    }
}
