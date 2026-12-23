using BeeMemoryBank.Core.Interfaces;
using BeeMemoryBank.Core.Models;
using BeeMemoryBank.Core.Services;
using BeeMemoryBank.Crypto;
using BeeMemoryBank.Storage.Sqlite;
using Dapper;

namespace BeeMemoryBank.Sync.Tests;

/// <summary>
/// Tests EventLogger: verifies that events are created and signed correctly.
/// </summary>
public class EventLoggerTests : SyncTestFixture
{
    public override async Task InitializeAsync()
    {
        await base.InitializeAsync();
        await InitService.InitializeAsync("admin", "NodeA", Password);
        await Session.UnlockAsync(Password);
    }

    [Fact]
    public async Task Create_WritesEventToLog()
    {
        await ArticleService.CreateAsync("Test", "/Root", [], "body");

        var events = await EventLogRepo.GetAfterSequenceAsync(0);
        events.Should().ContainSingle(e => e.EventType == EventTypes.ArticleCreate);
    }

    [Fact]
    public async Task Create_EventHasCorrectFields()
    {
        var article = await ArticleService.CreateAsync("Title", "/Work", ["tag"], "text");

        var events = await EventLogRepo.GetAfterSequenceAsync(0);
        var evt = events.Single(e => e.EventType == EventTypes.ArticleCreate);

        evt.ArticleId.Should().Be(article.Id);
        evt.LamportTs.Should().Be(article.LamportTs);
        evt.ProtocolVersion.Should().Be(SyncProtocolVersion.Current);
        evt.Signature.Should().NotBeEmpty();
    }

    [Fact]
    public async Task Create_SignatureIsValid()
    {
        await ArticleService.CreateAsync("Article", "/Dev", [], "content");

        var events = await EventLogRepo.GetAfterSequenceAsync(0);
        var evt = events.Single();

        var identity = await NodeRepo.GetAsync();
        var sigPayload = EventSignature.BuildPayload(evt);
        BeeMemoryBank.Crypto.Ed25519Signer.Verify(identity!.Ed25519PublicKey, sigPayload, evt.Signature)
            .Should().BeTrue();
    }

    [Fact]
    public async Task Delete_WritesDeleteEvent()
    {
        var article = await ArticleService.CreateAsync("To delete", "/", [], "x");
        await ArticleService.DeleteAsync(article.Id);

        var events = await EventLogRepo.GetAfterSequenceAsync(0);
        events.Should().Contain(e => e.EventType == EventTypes.ArticleDelete && e.ArticleId == article.Id);
    }

    [Fact]
    public async Task MultipleArticles_EachHasUniqueEvent()
    {
        await ArticleService.CreateAsync("A", "/", [], "a");
        await ArticleService.CreateAsync("B", "/", [], "b");
        await ArticleService.CreateAsync("C", "/", [], "c");

        var events = await EventLogRepo.GetAfterSequenceAsync(0);
        events.Should().HaveCount(3);
        events.Select(e => e.EventId).Distinct().Should().HaveCount(3);
        events.Select(e => e.LamportTs).Should().BeInAscendingOrder();
    }

    [Fact]
    public async Task ArticleCreate_LamportTs_StrictlyIncreasing()
    {
        var a1 = await ArticleService.CreateAsync("A1", "/", [], "x");
        var a2 = await ArticleService.CreateAsync("A2", "/", [], "y");
        a2.LamportTs.Should().BeGreaterThan(a1.LamportTs);
    }

    [Fact]
    public async Task LogWhitelistUpdateAsync_RetriesOnceWithFreshIdentity_WhenMasterDekRotatesBeforeSign()
    {
        var stale = (await NodeRepo.GetAsync())!;
        var oldDek = Session.GetMasterDek();
        var seed = NodeIdentityVault.GetDecryptedPrivateKey(
            stale.Ed25519PrivateKey, stale.Ed25519PrivateKeyIV, stale.Ed25519PrivateKeyV, stale.NodeId, oldDek);
        Array.Clear(oldDek);

        var newDek = MasterKeyManager.GenerateMasterDek();
        var (rewrapped, newIv) = NodeIdentityVault.EncryptPrivateKey(seed, newDek, stale.NodeId);
        Array.Clear(seed);

        var rotated = false;
        var wrappingRepo = new RotatingOnFirstReadNodeIdentityRepo(NodeRepo, () =>
        {
            if (rotated) return;
            rotated = true;
            using var conn = Factory.CreateConnection();
            var updated = conn.Execute(
                "UPDATE tbl_node_identity SET ed25519_private_key = @k, ed25519_private_key_iv = @iv WHERE node_id = @id COLLATE NOCASE",
                new { k = rewrapped, iv = newIv, id = stale.NodeId.ToString("D") });
            updated.Should().Be(1);
            Session.UnlockWithDek((byte[])newDek.Clone());
        });

        var logger = new EventLogger(wrappingRepo, EventLogRepo, Clock, new NullActorProvider(),
            new SyncTrigger(), Session, new BlobRepository(Factory), ProtocolPolicy, KeyRing);

        var peerId = Guid.NewGuid();
        try
        {
            await logger.LogWhitelistUpdateAsync(peerId, "https://peer.example", "Peer");
        }
        finally
        {
            Array.Clear(newDek);
        }

        rotated.Should().BeTrue();
        var evt = (await EventLogRepo.GetAfterSequenceAsync(0)).Should().ContainSingle(e => e.EventType == EventTypes.WhitelistUpdate).Subject;
        Ed25519Signer.Verify(stale.Ed25519PublicKey, EventSignature.BuildPayload(evt), evt.Signature).Should().BeTrue();
    }

