using System.Net;
using System.Net.Http.Json;
using BeeMemoryBank.Api.Services;
using BeeMemoryBank.Core.Interfaces;
using BeeMemoryBank.Core.Models;
using BeeMemoryBank.Core.Services;
using BeeMemoryBank.Sync;
using BeeMemoryBank.Sync.Channels;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace BeeMemoryBank.Integration.Tests;

/// <summary>
/// A node whose administrator's right was taken away: a change of a peer's row it made before it knew does not hold its
/// queue, and afterwards it makes no such change and says where to make it.
/// </summary>
[Collection(ProcessWideRateLimiterCollection.Name)]
public class AdminStandingDeliveryTests : IAsyncLifetime
{
    private readonly JoinedCluster _cluster = new();
    private BmbWebApplicationFactory _other = null!;

    public async Task InitializeAsync()
    {
        await _cluster.StartAsync();
        _other = await _cluster.JoinAsync("Other");
    }

    public Task DisposeAsync()
    {
        _cluster.Dispose();
        return Task.CompletedTask;
    }

    [Fact]
    public async Task ANodeWithoutTheRight_DeliversItsArticles_AndSaysWhereToChangeAPeer()
    {
        var hostId = await JoinedCluster.IdOfAsync(_cluster.Host);
        var otherId = await JoinedCluster.IdOfAsync(_other);
        await SetSuperadminOnHostAsync(otherId, false);

        // Made before the node has heard what the host thinks of it.
        (await RenameHostAsync("Renamed early")).StatusCode.Should().Be(HttpStatusCode.OK);
        var article = await JoinedCluster.AsSystemAsync(_other, s => s.GetRequiredService<ArticleService>()
            .CreateAsync("After", "/Notes", [], "written after the rename"));

        (await SessionAsync(hostId)).Skipped.Should().NotBe(0, "the first session learns the host's word only at its end");
        var second = await SessionAsync(hostId);

        second.Skipped.Should().Be(0, "a change the host would refuse is not offered again, so it holds nothing behind it");
        second.Withheld.Should().Be(1);
        (await JoinedCluster.AsSystemAsync(_cluster.Host, s => s.GetRequiredService<IArticleRepository>().GetByIdAsync(article.Id)))
            .Should().NotBeNull();
        using (var scope = _other.Services.CreateScope())
        {
            var head = await scope.ServiceProvider.GetRequiredService<IEventLogRepository>().GetMaxSequenceAsync();
            var cursor = await scope.ServiceProvider.GetRequiredService<ISyncPushPositionRepository>().GetAsync(hostId);
            cursor!.LastPushedSeq.Should().Be(head);
        }

        var published = await UpdatesAsync(_other);
        using var rename = await RenameHostAsync("Renamed again");
        rename.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await rename.Content.ReadAsStringAsync()).Should().Contain("administrator device");
        // What is this node's own about a peer is still its to change, and publishes nothing.
        using var local = await _cluster.ClientOf(_other).PutAsJsonAsync($"/api/whitelist/{hostId}", new { canGenerateEmbeddings = true });
        local.StatusCode.Should().Be(HttpStatusCode.OK);
        using var promote = await _cluster.ClientOf(_other).PutAsJsonAsync($"/api/whitelist/{hostId}/superadmin", new { isSuperadmin = false });
        promote.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await UpdatesAsync(_other)).Should().Be(published, "nothing the host would refuse is logged");

        // The right is given back: the node hears it and changes are its own to make again.
        await SetSuperadminOnHostAsync(otherId, true);
        await SessionAsync(hostId);
        using var allowed = await RenameHostAsync("Renamed with the right");
        allowed.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task ANodeWithoutTheRight_AddsNoDevice_AndRemovesOneForItselfOnly()
    {
        var hostId = await JoinedCluster.IdOfAsync(_cluster.Host);
        await SetSuperadminOnHostAsync(await JoinedCluster.IdOfAsync(_other), false);
        await SessionAsync(hostId);
        var old = Guid.NewGuid();
        using (var scope = _other.Services.CreateScope())
            await scope.ServiceProvider.GetRequiredService<IWhitelistRepository>().CreateAsync(new WhitelistEntry
            {
                NodeId = old, DisplayName = "Old phone", Ed25519PublicKey = new byte[32], Status = "A",
                CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow,
            });
        var logged = await WhitelistEventsAsync(_other);
        var client = _cluster.ClientOf(_other);

        using var removed = await client.DeleteAsync($"/api/whitelist/{old}");
        removed.StatusCode.Should().Be(HttpStatusCode.OK);
        (await removed.Content.ReadAsStringAsync()).Should().Contain("this device only").And.Contain("administrator device");
        using (var scope = _other.Services.CreateScope())
            (await scope.ServiceProvider.GetRequiredService<IWhitelistRepository>().GetByNodeIdAsync(old, includeDeleted: true))!
                .Status.Should().NotBe("A", "it is cut off here at once");

        BeeMemoryBank.Api.Middleware.RateLimitMiddleware.ResetForTests();
        using var join = await client.PostAsJsonAsync("/api/join", new
        {
            masterPassword = JoinedCluster.MasterPassword, nodeId = Guid.NewGuid(), displayName = "New phone",
            ed25519PublicKeyB64 = Convert.ToBase64String(new byte[32]), protocolVersion = 4,
        });
        join.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await join.Content.ReadAsStringAsync()).Should().Contain("administrator device");
        using var accountsHome = await client.PutAsJsonAsync("/api/accounts-home", new { nodeId = hostId });
        accountsHome.StatusCode.Should().Be(HttpStatusCode.Conflict);
        using var backfill = await client.PostAsync("/api/whitelist/backfill-revokes", null);
        backfill.StatusCode.Should().Be(HttpStatusCode.Conflict);

        (await WhitelistEventsAsync(_other)).Should().Be(logged, "nothing the host would refuse is logged");
    }

    [Fact]
    public async Task ADeviceRemovedForThisNodeOnly_ComesBackWhenAnAdministratorAddsItAgain()
    {
        var hostId = await JoinedCluster.IdOfAsync(_cluster.Host);
        var third = await JoinedCluster.IdOfAsync(await _cluster.JoinAsync("Third"));
        await SessionAsync(hostId);
        await SetSuperadminOnHostAsync(await JoinedCluster.IdOfAsync(_other), false);
        await SessionAsync(hostId);
        // What this node does on its own may put its clock well ahead of the administrator's.
        var clock = _other.Services.GetRequiredService<ILamportClock>();
        for (var i = 0; i < 5; i++) clock.Tick();
        using var removed = await _cluster.ClientOf(_other).DeleteAsync($"/api/whitelist/{third}");
        removed.StatusCode.Should().Be(HttpStatusCode.OK);
        (await StatusOfAsync(_other, third)).Should().Be("R");

        await JoinedCluster.AsSystemAsync(_cluster.Host, async s => await s.GetRequiredService<IEventLogger>()
            .LogWhitelistAddAsync((await s.GetRequiredService<IWhitelistRepository>().GetByNodeIdAsync(third))!));
        await SessionAsync(hostId);

        (await StatusOfAsync(_other, third)).Should().Be("A");
    }

    [Fact]
    public async Task ANodeWithoutTheRight_AdmitsNoPeer_HoweverItWasAsked()
    {
        var hostId = await JoinedCluster.IdOfAsync(_cluster.Host);
        await SetSuperadminOnHostAsync(await JoinedCluster.IdOfAsync(_other), false);
        await SessionAsync(hostId);
        var logged = await WhitelistEventsAsync(_other);
        var peer = new WhitelistEntry
        {
            NodeId = Guid.NewGuid(), DisplayName = "Found later", Ed25519PublicKey = new byte[32], Status = "A",
            CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow,
        };

        using var scope = _other.Services.CreateScope();
        var admitted = await scope.ServiceProvider.GetRequiredService<PeerAddressService>().AdmitAsync(peer, null, "test", "test");

        admitted.Succeeded.Should().BeFalse();
        admitted.Message.Should().Contain("administrator device");
        (await scope.ServiceProvider.GetRequiredService<IWhitelistRepository>().GetByNodeIdAsync(peer.NodeId, includeDeleted: true))
            .Should().BeNull();
        (await WhitelistEventsAsync(_other)).Should().Be(logged);
    }

    // ── Helpers ─────────────────────────────────────────────────────────────────

    private static async Task<string> StatusOfAsync(BmbWebApplicationFactory node, Guid peer)
    {
        using var scope = node.Services.CreateScope();
        return (await scope.ServiceProvider.GetRequiredService<IWhitelistRepository>().GetByNodeIdAsync(peer, includeDeleted: true))!.Status;
    }

    private static async Task<int> WhitelistEventsAsync(BmbWebApplicationFactory node)
    {
        using var scope = node.Services.CreateScope();
        var log = scope.ServiceProvider.GetRequiredService<IEventLogRepository>();
        var count = 0;
        foreach (var type in new[] { EventTypes.WhitelistAdd, EventTypes.WhitelistUpdate, EventTypes.WhitelistRevoke })
            count += (await log.GetRecentAsync(500, 0, type)).Count;
        return count;
    }

    /// <summary>One session from the other node that also asks what the host thinks of it (normally asked every few minutes).</summary>
    private async Task<SyncClient.PushCounts> SessionAsync(Guid hostId)
    {
        _other.Services.GetRequiredService<PeerReachability>().Forget(hostId);
        using var scope = _other.Services.CreateScope();
        var client = scope.ServiceProvider.GetRequiredService<SyncClient>();
        await client.SyncWithAsync(_cluster.ClientOf(_cluster.Host), "", hostId);
        return client.LastPush!;
    }

    private async Task SetSuperadminOnHostAsync(Guid node, bool value)
    {
        using var resp = await _cluster.ClientOf(_cluster.Host).PutAsJsonAsync($"/api/whitelist/{node}/superadmin", new { isSuperadmin = value });
        resp.EnsureSuccessStatusCode();
    }

    private async Task<HttpResponseMessage> RenameHostAsync(string name)
    {
        var hostId = await JoinedCluster.IdOfAsync(_cluster.Host);
        return await _cluster.ClientOf(_other).PutAsJsonAsync($"/api/whitelist/{hostId}", new { displayName = name });
    }

    private static async Task<int> UpdatesAsync(BmbWebApplicationFactory node)
    {
        using var scope = node.Services.CreateScope();
        return (await scope.ServiceProvider.GetRequiredService<IEventLogRepository>().GetRecentAsync(500, 0, EventTypes.WhitelistUpdate)).Count;
    }
}
