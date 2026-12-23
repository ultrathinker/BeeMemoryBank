using BeeMemoryBank.Api.Services;
using BeeMemoryBank.Core.Interfaces;
using BeeMemoryBank.Core.Services;
using BeeMemoryBank.Sync;
using Dapper;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace BeeMemoryBank.Integration.Tests;

/// <summary>
/// A node joins through one node and then talks to another: what the snapshot already holds is not applied again, so no
/// old folder, tag or purge event undoes what happened since (three nodes, the real join).
/// </summary>
[Collection(ProcessWideRateLimiterCollection.Name)]
public class JoinDeliveryTests : IAsyncLifetime
{
    private readonly JoinedCluster _cluster = new();
    private BmbWebApplicationFactory _host = null!;
    private BmbWebApplicationFactory _other = null!;

    public async Task InitializeAsync()
    {
        await _cluster.StartAsync();
        _host = _cluster.Host;
        _other = await _cluster.JoinAsync("Other");
    }

    public Task DisposeAsync()
    {
        _cluster.Dispose();
        return Task.CompletedTask;
    }

    [Theory]
    [InlineData("the host read the other node")]
    [InlineData("the other node only pushed to the host")]
    [InlineData("the host also compacted its log")]
    public async Task ANodeThatJoins_AndThenTalksToAThirdNode_LosesNoArticleAndNoTag(string how)
    {
        await MakeHistoryAsync(_other);
        if (how == "the host read the other node") await _cluster.SyncAsync(_host, _other);
        else await _cluster.SyncAsync(_other, _host);
        if (how == "the host also compacted its log")
        {
            await _cluster.SyncAsync(_other, _host); // the other node has read all of the host's log before it is cut
            await CompactAllAsync(_host);
        }
        var expected = await StateAsync(_host);
        expected.Should().Contain(s => s.StartsWith("N3|/Tmp|")).And.Contain("N1|/Notes|draft");

        _cluster.NewSnapshot();
        var joiner = await _cluster.JoinAsync("Joiner");
        (await StateAsync(joiner)).Should().Equal(expected, "the snapshot holds the history, so what follows replays it");
        // Where the host had read the other node is where the joiner starts reading it: a position it has not pulled itself.
        var read = await PositionAsync(_host, _other);
        var inherited = await PositionAsync(joiner, _other);
        inherited?.LastSequenceNum.Should().Be(read!.LastSequenceNum);
        (inherited is null).Should().Be(read is null);
        inherited?.Inherited.Should().BeTrue();
        (await PositionAsync(joiner, _host))!.Inherited.Should().BeFalse();
        // The third node learns of the joiner from the host, then the joiner talks to it: it pulls and it is pushed to.
        await _cluster.SyncAsync(_host, _other);
        await _cluster.SyncAsync(joiner, _other);
        await _cluster.SyncAsync(_other, joiner);

        (await StateAsync(joiner)).Should().Equal(expected);
        (await StateAsync(_other)).Should().Equal(expected);
    }

    private static async Task<BeeMemoryBank.Core.Models.SyncPosition?> PositionAsync(BmbWebApplicationFactory node, BmbWebApplicationFactory peer)
    {
        var id = await JoinedCluster.IdOfAsync(peer);
        using var scope = node.Services.CreateScope();
        return await scope.ServiceProvider.GetRequiredService<ISyncPositionRepository>().GetAsync(id);
    }

    [Fact]
    public async Task WhatArrivesWhileACachedSnapshotIsServed_IsStillFetchedFromTheOtherNode()
    {
        await MakeHistoryAsync(_other);
        await _cluster.SyncAsync(_host, _other);
        _cluster.NewSnapshot();
        await _cluster.JoinAsync("First"); // builds and caches the snapshot

        await JoinedCluster.AsSystemAsync(_other, services => services.GetRequiredService<ArticleService>()
            .CreateAsync("Late", "/Notes", [], "written after the snapshot"));
        await _cluster.SyncAsync(_host, _other);
        var joiner = await _cluster.JoinAsync("Second"); // served the cached snapshot

        await _cluster.SyncAsync(_host, _other);
        await _cluster.SyncAsync(joiner, _other);

        (await StateAsync(joiner)).Should().Contain(s => s.StartsWith("Late|"));
    }

