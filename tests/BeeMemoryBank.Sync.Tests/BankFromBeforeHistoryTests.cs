using BeeMemoryBank.Core.Models;
using BeeMemoryBank.Storage.Sqlite;
using Dapper;

namespace BeeMemoryBank.Sync.Tests;

/// <summary>
/// A node updated from a release without the folder history: what its rows did not record is not made up, and it goes on
/// like the nodes that have the history.
/// </summary>
public class BankFromBeforeHistoryTests : IAsyncLifetime
{
    private sealed class Node : SyncTestFixture { }

    private readonly Node _a = new();
    private readonly Node _b = new();
    private const string Password = "syncTestPassword";

    public async Task InitializeAsync()
    {
        await _a.InitializeAsync();
        await _b.InitializeAsync();
        await _a.InitService.InitializeAsync("admin", "A", Password);
        await _b.InitService.InitializeAsync("admin", "B", Password);
        await _a.Session.UnlockAsync(Password);
        await _b.Session.UnlockAsync(Password);
        var identity = (await _a.NodeRepo.GetAsync())!;
        await _b.WhitelistRepo.CreateAsync(new WhitelistEntry
        {
            NodeId = identity.NodeId, DisplayName = identity.DisplayName, Ed25519PublicKey = identity.Ed25519PublicKey,
            Status = "A", IsSuperadmin = true, CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow
        });
    }

    public async Task DisposeAsync()
    {
        await _a.DisposeAsync();
        await _b.DisposeAsync();
    }

    [Fact]
    public async Task AnEditOlderThanTheDeletion_ReplacesTheTextOfATrashedRowThatNeverSaidItsVersion()
    {
        var article = await _a.ArticleService.CreateAsync("First", "/HR", [], "one");
        await _a.ArticleService.UpdateAsync(article.Id, "Second", null, null, "two");
        await _a.ArticleService.DeleteAsync(article.Id);
        var (create, edit, delete) = Three(await _a.EventLogRepo.GetAfterSequenceAsync(0, 100), article.Id);
        await _b.ApplyFromAsync(_a, create);
        await _b.ApplyFromAsync(_a, delete);
        // As release 2.13 left it, and the update kept it.
        await ExecuteAsync("UPDATE tbl_article SET text_lamport_ts = NULL, text_source_node_id = NULL", new { });

        await _b.ApplyFromAsync(_a, edit);

        Strings("SELECT title || ' ' || status || ' ' || text_lamport_ts FROM tbl_article")
            .Should().Equal($"Second D {edit.LamportTs}");
        Strings("SELECT title FROM tbl_article_version").Should().Equal(["First"], "the text it replaced is in the history");
    }

    [Fact]
    public async Task ATagRenameOlderThanTheDeletion_ReachesATrashedRowFromBeforeTheTagOrigins()
    {
        var article = await _a.ArticleService.CreateAsync("Note", "/HR", ["todo"], "body");
        var tags = new BeeMemoryBank.Core.Services.ConceptTagService(_a.ConceptTagRepo, new FakeEmbeddingGenerator(), _a.EventLogger);
        await tags.RenameAsync("todo", "tasks");
        await _a.ArticleService.DeleteAsync(article.Id);
        var events = await _a.EventLogRepo.GetAfterSequenceAsync(0, 100);
        await _b.ApplyFromAsync(_a, events.Single(e => e.EventType == EventTypes.ArticleCreate));
        await _b.ApplyFromAsync(_a, events.Single(e => e.EventType == EventTypes.ArticleDelete));
        await ExecuteAsync(
            "UPDATE tbl_article SET text_lamport_ts = NULL, text_source_node_id = NULL; DELETE FROM tbl_article_tag_origin", new { });

        await _b.ApplyFromAsync(_a, events.Single(e => e.EventType == EventTypes.ConceptTagRename));

        Strings("SELECT t.name FROM tbl_article_concept_tag a JOIN tbl_concept_tag t ON t.id = a.concept_tag_id").Should().Equal("tasks");
    }

    [Fact]
    public async Task TheTrashPlaceOfATrashedRow_IsTakenAtTheVersionOfTheDeletion()
    {
        var work = Guid.NewGuid();
        var other = Guid.NewGuid();
        await FolderRowAsync(work, "/Work", 100, other);
        await ExecuteAsync(
            @"INSERT INTO tbl_article (id, title, tree_path, folder_id, status, lamport_ts, source_node_id, created_at, updated_at, deleted_at)
              VALUES (@id, 'Gone', '/Work', @work, 'D', 5, @other, @at, @at, @at)",
            new { id = Guid.NewGuid(), work, other, at = DateTime.UtcNow });

        await TakeInAsync();

        Strings("SELECT CAST(lamport_ts AS TEXT) FROM tbl_folder_use WHERE kind = 1").Should().Equal("5");
    }

