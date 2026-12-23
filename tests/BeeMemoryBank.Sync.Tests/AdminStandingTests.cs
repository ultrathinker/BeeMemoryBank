using BeeMemoryBank.Core.Models;
using BeeMemoryBank.Storage.Sqlite;
using BeeMemoryBank.Sync;
using Dapper;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace BeeMemoryBank.Sync.Tests;

/// <summary>A node the others do not see as a superadmin keeps its edits of a peer's row to itself (OwnAdminRights).</summary>
public class AdminStandingTests : IAsyncLifetime
{
    private sealed class Fixture : SyncTestFixture { }

    private readonly Fixture _node = new();
    private readonly Guid _peer = Guid.NewGuid();

    public async Task InitializeAsync()
    {
        await _node.InitializeAsync();
        await _node.InitService.InitializeAsync("admin", "LocalNode", "pass");
        await _node.Session.UnlockAsync("pass");
        await AddPeerAsync(_peer, "Server");
    }

    public Task DisposeAsync() => _node.DisposeAsync();

    private Task AddPeerAsync(Guid id, string name) => _node.WhitelistRepo.CreateAsync(new WhitelistEntry
    {
        NodeId = id, DisplayName = name, Ed25519PublicKey = new byte[32], Status = "A",
        CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow,
    });

    [Fact]
    public async Task AnAddressProvenOnARefusedNode_IsSavedThereOnly()
    {
        await OwnAdminRights.NoteAsync(_node.Factory, _peer, callerIsSuperadmin: false);
        var service = new PeerAddressService(_node.WhitelistRepo, _node.NodeRepo, _node.EventLogger, new NoAudit(), new NoHttp(),
            NullLogger<PeerAddressService>.Instance, db: _node.Factory);
        var row = (await _node.WhitelistRepo.GetByNodeIdAsync(_peer))!;
        var before = (await _node.EventLogRepo.GetRecentAsync(500, 0, EventTypes.WhitelistUpdate)).Count;

        var result = await service.ApplyProofAsync(row, new PeerProof("http://new.local"), "7", "web");

        result.Outcome.Should().Be(PeerAddressOutcome.SavedHereOnly);
        result.Succeeded.Should().BeTrue();
        result.Message.Should().Contain("Server").And.Contain("administrator");
        var saved = (await _node.WhitelistRepo.GetByNodeIdAsync(_peer))!;
        saved.ApiAddress.Should().Be("http://new.local");
        saved.LamportTs.Should().Be(row.LamportTs, "nothing was published, so an administrator's later change still outranks the row");
        (await _node.EventLogRepo.GetRecentAsync(500, 0, EventTypes.WhitelistUpdate)).Count.Should().Be(before);
    }

    [Fact]
    public async Task OnePeerThatAccepts_OutweighsOneThatHasNotHeardOfThePromotion()
    {
        var hub = Guid.NewGuid();
        await AddPeerAsync(hub, "Hub");
        await OwnAdminRights.NoteAsync(_node.Factory, _peer, callerIsSuperadmin: false);
        (await OwnAdminRights.RefusingPeerAsync(_node.Factory)).Should().Be("Server");
        (await OwnAdminRights.IsRefusedByAsync(_node.Factory, _peer)).Should().BeTrue();

        await OwnAdminRights.NoteAsync(_node.Factory, hub, callerIsSuperadmin: true);

        (await OwnAdminRights.RefusingPeerAsync(_node.Factory)).Should().BeNull();
        (await OwnAdminRights.IsRefusedByAsync(_node.Factory, _peer)).Should().BeFalse();
    }

    /// <summary>What a peer says of this node is evidence: failing to write it down must not fail a session that went through.</summary>
    [Fact]
    public async Task AStandingThatCannotBeWritten_DoesNotFailTheSession()
    {
        using var http = new HttpClient(new Stub(request => request.RequestUri!.AbsolutePath switch
        {
            "/api/sync/identity" => Json(new
            {
                nodeId = _peer, displayName = "Server", ed25519PublicKeyB64 = Convert.ToBase64String(new byte[32]),
                protocolVersion = SyncProtocolVersion.Current,
            }),
            "/api/sync/challenge" => Json(new { challenge = Convert.ToBase64String(new byte[32]), serverNodeId = _peer }),
            "/api/sync/authenticate" => Json(new { token = "t" }),
            "/api/sync/events" when request.Method == HttpMethod.Get => Json(Array.Empty<object>()),
            "/api/sync/events" => Json(new { applied = 0, skipped = 0, lastAppliedSequence = 0, dropped = 0 }),
            "/api/sync/report-position" => Json(new { }),
            "/api/sync/my-standing" => Json(new Blind.MyStanding(_peer, SyncProtocolVersion.Current, false, false, [])),
            _ => new HttpResponseMessage(System.Net.HttpStatusCode.NotFound),
        })) { BaseAddress = new Uri("http://peer.local") };
        var asked = new Channels.PeerReachability();
        var client = new SyncClient(_node.NodeRepo, _node.EventLogRepo, new SyncPositionRepository(_node.Factory),
            new SyncPushPositionRepository(_node.Factory), _node.EventApplier, new SessionNodeAuthSigner(_node.Session),
            NullLogger<SyncClient>.Instance, new PeerNewerProtocolState(), _node.QuarantineRepo, new BlobRepository(_node.Factory),
            reachability: asked, connections: _node.Factory);
        using (var conn = _node.Factory.CreateConnection())
            await conn.ExecuteAsync("CREATE TRIGGER no_note BEFORE INSERT ON tbl_migration_marker BEGIN SELECT RAISE(ABORT, 'database is locked'); END");

        var session = () => client.SyncWithAsync(http, "http://peer.local", _peer);

        await session.Should().NotThrowAsync();
        asked.ShouldAskStanding(_peer, DateTime.UtcNow).Should().BeFalse("the peer was asked in that session");
    }

    private static HttpResponseMessage Json(object body) => new(System.Net.HttpStatusCode.OK)
    {
        Content = new StringContent(System.Text.Json.JsonSerializer.Serialize(body), System.Text.Encoding.UTF8, "application/json"),
    };

    private sealed class Stub(Func<HttpRequestMessage, HttpResponseMessage> answer) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) => Task.FromResult(answer(request));
    }

    private sealed class NoAudit : Core.Interfaces.IAuditLogRepository
    {
        public Task LogAsync(string entityType, string entityId, string action, string actorType, string details) => Task.CompletedTask;
        public Task<int> DeleteOlderThanAsync(DateTime cutoff, CancellationToken cancellationToken = default) => Task.FromResult(0);
    }

    private sealed class NoHttp : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => throw new InvalidOperationException("An address already proven is not probed again.");
    }
}