    [Fact]
    public async Task TheReplayShieldAndThePurgeTraceReachTheNewNode()
    {
        await MakeHistoryAsync(_other);
        await _cluster.SyncAsync(_host, _other);
        var otherId = await JoinedCluster.IdOfAsync(_other);
        using (var scope = _host.Services.CreateScope())
            await scope.ServiceProvider.GetRequiredService<IRestoreReplayShieldRepository>()
                .UpsertShieldAsync(otherId.ToString(), 42, Guid.NewGuid().ToString(), DateTime.UtcNow.ToString("O"));

        _cluster.NewSnapshot();
        var joiner = await _cluster.JoinAsync("Joiner");

        using var joined = joiner.Services.CreateScope();
        (await joined.ServiceProvider.GetRequiredService<IRestoreReplayShieldRepository>().GetShieldThresholdAsync(otherId.ToString()))
            .Should().Be(42);
        using var conn = joined.ServiceProvider.GetRequiredService<IDbConnectionFactory>().CreateConnection();
        (await conn.ExecuteScalarAsync<long>("SELECT COUNT(*) FROM tbl_hard_delete_audit")).Should().BeGreaterThan(0);
        (await conn.ExecuteScalarAsync<long>(
            "SELECT COUNT(*) FROM tbl_hard_delete_audit WHERE user_id IS NOT NULL OR agent_id IS NOT NULL OR entity_title IS NOT NULL"))
            .Should().Be(0, "ids of people and titles of what was purged stay on the node");
    }

    // ── Helpers ─────────────────────────────────────────────────────────────────

    /// <summary>
    /// The history of the review's probe: a folder /Tmp once deleted forever, a later folder renamed to /Tmp that holds an
    /// article, and a tag that was deleted and put back.
    /// </summary>
    private static Task MakeHistoryAsync(BmbWebApplicationFactory node) => JoinedCluster.AsSystemAsync(node, async services =>
    {
        var articles = services.GetRequiredService<ArticleService>();
        var folders = services.GetRequiredService<FolderService>();
        var tags = services.GetRequiredService<ConceptTagService>();
        var purge = services.GetRequiredService<HardDeleteService>();

        var n1 = await articles.CreateAsync("N1", "/Notes", ["draft"], "one");
        var dead = await folders.CreateAsync("/Tmp");
        await articles.CreateAsync("Gone", "/Tmp", [], "purged with its folder");
        var preview = (await purge.PreviewFolderAsync(dead.Id, CancellationToken.None))!;
        await purge.DeleteFolderAsync(dead.Id, preview.Status, preview.Token, null, null, CancellationToken.None);

        await tags.DeleteAsync("draft");
        var other = await folders.CreateAsync("/Other");
        await articles.CreateAsync("N3", "/Other", [], "three");
        await folders.RenameAsync(other.Id, "Tmp");
        await articles.UpdateAsync(n1.Id, tags: ["draft"]);
        return true;
    });

    private static async Task CompactAllAsync(BmbWebApplicationFactory node)
    {
        using var scope = node.Services.CreateScope();
        var log = scope.ServiceProvider.GetRequiredService<IEventLogRepository>();
        var head = await log.GetMaxSequenceAsync();
        await scope.ServiceProvider.GetRequiredService<CompactionService>().ExecuteAsync(head, "test", acceptCuttingOffPeers: true);
        (await log.GetMinSequenceAsync()).Should().BeGreaterThan(head, "the history must be gone from the log");
    }

    private static async Task<List<string>> StateAsync(BmbWebApplicationFactory node)
    {
        using var scope = node.Services.CreateScope();
        using var conn = scope.ServiceProvider.GetRequiredService<IDbConnectionFactory>().CreateConnection();
        return (await conn.QueryAsync<string>(
            @"SELECT a.title || '|' || COALESCE(f.path, '/') || '|' || COALESCE((SELECT group_concat(t.name, ',')
                FROM tbl_article_concept_tag x JOIN tbl_concept_tag t ON t.id = x.concept_tag_id WHERE x.article_id = a.id), '')
              FROM tbl_article a LEFT JOIN tbl_folder f ON f.id = a.folder_id
              WHERE a.status = 'A' ORDER BY a.title")).ToList();
    }
}
