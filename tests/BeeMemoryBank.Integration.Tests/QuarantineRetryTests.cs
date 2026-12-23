using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using BeeMemoryBank.Api.Services;
using BeeMemoryBank.Core.Interfaces;
using BeeMemoryBank.Core.Models;
using BeeMemoryBank.Core.Services;
using BeeMemoryBank.Sync;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace BeeMemoryBank.Integration.Tests;

/// <summary>
/// A change a node gave up on can be asked for again: by its id from a peer (GET /api/sync/events/{id}), and by the owner's
/// "Try again" (POST /api/sync/quarantine/{id}/retry).
/// </summary>
[Collection(ProcessWideRateLimiterCollection.Name)]
public class QuarantineRetryTests : IAsyncLifetime
{
    private static readonly JsonSerializerOptions JsonOpts = new(JsonSerializerDefaults.Web);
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
    public async Task TryingAgain_FetchesTheChangeFromTheDeviceThatMadeIt_AndAppliesIt()
    {
        var (article, evt) = await ArticleOnHostAsync("Given up once");
        await GiveUpOnAsync(_other, evt);
        _cluster.Resume(_other);

        var answer = await RetryAsync(evt.EventId);

        answer.GetProperty("outcome").GetString().Should().Be("applied");
        using var scope = _other.Services.CreateScope();
        (await scope.ServiceProvider.GetRequiredService<IEventLogRepository>().ExistsAsync(evt.EventId)).Should().BeTrue();
        (await JoinedCluster.AsSystemAsync(_other, s => s.GetRequiredService<IArticleRepository>().GetByIdAsync(article)))
            .Should().NotBeNull();
        (await scope.ServiceProvider.GetRequiredService<ISyncQuarantineRepository>().GetAllAsync()).Should().BeEmpty();
    }

    [Fact]
    public async Task TryingAgainWhileTheLoopIsHeldOff_ChangesNothing_AndSaysSo()
    {
        var (_, evt) = await ArticleOnHostAsync("Held off");
        await GiveUpOnAsync(_other, evt);
        // The cluster holds every node's loop off, as a key rotation or a wipe does.
        _other.Services.GetRequiredService<SyncScheduler>().IsPaused.Should().BeTrue();

        var answer = await RetryAsync(evt.EventId);

        answer.GetProperty("outcome").GetString().Should().Be("busy");
        using var scope = _other.Services.CreateScope();
        (await scope.ServiceProvider.GetRequiredService<IEventLogRepository>().ExistsAsync(evt.EventId)).Should().BeFalse();
    }

    [Fact]
    public async Task AChangeNobodyHasAnyMore_IsSaidSo_AndStaysListed()
    {
        var lost = new SyncEvent
        {
            EventId = Guid.NewGuid(), NodeId = await JoinedCluster.IdOfAsync(_cluster.Host), EventType = EventTypes.ArticleUpdate,
        };
        await GiveUpOnAsync(_other, lost);
        _cluster.Resume(_other);

        var answer = await RetryAsync(lost.EventId);

        answer.GetProperty("outcome").GetString().Should().Be("not_found");
        using var scope = _other.Services.CreateScope();
        (await scope.ServiceProvider.GetRequiredService<ISyncQuarantineRepository>().GetAllAsync()).Should().ContainSingle();
    }

