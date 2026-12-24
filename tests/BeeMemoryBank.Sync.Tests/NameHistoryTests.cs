using System.Text.Json;
using System.Text.Json.Serialization;
using BeeMemoryBank.Core.Models;
using BeeMemoryBank.Storage.Sqlite;
using Dapper;
using Microsoft.Data.Sqlite;

namespace BeeMemoryBank.Sync.Tests;

/// <summary>
/// The history of folder and tag operations travels with a snapshot, so a node that joined treats a late write with an old
/// name like the nodes that saw the operation; and what an older release reads of the new event field.
/// </summary>
public class NameHistoryTests : IAsyncLifetime
{
    private sealed class Node : SyncTestFixture { }

    private readonly Node _a = new();
    private readonly Node _b = new();
    private readonly Node _joined = new();

    public async Task InitializeAsync()
    {
        await _a.InitializeAsync();
        await _b.InitializeAsync();
        await _joined.InitializeAsync();
        await _a.InitService.InitializeAsync("admin", "A", Password);
        await _b.InitService.InitializeAsync("admin", "B", Password);
        await _joined.InitService.InitializeAsync("admin", "Joined", Password);
        await _a.Session.UnlockAsync(Password);
        foreach (var node in new[] { _a, _b, _joined })
            foreach (var other in new[] { _a, _b })
                if (node != other)
                    await TrustAsync(node, other);
    }

    private const string Password = "syncTestPassword";

    public async Task DisposeAsync()
    {
        await _a.DisposeAsync();
        await _b.DisposeAsync();
        await _joined.DisposeAsync();
    }

    private static async Task TrustAsync(Node node, Node other)
    {
        var identity = (await other.NodeRepo.GetAsync())!;
        await node.WhitelistRepo.CreateAsync(new WhitelistEntry
        {
            NodeId = identity.NodeId, DisplayName = identity.DisplayName, Ed25519PublicKey = identity.Ed25519PublicKey,
            Status = "A", IsSuperadmin = true, CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow
        });
    }

    private static async Task<List<SyncEvent>> EventsAsync(Node node) => await node.EventLogRepo.GetAfterSequenceAsync(0, 1000);

    private static async Task ApplyAllAsync(Node to, Node from, IEnumerable<SyncEvent> events)
    {
        foreach (var evt in events)
            await to.ApplyFromAsync(from, evt);
    }

    /// <summary>What a join does with the host's snapshot: every replicated table replaces the joiner's, by column name.</summary>
    private static void CopySnapshot(Node host, Node joiner)
    {
        using var hostConn = host.Factory.CreateConnection();
        var hostPath = ((SqliteConnection)hostConn).DataSource;
        using var conn = (SqliteConnection)joiner.Factory.CreateConnection();
        conn.Execute("PRAGMA foreign_keys = OFF");
        conn.Execute(joiner.Factory.AttachStatement(hostPath, "snap"));
        using (var tx = conn.BeginTransaction())
        {
            foreach (var table in SnapshotTables.Replicated)
            {
                if (!SnapshotTableImport.SnapshotHasTable(conn, tx, table)) continue;
                conn.Execute($"DELETE FROM [{table}]", transaction: tx);
                SnapshotTableImport.CopyTable(conn, tx, table, orIgnore: false);
            }
            tx.Commit();
        }
        conn.Execute("DETACH DATABASE snap");
        conn.Execute("PRAGMA foreign_keys = ON");
    }

    private static List<string> Strings(Node node, string sql)
    {
        using var conn = node.Factory.CreateConnection();
        return conn.Query<string>(sql).ToList();
    }

