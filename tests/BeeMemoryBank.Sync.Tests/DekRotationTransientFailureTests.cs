using System.Security.Cryptography;
using System.Text.Json;
using BeeMemoryBank.Core.Interfaces;
using BeeMemoryBank.Core.Models;
using BeeMemoryBank.Core.Services;
using BeeMemoryBank.Crypto;
using BeeMemoryBank.Storage.Sqlite;
using BeeMemoryBank.Sync.DekRotation;
using Dapper;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace BeeMemoryBank.Sync.Tests;

/// <summary>
/// A phone (or the command line) that cannot write while it takes over a peer's key rotation - the database is held past the timeout -
/// is not left on the retired key for good: the rotation stays pending and is applied by itself once the database is free.
/// </summary>
public class DekRotationTransientFailureTests : SyncTestFixture
{
    [Fact]
    public async Task WriteLockHeldDuringTheApply_IsADeferral_AndTheNodeTakesTheNewKeyByItself()
    {
        await InitService.InitializeAsync("admin", "TestNode", Password);
        await Session.UnlockAsync(Password);

        var stateRepo = new DekRotationStateRepository(Factory);
        var services = new ServiceCollection()
            .AddSingleton<IWhitelistRepository>(WhitelistRepo)
            .AddSingleton<IDekRotationStateRepository>(stateRepo)
            .AddSingleton<INodeIdentityRepository>(NodeRepo)
            .AddSingleton<IEventLogRepository>(EventLogRepo)
            .BuildServiceProvider();
        var applier = new PeerDekRotationApplier(
            services.GetRequiredService<IServiceScopeFactory>(), Session, Factory,
            new MaintenanceModeService(), NullLogger<PeerDekRotationApplier>.Instance);

        var (peerPub, peerSeed) = Ed25519Signer.GenerateKeyPair();
        var peerNodeId = Guid.NewGuid();
        await WhitelistRepo.CreateAsync(new WhitelistEntry
        {
            NodeId = peerNodeId, DisplayName = "Initiator", Ed25519PublicKey = peerPub, Status = "A",
            CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow,
        });
        await WhitelistRepo.SetAutoAcceptDekRotationAsync(peerNodeId.ToString(), true);

        var oldDek = Session.GetMasterDek();
        var newDek = RandomNumberGenerator.GetBytes(32);
        var (enc, iv) = MasterKeyManager.WrapMasterDek(newDek, oldDek);
        Array.Clear(oldDek);
        var payload = new DekRotationCommitPayload(
            ProposedEventId: Guid.NewGuid().ToString(), NewDekEpoch: 1, RotationTs: DateTime.UtcNow.ToString("O"),
            OriginatorNodeId: peerNodeId.ToString(), EncryptedNewDek: Convert.ToBase64String(enc), Iv: Convert.ToBase64String(iv));
        var commit = new SyncEvent
        {
            EventId = Guid.NewGuid(), NodeId = peerNodeId, LamportTs = 1_000_000, EventType = EventTypes.DekRotationCommit,
            Payload = JsonSerializer.Serialize(payload), ProtocolVersion = 1, CreatedAt = DateTime.UtcNow,
        };
        commit.Signature = Ed25519Signer.Sign(peerSeed, EventSignature.BuildPayload(commit));
        await EventLogRepo.AppendAsync(commit);
        await stateRepo.UpsertAsync(new DekRotationStateRow(
            commit.EventId.ToString(), DekRotationState.Committing, payload.ProposedEventId, payload.RotationTs,
            null, null, null, null, null, null, null, DateTime.UtcNow.ToString("O"), DateTime.UtcNow.ToString("O")));

        await using (var holder = new SqliteConnection($"Data Source={Factory.FilePath};Pooling=False"))
        {
            await holder.OpenAsync();
            await holder.ExecuteAsync("BEGIN IMMEDIATE");
            var attempt = applier.AutoAcceptCommitAsync(commit);
            // Past the 30 s a statement waits for the write lock, the provider's last 5 s busy wait included.
            await Task.Delay(TimeSpan.FromSeconds(37));
            await holder.ExecuteAsync("COMMIT");
            await attempt.ContinueWith(_ => { });
        }

        (await stateRepo.GetAsync(commit.EventId.ToString()))!.State.Should().NotBe(DekRotationState.Failed, "a busy database is temporary");

        // The first automatic retry comes 30 s after the deferral.
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(90);
        while ((await stateRepo.GetAsync(commit.EventId.ToString()))!.State != DekRotationState.Applied && DateTime.UtcNow < deadline)
            await Task.Delay(200);
        (await stateRepo.GetAsync(commit.EventId.ToString()))!.State.Should().Be(DekRotationState.Applied);
        Session.GetMasterDek().Should().Equal(newDek);
    }
}