    [Fact]
    public async Task ByIdAPeerThatRefusesThisNode_GetsNoneOfItsWhitelistChanges_AsOnAPage()
    {
        var peer = await JoinedCluster.IdOfAsync(_other);
        SyncEvent change;
        using (var scope = _cluster.Host.Services.CreateScope())
        {
            await scope.ServiceProvider.GetRequiredService<IEventLogger>().LogWhitelistUpdateAsync(peer, apiAddress: null, "Renamed");
            change = (await scope.ServiceProvider.GetRequiredService<IEventLogRepository>().GetRecentAsync(1)).Single();
            await OwnAdminRights.NoteAsync(scope.ServiceProvider.GetRequiredService<IDbConnectionFactory>(), peer, callerIsSuperadmin: false);
        }
        var store = _cluster.Host.Services.GetRequiredService<SyncTokenStore>();
        using var http = _cluster.Host.CreateClient();

        using var byId = await GetAsync(http, Token(store, peer), change.EventId.ToString());

        byId.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task ByIdAPeerGetsOneEvent_AndABlindPeerNoClearContent()
    {
        var (_, evt) = await ArticleOnHostAsync("By id");
        var peer = await JoinedCluster.IdOfAsync(_other);
        var blind = BlindNodeId.NewId();
        using (var scope = _cluster.Host.Services.CreateScope())
            await scope.ServiceProvider.GetRequiredService<IWhitelistRepository>().CreateAsync(new WhitelistEntry
            {
                NodeId = blind, DisplayName = "Blind", Ed25519PublicKey = new byte[32], Status = "A",
                CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow,
            });
        var store = _cluster.Host.Services.GetRequiredService<SyncTokenStore>();

        using var http = _cluster.Host.CreateClient();
        (await http.GetAsync($"/api/sync/events/{evt.EventId}")).StatusCode.Should().Be(HttpStatusCode.Unauthorized);

        // Upper case in the address: the id is the same id.
        using var found = await GetAsync(http, Token(store, peer), evt.EventId.ToString().ToUpperInvariant());
        found.StatusCode.Should().Be(HttpStatusCode.OK);
        var body = await found.Content.ReadFromJsonAsync<JsonElement>(JsonOpts);
        body.GetProperty("eventId").GetGuid().Should().Be(evt.EventId);
        body.TryGetProperty("actorName", out _).Should().BeFalse("local fields do not leave the node");

        using var missing = await GetAsync(http, Token(store, peer), Guid.NewGuid().ToString());
        missing.StatusCode.Should().Be(HttpStatusCode.NotFound);

        // The host switched metadata encryption on, so its events are sealed; a clear one from before stays withheld from a blind node.
        SyncEvent clear;
        using (var scope = _cluster.Host.Services.CreateScope())
        {
            clear = new SyncEvent
            {
                EventId = Guid.NewGuid(), NodeId = peer, LamportTs = 1, EventType = EventTypes.ArticleCreate, Payload = "{\"Title\":\"clear\"}",
                Signature = new byte[64], ProtocolVersion = 2, CreatedAt = DateTime.UtcNow,
            };
            await scope.ServiceProvider.GetRequiredService<IEventLogRepository>().AppendAsync(clear);
        }
        using var toBlind = await GetAsync(http, Token(store, blind), clear.EventId.ToString());
        toBlind.StatusCode.Should().Be(HttpStatusCode.NotFound);
        using var toFull = await GetAsync(http, Token(store, peer), clear.EventId.ToString());
        toFull.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    // ── Helpers ─────────────────────────────────────────────────────────────────

    private async Task<(Guid Article, SyncEvent Event)> ArticleOnHostAsync(string title)
    {
        var article = await JoinedCluster.AsSystemAsync(_cluster.Host, s => s.GetRequiredService<ArticleService>()
            .CreateAsync(title, "/Notes", [], "text"));
        using var scope = _cluster.Host.Services.CreateScope();
        var evt = (await scope.ServiceProvider.GetRequiredService<IEventLogRepository>().GetRecentAsync(1)).Single();
        return (article.Id, evt);
    }

    private static async Task GiveUpOnAsync(BmbWebApplicationFactory node, SyncEvent evt)
    {
        using var scope = node.Services.CreateScope();
        (await SyncEventQuarantine.RecordPermanentFailureUntilQuarantinedAsync(
            scope.ServiceProvider.GetRequiredService<ISyncQuarantineRepository>(), evt.EventId, evt.EventType, evt.NodeId, "gave up"))
            .Should().BeTrue();
    }

    private async Task<JsonElement> RetryAsync(Guid eventId)
    {
        using var resp = await _cluster.ClientOf(_other).PostAsync($"/api/sync/quarantine/{eventId}/retry", null);
        resp.EnsureSuccessStatusCode();
        return await resp.Content.ReadFromJsonAsync<JsonElement>(JsonOpts);
    }

    // What a node of this version declares, so that the activated host serves it.
    private static string Token(SyncTokenStore store, Guid node) => store.IssueToken(node,
        BeeMemoryBank.Sync.Metadata.EventClasses.SealedProtocol, BeeMemoryBank.Sync.Metadata.MetadataCapabilities.Advertised);

    private static async Task<HttpResponseMessage> GetAsync(HttpClient http, string token, string eventId)
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, $"/api/sync/events/{eventId}");
        req.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", token);
        return await http.SendAsync(req);
    }
}
