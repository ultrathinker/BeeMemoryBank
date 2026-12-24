using System.Net.Http.Json;
using System.Text.Json;
using BeeMemoryBank.Core.Interfaces;
using BeeMemoryBank.Core.Models;
using BeeMemoryBank.Core.Services;
using BeeMemoryBank.Crypto;
using BeeMemoryBank.Sync;
using Dapper;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace BeeMemoryBank.Integration.Tests;

/// <summary>
/// What a push learns about each event: "later" stops the sender's position before it, "rejected" (the receiver has
/// given up) does not stop anything behind it.
/// </summary>
public class PushDeliveryTests : IAsyncLifetime
{
    private BmbWebApplicationFactory _nodeA = null!;
    private BmbWebApplicationFactory _nodeB = null!;
    private HttpClient _clientA = null!;
    private const string MasterPassword = "sharedPassword123";
    private static readonly JsonSerializerOptions JsonOpts = new(JsonSerializerDefaults.Web);

    public async Task InitializeAsync()
    {
        _nodeA = new BmbWebApplicationFactory();
        _nodeB = new BmbWebApplicationFactory();
        await _nodeA.InitializeNodeAsync("NodeA", MasterPassword);
        _clientA = _nodeA.CreateClient();
        (await _clientA.PostAsJsonAsync("/api/session/unlock", new { Password = MasterPassword })).EnsureSuccessStatusCode();
        await _nodeB.JoinNodeAsync(_clientA, "NodeB", MasterPassword);
        using var clientB = _nodeB.CreateClient();
        (await clientB.PostAsJsonAsync("/api/session/unlock", new { Password = MasterPassword })).EnsureSuccessStatusCode();
    }

    public Task DisposeAsync()
    {
        _clientA.Dispose();
        _nodeA.Dispose();
        _nodeB.Dispose();
        return Task.CompletedTask;
    }

    [Fact]
    public async Task ASecondEventThatCanNeverApply_DoesNotStopTheOtherElevenHundredAndNinetyNine()
    {
        var events = await LogOnBAsync(1200);
        await BreakSignatureOnBAsync(events[1].EventId);

        // Five attempts are a permanent failure's budget; a sixth round passes over it.
        for (var round = 0; round < 8; round++)
            await SyncBWithAAsync();

        using var scope = _nodeA.Services.CreateScope();
        var log = scope.ServiceProvider.GetRequiredService<IEventLogRepository>();
        var arrived = 0;
        foreach (var evt in events)
            if (await log.ExistsAsync(evt.EventId)) arrived++;
        arrived.Should().Be(1199);
        (await log.ExistsAsync(events[1].EventId)).Should().BeFalse();
        var quarantine = await SyncEventQuarantine.ListAllAsync(scope.ServiceProvider.GetRequiredService<ISyncQuarantineRepository>());
        quarantine.Should().ContainSingle(e => e.EventId == events[1].EventId).Which.Quarantined.Should().BeTrue();
    }

    [Fact]
    public async Task TheAnswerNamesEachEvent_AndAnEventGivenUpOnDoesNotHoldThePrefix()
    {
        var events = await LogOnBAsync(3);
        var bad = Copy(events[1]);
        bad.Signature = new byte[64];
        SyncEvent[] batch = [events[0], bad, events[2]];
        var token = await AuthBOnAAsync();

        var first = await PushAsync(token, batch);
        Outcomes(first).Should().Equal("applied", "later", "applied");
        first.GetProperty("lastAppliedSequence").GetInt64().Should().Be(events[0].SequenceNum);

        JsonElement last = first;
        for (var i = 1; i < SyncEventQuarantine.QuarantineThreshold; i++) last = await PushAsync(token, batch);

        Outcomes(last).Should().Equal("applied", "rejected", "applied");
        last.GetProperty("dropped").GetInt32().Should().Be(1, "a sender of an older version moves past what is dropped");
        last.GetProperty("skipped").GetInt32().Should().Be(0);
        last.GetProperty("lastAppliedSequence").GetInt64().Should().Be(events[2].SequenceNum);
    }

    [Fact]
    public async Task AnEventThatWaitsForItsBytes_IsAnsweredLater_HoweverOftenItIsSent()
    {
        // Logged on B, sent without its blob: the bytes may still come.
        SyncEvent create;
        using (var scope = _nodeB.Services.CreateScope())
        {
            var logger = scope.ServiceProvider.GetRequiredService<IEventLogger>();
            var bytes = System.Text.Encoding.UTF8.GetBytes("bytes that were not sent");
            await logger.LogMediaCreateAsync(new BeeMemoryBank.Core.Models.Media
            {
                Id = Guid.NewGuid(), FileName = "a.bin", ContentType = "application/octet-stream", FileSize = bytes.Length,
                EncryptedDek = new byte[32], DekIV = new byte[12], IV = new byte[12], Status = "A", Kind = "attachment",
                CreatedAt = DateTime.UtcNow,
            }, bytes);
            create = (await scope.ServiceProvider.GetRequiredService<IEventLogRepository>().GetRecentAsync(1)).Single();
        }
        var token = await AuthBOnAAsync();

        JsonElement answer = default;
        for (var i = 0; i < SyncEventQuarantine.QuarantineThreshold + 2; i++) answer = await PushAsync(token, [create]);

        Outcomes(answer).Should().Equal("later");
        answer.GetProperty("skipped").GetInt32().Should().Be(1);
        answer.GetProperty("dropped").GetInt32().Should().Be(0);
    }

