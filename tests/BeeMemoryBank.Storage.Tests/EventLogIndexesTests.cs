using BeeMemoryBank.Storage.Sqlite;
using Dapper;

namespace BeeMemoryBank.Storage.Tests;

/// <summary>
/// Verifies the event-log indexes added by migration 055:
/// - article history (COALESCE(local_article_id, article_id), sequence_num DESC)
/// - recent events by type (COALESCE(local_type, event_type), sequence_num DESC)
/// - case-insensitive event_id lookup (event_id COLLATE NOCASE)
/// </summary>
public class EventLogIndexesTests : IAsyncLifetime
{
    private DbConnectionFactory _factory = null!;
    private EventLogRepository _repo = null!;

    public async Task InitializeAsync()
    {
        DapperConfig.Configure();
        _factory = DbConnectionFactory.CreateInMemory($"bmb_eventidx_{Guid.NewGuid():N}");
        await new MigrationRunner(_factory).RunMigrationsAsync();
        _repo = new EventLogRepository(_factory);
    }

    public Task DisposeAsync()
    {
        _factory.Dispose();
        return Task.CompletedTask;
    }

    [Fact]
    public async Task GetByArticle_QueryPlan_UsesIndexWithoutTempBTree()
    {
        using var conn = _factory.CreateConnection();
        var articleId = Guid.NewGuid().ToString("D");

        var details = (await conn.QueryAsync<(int Id, int Parent, int NotUsed, string Detail)>(
            @"EXPLAIN QUERY PLAN
              SELECT sequence_num FROM tbl_event
              WHERE COALESCE(local_article_id, article_id) = @articleId
              ORDER BY sequence_num DESC LIMIT 50",
            new { articleId })).Select(r => r.Detail).ToList();

        var plan = string.Join(" | ", details);
        plan.Should().Contain("idx_event_article_seq");
        plan.Should().NotContain("USE TEMP B-TREE FOR ORDER BY");
    }

    [Fact]
    public async Task GetRecent_WithEventType_QueryPlan_UsesIndexWithoutTempBTree()
    {
        using var conn = _factory.CreateConnection();

        var details = (await conn.QueryAsync<(int Id, int Parent, int NotUsed, string Detail)>(
            @"EXPLAIN QUERY PLAN
              SELECT sequence_num FROM tbl_event
              WHERE COALESCE(local_type, event_type) = @eventType
              ORDER BY sequence_num DESC LIMIT 50 OFFSET 0",
            new { eventType = "article_update" })).Select(r => r.Detail).ToList();

        var plan = string.Join(" | ", details);
        plan.Should().Contain("idx_event_type_seq");
        plan.Should().NotContain("USE TEMP B-TREE FOR ORDER BY");
    }

    [Fact]
    public async Task GetById_QueryPlan_UsesIndexForCaseInsensitiveLookup()
    {
        using var conn = _factory.CreateConnection();
        var eventId = Guid.NewGuid().ToString("D");

        var details = (await conn.QueryAsync<(int Id, int Parent, int NotUsed, string Detail)>(
            @"EXPLAIN QUERY PLAN
              SELECT sequence_num FROM tbl_event
              WHERE event_id = @eventId COLLATE NOCASE",
            new { eventId })).Select(r => r.Detail).ToList();

        var plan = string.Join(" | ", details);
        plan.Should().Contain("idx_event_id_nocase");
        plan.Should().NotContain("SCAN tbl_event");
    }

    [Fact]
    public async Task AnyHeld_QueryPlan_DoesNotReadTheLog()
    {
        using var conn = _factory.CreateConnection();

        var details = (await conn.QueryAsync<(int Id, int Parent, int NotUsed, string Detail)>(
            "EXPLAIN QUERY PLAN " + EventLogRepository.AnyHeldSql)).Select(r => r.Detail).ToList();

        var plan = string.Join(" | ", details);
        plan.Should().Contain("ix_event_held");
        plan.Should().NotContain("SCAN tbl_event");
    }