    [Fact]
    public async Task TheClockStartsAboveTheVersionsTakenOver_SoThatWhatIsDoneNextStands()
    {
        var folder = Guid.NewGuid();
        await FolderRowAsync(folder, "/Old", 5_000, Guid.NewGuid());

        await TakeInAsync();
        await RestartAsync();
        await _b.FolderService.RenameAsync(folder, "New");
        Strings("SELECT path FROM tbl_folder WHERE status = 'A'").Should().Equal("/New");

        await RestartAsync();
        await _b.FolderService.DeleteAsync(folder);
        await RestartAsync();
        await _b.FolderRepo.RebuildFoldersAsync();

        Strings("SELECT path || ' ' || status FROM tbl_folder").Should().Equal("/New D");
    }

    [Fact]
    public async Task AnArticleInTheRoot_HoldsTheClockAboveIt_SoThatItsNextEditStandsAtANeighbour()
    {
        var article = await _b.ArticleService.CreateAsync("First", "/", [], "one");
        await ApplyAtTheNeighbourAsync(EventTypes.ArticleCreate);
        // The base both came from: the article was edited many times, then an older release restored the bank and emptied the log.
        foreach (var node in new[] { _a, _b })
        {
            await ExecuteAsync(node, "UPDATE tbl_article SET lamport_ts = 5000, text_lamport_ts = 5000; DELETE FROM tbl_event");
            Strings(node, "SELECT ifnull(folder_id, '-') FROM tbl_article").Should().Equal(["-"], "the article has no folder");
        }

        await TakeInAsync();
        await RestartAsync();
        await _b.ArticleService.UpdateAsync(article.Id, "Second", null, null, "two");
        var edit = await ApplyAtTheNeighbourAsync(EventTypes.ArticleUpdate);

        edit.LamportTs.Should().BeGreaterThan(5_000);
        Strings(_a, "SELECT title FROM tbl_article").Should().Equal("Second");
    }

    [Fact]
    public async Task ADeletedArticleWithoutAFolder_HoldsTheClockAboveIt()
    {
        await ArticleRowAsync("D", 5_000);
        // Nobody counts on from a time of 2^53 and more.
        await ArticleRowAsync("D", LamportFloor.TooHigh);

        await TakeInAsync();
        await RestartAsync();

        _b.Clock.Current.Should().BeInRange(5_000, 5_100);
    }

    private async Task<SyncEvent> ApplyAtTheNeighbourAsync(string type)
    {
        var identity = (await _b.NodeRepo.GetAsync())!;
        if (await _a.WhitelistRepo.GetByNodeIdAsync(identity.NodeId) == null)
            await _a.WhitelistRepo.CreateAsync(new WhitelistEntry
            {
                NodeId = identity.NodeId, DisplayName = identity.DisplayName, Ed25519PublicKey = identity.Ed25519PublicKey,
                Status = "A", IsSuperadmin = true, CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow
            });
        var sent = (await _b.EventLogRepo.GetAfterSequenceAsync(0, 100)).Last(e => e.EventType == type);
        await _a.ApplyFromAsync(_b, sent);
        return sent;
    }

    private Task ArticleRowAsync(string status, long lamport) => ExecuteAsync(
        @"INSERT INTO tbl_article (id, title, tree_path, status, lamport_ts, source_node_id, created_at, updated_at)
          VALUES (@id, 'Gone', '/', @status, @lamport, @node, @at, @at)",
        new { id = Guid.NewGuid(), status, lamport, node = Guid.NewGuid(), at = DateTime.UtcNow });

    private static (SyncEvent, SyncEvent, SyncEvent) Three(List<SyncEvent> events, Guid article)
    {
        var mine = events.Where(e => e.ArticleId == article).ToList();
        return (mine.Single(e => e.EventType == EventTypes.ArticleCreate), mine.Single(e => e.EventType == EventTypes.ArticleUpdate),
            mine.Single(e => e.EventType == EventTypes.ArticleDelete));
    }

    /// <summary>The first start after the update, over rows put there as an older release left them.</summary>
    private async Task TakeInAsync()
    {
        await ExecuteAsync("DELETE FROM tbl_migration_marker WHERE key = 'folder_history'", new { });
        await new MigrationRunner(_b.Factory).RunMigrationsAsync();
    }

    /// <summary>What an open of the node does with its clock.</summary>
    private async Task RestartAsync()
    {
        await new MigrationRunner(_b.Factory).RunMigrationsAsync();
        _b.Clock.RaiseTo(await _b.EventLogRepo.GetMaxLamportTimestampAsync());
    }

    private Task FolderRowAsync(Guid id, string path, long lamport, Guid node) => ExecuteAsync(
        @"INSERT INTO tbl_folder (id, path, name, status, lamport_ts, source_node_id, created_at, updated_at)
          VALUES (@id, @path, @name, 'A', @lamport, @node, @at, @at)",
        new { id, path, name = path[1..], lamport, node, at = DateTime.UtcNow });

    private Task ExecuteAsync(string sql, object args) => ExecuteAsync(_b, sql, args);

    private static async Task ExecuteAsync(Node node, string sql, object? args = null)
    {
        using var conn = node.Factory.CreateConnection();
        await conn.ExecuteAsync(sql, args);
    }

    private List<string> Strings(string sql) => Strings(_b, sql);

    private static List<string> Strings(Node node, string sql)
    {
        using var conn = node.Factory.CreateConnection();
        return conn.Query<string>(sql).ToList();
    }
}