    /// <summary>A sender moves on once it is answered, so what the answer speaks of is on disk by then: each route ends
    /// with a full commit, which leaves its mark.</summary>
    [Fact]
    public async Task WhatAPushOrAnUploadBringsIsPutOnDiskBeforeTheAnswer()
    {
        var events = await LogOnBAsync(3);
        var token = await AuthBOnAAsync();
        var before = OnDiskMarkOfA();

        await PushAsync(token, [.. events]);
        var pushed = OnDiskMarkOfA();

        var bytes = System.Text.Encoding.UTF8.GetBytes("a blob of a push");
        using var upload = new HttpRequestMessage(HttpMethod.Post, "/api/sync/blobs")
        {
            Content = JsonContent.Create(new { blobs = new[] { new { hash = BlobHash.Compute(bytes), data = Convert.ToBase64String(bytes) } } }),
        };
        upload.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", token);
        using var uploaded = await _clientA.SendAsync(upload);
        uploaded.EnsureSuccessStatusCode();

        pushed.Should().NotBeNull().And.NotBe(before);
        OnDiskMarkOfA().Should().NotBe(pushed);
    }

    private string? OnDiskMarkOfA()
    {
        using var scope = _nodeA.Services.CreateScope();
        using var conn = scope.ServiceProvider.GetRequiredService<IDbConnectionFactory>().CreateConnection();
        return conn.ExecuteScalar<string?>("SELECT value FROM tbl_migration_marker WHERE key = 'received_on_disk'");
    }

    // ── Helpers ─────────────────────────────────────────────────────────────────

    /// <summary>Cheap events of B's own, each a no-op on the receiver.</summary>
    private async Task<List<SyncEvent>> LogOnBAsync(int count)
    {
        using var scope = _nodeB.Services.CreateScope();
        var logger = scope.ServiceProvider.GetRequiredService<IEventLogger>();
        var log = scope.ServiceProvider.GetRequiredService<IEventLogRepository>();
        var before = await log.GetMaxSequenceAsync();
        for (var i = 0; i < count; i++) await logger.LogConceptTagDeleteAsync($"none-{i}");
        var self = (await scope.ServiceProvider.GetRequiredService<INodeIdentityRepository>().GetAsync())!.NodeId;
        return (await log.GetAfterSequenceAsync(before, count + 100)).Where(e => e.NodeId == self).ToList();
    }

    private async Task BreakSignatureOnBAsync(Guid eventId)
    {
        using var scope = _nodeB.Services.CreateScope();
        using var conn = scope.ServiceProvider.GetRequiredService<IDbConnectionFactory>().CreateConnection();
        (await conn.ExecuteAsync("UPDATE tbl_event SET signature = zeroblob(64) WHERE event_id = @eventId COLLATE NOCASE", new { eventId }))
            .Should().Be(1);
    }

    private async Task SyncBWithAAsync()
    {
        using var serverScope = _nodeA.Services.CreateScope();
        var a = (await serverScope.ServiceProvider.GetRequiredService<INodeIdentityRepository>().GetAsync())!.NodeId;
        using var scope = _nodeB.Services.CreateScope();
        await scope.ServiceProvider.GetRequiredService<SyncClient>().SyncWithAsync(_clientA, "", a);
    }

    private static SyncEvent Copy(SyncEvent e) => JsonSerializer.Deserialize<SyncEvent>(JsonSerializer.Serialize(e, JsonOpts), JsonOpts)!;

    private async Task<JsonElement> PushAsync(string token, SyncEvent[] events)
    {
        using var req = new HttpRequestMessage(HttpMethod.Post, "/api/sync/events") { Content = JsonContent.Create(events) };
        req.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", token);
        using var resp = await _clientA.SendAsync(req);
        resp.EnsureSuccessStatusCode();
        return await resp.Content.ReadFromJsonAsync<JsonElement>(JsonOpts);
    }

    private static List<string> Outcomes(JsonElement answer) =>
        answer.GetProperty("outcomes").EnumerateArray().Select(o => o.GetProperty("outcome").GetString()!).ToList();

    private async Task<string> AuthBOnAAsync()
    {
        using var challengeResp = await _clientA.PostAsync("/api/sync/challenge", null);
        var challenge = await challengeResp.Content.ReadFromJsonAsync<JsonElement>(JsonOpts);
        using var scope = _nodeB.Services.CreateScope();
        var identity = (await scope.ServiceProvider.GetRequiredService<INodeIdentityRepository>().GetAsync())!;
        var challengeB64 = challenge.GetProperty("challenge").GetString()!;
        var payload = "BMB-CHALLENGE-V2\0"u8.ToArray()
            .Concat(challenge.GetProperty("serverNodeId").GetGuid().ToByteArray())
            .Concat(Convert.FromBase64String(challengeB64))
            .ToArray();
        var dek = scope.ServiceProvider.GetRequiredService<SessionService>().GetMasterDek();
        byte[] signature;
        try
        {
            signature = NodeIdentityVault.SignWithIdentity(identity.Ed25519PrivateKey, identity.Ed25519PrivateKeyIV,
                identity.Ed25519PrivateKeyV, identity.NodeId, dek, payload);
        }
        finally { Array.Clear(dek); }
        using var authResp = await _clientA.PostAsJsonAsync("/api/sync/authenticate", new
        {
            NodeId = identity.NodeId, ChallengeB64 = challengeB64, SignatureB64 = Convert.ToBase64String(signature),
            ProtocolVersion = SyncProtocolVersion.Current,
        });
        authResp.EnsureSuccessStatusCode();
        return (await authResp.Content.ReadFromJsonAsync<JsonElement>(JsonOpts)).GetProperty("token").GetString()!;
    }
}