    [Fact]
    public async Task ExistsAndGetById_MatchLowerUpperAndMixedCaseStoredIds()
    {
        var lower = Guid.NewGuid();
        var upper = Guid.NewGuid();
        var mixed = Guid.NewGuid();
        var nodeId = Guid.NewGuid().ToString("D");
        var now = DateTime.UtcNow.ToString("o");

        static string MixCase(Guid g)
        {
            var chars = g.ToString("D").ToCharArray();
            for (var i = 0; i < chars.Length; i++)
                chars[i] = (i % 2 == 0) ? char.ToUpperInvariant(chars[i]) : char.ToLowerInvariant(chars[i]);
            return new string(chars);
        }

        using (var conn = _factory.CreateConnection())
        {
            foreach (var stored in new[] { lower.ToString("D"), upper.ToString("D").ToUpperInvariant(), MixCase(mixed) })
            {
                await conn.ExecuteAsync(
                    @"INSERT INTO tbl_event (event_id, node_id, lamport_ts, event_type, payload, signature, protocol_version, created_at)
                      VALUES (@id, @nodeId, 1, 'article_create', '{}', X'00', 2, @now)",
                    new { id = stored, nodeId, now });
            }
        }

        (await _repo.ExistsAsync(lower)).Should().BeTrue();
        (await _repo.ExistsAsync(upper)).Should().BeTrue("uppercase rows written without Dapper's Guid handler must still match");
        (await _repo.ExistsAsync(mixed)).Should().BeTrue("mixed-case rows from imported snapshots must still match");

        (await _repo.GetByIdAsync(lower))!.EventId.Should().Be(lower);
        (await _repo.GetByIdAsync(upper))!.EventId.Should().Be(upper);
        (await _repo.GetByIdAsync(mixed))!.EventId.Should().Be(mixed);
    }

    [Fact]
    public async Task GetByArticle_And_GetRecent_UseCoalesceLocalColumns_NewestFirst()
    {
        var nodeId = Guid.NewGuid();
        var articleA = Guid.NewGuid();
        var articleB = Guid.NewGuid();
        var now = DateTime.UtcNow;

        // Plain row for articleA
        await _repo.AppendAsync(new BeeMemoryBank.Core.Models.SyncEvent
        {
            EventId = Guid.NewGuid(),
            NodeId = nodeId,
            LamportTs = 1,
            EventType = "article_create",
            ArticleId = articleA,
            Payload = "{}",
            Signature = [0],
            ProtocolVersion = 2,
            CreatedAt = now
        });

        // Sealed row whose local_article_id points at articleA and local_type is article_update
        await _repo.AppendAsync(new BeeMemoryBank.Core.Models.SyncEvent
        {
            EventId = Guid.NewGuid(),
            NodeId = nodeId,
            LamportTs = 2,
            EventType = "sealed",
            ArticleId = null,
            Payload = "{}",
            Signature = [0],
            ProtocolVersion = 4,
            CreatedAt = now
        }, local: new BeeMemoryBank.Core.Models.EventRowLocal(LocalType: "article_update", LocalArticleId: articleA));

        // Unrelated row for articleB
        await _repo.AppendAsync(new BeeMemoryBank.Core.Models.SyncEvent
        {
            EventId = Guid.NewGuid(),
            NodeId = nodeId,
            LamportTs = 3,
            EventType = "article_update",
            ArticleId = articleB,
            Payload = "{}",
            Signature = [0],
            ProtocolVersion = 2,
            CreatedAt = now
        });

        var history = await _repo.GetByArticleAsync(articleA, 10);
        history.Select(e => e.LamportTs).Should().Equal(2, 1);
        history[0].EventType.Should().Be("article_update");
        history[0].ArticleId.Should().Be(articleA);

        var recent = await _repo.GetRecentAsync(10, 0, "article_update");
        recent.Select(e => e.LamportTs).Should().Equal(3, 2);
    }
}