    private sealed class RotatingOnFirstReadNodeIdentityRepo(INodeIdentityRepository inner, Action onFirstRead) : INodeIdentityRepository
    {
        public async Task<NodeIdentity?> GetAsync()
        {
            var identity = await inner.GetAsync();
            onFirstRead();
            return identity;
        }
        public Task CreateAsync(NodeIdentity identity) => inner.CreateAsync(identity);
        public Task StoreSentinelAsync(byte[] sentinelValue) => inner.StoreSentinelAsync(sentinelValue);
        public Task<bool> StoreSentinelIfMissingAsync(byte[] sentinelValue) => inner.StoreSentinelIfMissingAsync(sentinelValue);
        public Task<byte[]?> GetSentinelAsync() => inner.GetSentinelAsync();
        public Task MarkInitialSyncCompletedAsync() => inner.MarkInitialSyncCompletedAsync();
        public Task UpgradePrivateKeyToV1Async(Guid nodeId, byte[] wrappedPrivateKey, byte[] iv) => inner.UpgradePrivateKeyToV1Async(nodeId, wrappedPrivateKey, iv);
        public Task<(int ExpireHours, bool SlidingExpiration)> GetSessionSettingsAsync() => inner.GetSessionSettingsAsync();
        public Task SetSessionSettingsAsync(int expireHours, bool slidingExpiration) => inner.SetSessionSettingsAsync(expireHours, slidingExpiration);
        public Task<(DateTime ChangedAt, string ByNode)?> GetMasterPasswordNoticeAsync() => inner.GetMasterPasswordNoticeAsync();
        public Task SetMasterPasswordNoticeAsync(DateTime changedAt, string byNode) => inner.SetMasterPasswordNoticeAsync(changedAt, byNode);
        public Task ClearMasterPasswordNoticeAsync() => inner.ClearMasterPasswordNoticeAsync();
        public Task<DateTime?> GetMasterPasswordChangedLocallyAtAsync() => inner.GetMasterPasswordChangedLocallyAtAsync();
        public Task SetMasterPasswordChangedLocallyAtAsync(DateTime at) => inner.SetMasterPasswordChangedLocallyAtAsync(at);
        public Task<string?> GetBrandNameAsync() => inner.GetBrandNameAsync();
        public Task SetBrandNameAsync(string? brandName) => inner.SetBrandNameAsync(brandName);
        public Task SetCanGenerateEmbeddingsAsync(bool enabled) => inner.SetCanGenerateEmbeddingsAsync(enabled);
        public Task<bool> GetRecoveryKeyRequiredAsync() => inner.GetRecoveryKeyRequiredAsync();
        public Task SetRecoveryKeyRequiredAsync(bool required) => inner.SetRecoveryKeyRequiredAsync(required);
        public Task<DateTime?> GetRecoveryKeyAcknowledgedAtAsync() => inner.GetRecoveryKeyAcknowledgedAtAsync();
        public Task SetRecoveryKeyAcknowledgedAtAsync(DateTime acknowledgedAt) => inner.SetRecoveryKeyAcknowledgedAtAsync(acknowledgedAt);
        public Task<DateTime?> GetRecoveryKeyNoticeDismissedAtAsync() => inner.GetRecoveryKeyNoticeDismissedAtAsync();
        public Task SetRecoveryKeyNoticeDismissedAtAsync(DateTime dismissedAt) => inner.SetRecoveryKeyNoticeDismissedAtAsync(dismissedAt);
    }
}