    /// <summary>
    /// Two folders brought to one name stay two: who then deletes the one under the plain name deletes that one, and the
    /// other takes the name, on every node alike.
    /// </summary>
    [Fact]
    public async Task ADeletionOfOneOfTwoFoldersOfOneName_TakesThatOne_OnEveryNode()
    {
        var left = await _a.FolderService.CreateAsync("/Left");
        var one = await _a.ArticleService.CreateAsync("One", "/Left", [], "body");
        await _b.Session.UnlockAsync(Password);
        await ApplyAllAsync(_b, _a, await EventsAsync(_a));
        var fromA = (await EventsAsync(_a)).Count;
        var fromB = (await EventsAsync(_b)).Count;

        await _b.FolderService.CreateAsync("/Right");
        var two = await _b.ArticleService.CreateAsync("Two", "/Right", [], "body");
        await _a.FolderService.RenameAsync(left.Id, "Right");
        var madeByB = (await EventsAsync(_b)).Skip(fromB).ToList();
        await ApplyAllAsync(_b, _a, (await EventsAsync(_a)).Skip(fromA).ToList());
        await ApplyAllAsync(_a, _b, madeByB);

        var seen = (await _b.FolderRepo.GetByPathAsync("/Right"))!;
        var known = (await EventsAsync(_b)).Count;
        await _b.FolderService.DeleteAsync(seen.Id);
        await ApplyAllAsync(_a, _b, (await EventsAsync(_b)).Skip(known).ToList());

        foreach (var node in new[] { _a, _b })
        {
            Strings(node, "SELECT path FROM tbl_folder WHERE status = 'A' AND path <> '/' ORDER BY path").Should().Equal("/Right");
            Strings(node, "SELECT tree_path FROM tbl_article ORDER BY tree_path").Should().Equal("/", "/Right");
        }
        const string places = "SELECT title || ' ' || tree_path FROM tbl_article ORDER BY title";
        Strings(_b, places).Should().Equal(Strings(_a, places));
    }

    [Fact]
    public async Task AJoinedNode_DoesNotBringBackARenamedTagOrFolder_FromALateWrite()
    {
        var folder = await _a.FolderService.CreateAsync("/Inbox");
        var article = await _a.ArticleService.CreateAsync("Note", "/Inbox", ["todo"], "body");
        var common = await EventsAsync(_a);
        await ApplyAllAsync(_b, _a, common);

        // B, which hears nothing more of A, writes another article with the old names.
        await _b.Session.UnlockAsync(Password);
        await _b.ArticleService.CreateAsync("Written offline", "/Inbox", ["todo"], "offline body");

        // The renames are newer than that write.
        _a.Clock.Update(1_000);
        await _a.FolderService.RenameAsync(folder.Id, "Archive");
        var tags = new BeeMemoryBank.Core.Services.ConceptTagService(_a.ConceptTagRepo,
            new FakeEmbeddingGenerator(), _a.EventLogger);
        await tags.RenameAsync("todo", "tasks");

        CopySnapshot(_a, _joined);

        var writer = (await _b.NodeRepo.GetAsync())!.NodeId;
        var late = (await EventsAsync(_b)).Where(e => e.NodeId == writer).ToList();
        late.Should().NotBeEmpty();
        await ApplyAllAsync(_joined, _b, late);

        Strings(_joined, "SELECT path FROM tbl_folder WHERE status = 'A' ORDER BY path").Should().Equal("/Archive");
        Strings(_joined, "SELECT name FROM tbl_concept_tag ORDER BY name").Should().Equal("tasks");
        Strings(_joined, "SELECT DISTINCT tree_path FROM tbl_article").Should().Equal("/Archive");
    }

    [Fact]
    public async Task FolderEventsOfAPeer_LeaveAMirrorOfSomeoneElsesShareAlone()
    {
        var team = await _a.FolderService.CreateAsync("/Team");
        await ApplyAllAsync(_b, _a, await EventsAsync(_a));
        // B's own mirrors: below a folder of the network, and at a path the network does not have yet.
        await _b.FolderRepo.CreateAsync(Mirror("/Team/Mirror", "/Team"));
        await _b.FolderRepo.CreateAsync(Mirror("/Outside", null));

        var seen = (await EventsAsync(_a)).Count;
        var outside = await _a.FolderService.CreateAsync("/Outside");
        await _a.FolderService.RenameAsync(outside.Id, "Elsewhere");
        await _a.FolderService.DeleteAsync(outside.Id);
        await _a.FolderService.DeleteAsync(team.Id);
        await ApplyAllAsync(_b, _a, (await EventsAsync(_a)).Skip(seen));

        Strings(_b, "SELECT path FROM tbl_folder WHERE status = 'A' AND remote_subscription_id IS NOT NULL ORDER BY path")
            .Should().Equal(["/Outside (2)", "/Team/Mirror"], "a mirror gives the name up to a folder of the network");
        Strings(_b, "SELECT path FROM tbl_folder WHERE status = 'A' AND path = '/Team'")
            .Should().ContainSingle("the mirror still needs its parent");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ARenameOfTheNetwork_LeavesAMirrorBelowWhereItIs_AndClosedAsBefore(bool nameTaken)
    {
        var team = await _a.FolderService.CreateAsync("/Team");
        await _a.FolderService.CreateAsync("/Team/Plans");
        await ApplyAllAsync(_b, _a, await EventsAsync(_a));
        await _b.Session.UnlockAsync(Password);
        // Made here only, so that the rename brings a second folder to its name on this node.
        if (nameTaken) await _b.FolderService.CreateAsync("/Club");
        await _b.ArticleService.CreateAsync("Theirs", "/Team/Mirror", [], "body");
        var mounted = (await _b.FolderRepo.GetByPathAsync("/Team/Mirror"))!;
        mounted.RemoteSubscriptionId = Guid.NewGuid();
        await _b.FolderRepo.UpdateAsync(mounted);
        using (var conn = _b.Factory.CreateConnection())
        {
            conn.Execute(
                """
                INSERT INTO tbl_role_folder_acl_entry (role_name, folder_id, effect, is_read_only, created_at)
                SELECT 'user', id, 'deny', 0, '2026-01-01T00:00:00Z' FROM tbl_folder WHERE path = '/Team'
                """);
        }

        var seen = (await EventsAsync(_a)).Count;
        await _a.FolderService.RenameAsync(team.Id, nameTaken ? "Club" : "Squad");
        await ApplyAllAsync(_b, _a, (await EventsAsync(_a)).Skip(seen));

        var to = nameTaken ? "/Club" : "/Squad";
        Strings(_b, "SELECT path FROM tbl_folder WHERE status = 'A' AND path LIKE '/%' AND path NOT LIKE '/.%' AND path <> '/' ORDER BY path")
            .Should().Equal(nameTaken ? [to, "/Club (2)", to + "/Plans", "/Team", "/Team/Mirror"] : [to, to + "/Plans", "/Team", "/Team/Mirror"]);
        Strings(_b,
                """
                SELECT f.path || '|' || a.tree_path FROM tbl_article a JOIN tbl_folder f ON f.id = a.folder_id WHERE a.title = 'Theirs'
                """)
            .Should().Equal("/Team/Mirror|/Team/Mirror");
        Strings(_b,
                """
                SELECT f.path FROM tbl_role_folder_acl_entry r JOIN tbl_folder f ON f.id = r.folder_id
                WHERE r.effect = 'deny' ORDER BY f.path
                """)
            .Should().Equal([to, "/Team"], "the mirror under the folder made again stays closed to whom it was");
    }

    [Fact]
    public async Task DeletingATrashedArticleAgain_WritesNothing_AndBothNodesKeepWhereItWas()
    {
        await _a.FolderService.CreateAsync("/HR");
        var article = await _a.ArticleService.CreateAsync("Note", "/HR", [], "body");
        await _a.ArticleService.DeleteAsync(article.Id);
        var events = (await EventsAsync(_a)).Count;

        await _a.ArticleService.DeleteAsync(article.Id);

        (await EventsAsync(_a)).Should().HaveCount(events, "there was nothing to delete");
        await ApplyAllAsync(_b, _a, await EventsAsync(_a));
        const string row = "SELECT status || ' ' || lamport_ts || ' ' || upper(ifnull(trash_folder_id, '-')) || ' ' || tree_path FROM tbl_article";
        Strings(_b, row).Should().Equal(Strings(_a, row));
    }

    private static Folder Mirror(string path, string? parent) => new()
    {
        Id = Guid.NewGuid(), Path = path, Name = path[(path.LastIndexOf('/') + 1)..], ParentPath = parent, Status = "A",
        RemoteSubscriptionId = Guid.NewGuid(), RemoteOriginId = Guid.NewGuid().ToString(), CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow
    };

    // ── What a node of release 2.12 reads ────────────────────────────────────

    private sealed record ArticleEventPayload212(
        [property: JsonPropertyName("title")] string Title,
        [property: JsonPropertyName("tree_path")] string TreePath,
        [property: JsonPropertyName("concept_tags")] string[]? ConceptTags,
        [property: JsonPropertyName("ciphertext_sha256")] string? CiphertextSha256,
        [property: JsonPropertyName("status")] string Status);

    [Fact]
    public async Task AnArticleEventWithTheNewField_ReadsTheSameForAnOlderNode()
    {
        var folder = await _a.FolderService.CreateAsync("/Inbox");
        await _a.FolderService.RenameAsync(folder.Id, "Archive");
        await _a.ArticleService.CreateAsync("Note", "/Inbox", ["todo"], "body");

        var evt = (await EventsAsync(_a)).Single(e => e.EventType == EventTypes.ArticleCreate);
        var now = JsonSerializer.Deserialize<ArticleEventPayload>(evt.Payload)!;
        var old = JsonSerializer.Deserialize<ArticleEventPayload212>(evt.Payload)!;

        now.FolderBase.Should().NotBeNull("the writer knew of the rename away from this path");
        old.Should().BeEquivalentTo(new ArticleEventPayload212(now.Title, now.TreePath, now.ConceptTags, now.CiphertextSha256, now.Status));
    }

    private sealed record ArticleDeletePayload212([property: JsonPropertyName("deleted_at")] DateTime DeletedAt);

    [Fact]
    public async Task AnArticleDeletionWithTheNewFields_ReadsTheSameForAnOlderNode()
    {
        await _a.FolderService.CreateAsync("/Inbox");
        var article = await _a.ArticleService.CreateAsync("Note", "/Inbox", [], "body");
        await _a.ArticleService.DeleteAsync(article.Id);

        var evt = (await EventsAsync(_a)).Single(e => e.EventType == EventTypes.ArticleDelete);
        var now = JsonSerializer.Deserialize<ArticleDeletePayload>(evt.Payload)!;

        now.TreePath.Should().Be("/Inbox");
        now.FolderId.Should().NotBeNull();
        JsonSerializer.Deserialize<ArticleDeletePayload212>(evt.Payload)!.DeletedAt.Should().Be(now.DeletedAt);
    }

    [Fact]
    public async Task AnArticleWrittenToAPathTheWriterKnewWasRenamedAway_StaysAtThatPath()
    {
        var folder = await _a.FolderService.CreateAsync("/Inbox");
        await _a.FolderService.RenameAsync(folder.Id, "Archive");
        await _a.ArticleService.CreateAsync("New in a new Inbox", "/Inbox", [], "body");

        await ApplyAllAsync(_b, _a, await EventsAsync(_a));

        Strings(_b, "SELECT tree_path FROM tbl_article").Should().Equal("/Inbox");
        Strings(_b, "SELECT path FROM tbl_folder WHERE status = 'A' ORDER BY path").Should().Equal("/Archive", "/Inbox");
    }
}
