using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using BeeMemoryBank.Core.Interfaces;
using BeeMemoryBank.Core.Models;
using BeeMemoryBank.Core.Services;
using BeeMemoryBank.Crypto;
using BeeMemoryBank.Storage.Sqlite;
using Dapper;


namespace BeeMemoryBank.Sync.Tests;

/// <summary>
/// Replays the same signed sync events through the real <see cref="EventApplier"/> on two nodes in
/// different orders and compares all visible state: folders (path, parent, status, orphan check),
/// articles (path, title, body digest, status, protected), concept tags and article-tag links,
/// attachments, hard-delete audit rows, tombstones, conflict versions, quarantine rows, and
/// persistent apply failures. Implicitly created folder IDs are excluded from comparison because
/// nodes generate them locally.
/// </summary>
public class EventOrderConvergenceTests
{
    private const int RandomOrderSeed = 20261222;
    private const int RandomPermutationCount = 40;

    /// <summary>Every named scenario; each must converge.</summary>
    private static readonly string[] AllScenarioNames =
    [
        "folder_rename_vs_article_edit_old_path",
        "folder_rename_parent_vs_child",
        "same_folder_path_created_on_two_nodes",
        "tag_rename_vs_article_edit_old_tag",
        "hard_delete_vs_newer_article_edit",
        "hard_delete_before_article_create",
        "media_of_hard_deleted_article",
        "old_tag_delete_after_newer_state",
        "old_folder_rename_after_newer_state",
        "old_folder_hard_delete_by_path",
        "article_delete_vs_concurrent_edit_trash_content",
        "article_edit_winning_over_delete_tombstone_and_conflict",
        "tag_rename_vs_delete_vs_older_edit",
        "tag_merge_vs_merge_of_one_tag",
        "tag_two_renames_of_one_tag",
        "tag_case_only_renames",
        "folder_delete_vs_older_write",
        "folder_delete_vs_newer_write",
        "folder_delete_vs_rename",
        "folder_move_vs_rename_of_the_moved",
        "folder_move_into_renamed_folder",
        "folder_rename_onto_a_path_created_elsewhere",
        "two_folders_renamed_to_one_path",
        "folder_two_renames_then_old_write",
        "folder_delete_of_a_tree_vs_write_below",
        "folder_rename_vs_new_subfolder",
        "trashed_article_of_a_deleted_folder_vs_late_edit",
        "trashed_article_vs_late_edit_after_a_new_folder_of_the_name",
        "article_delete_vs_folder_delete",
        "trashed_article_moved_by_an_edit_the_deletion_outranks",
        "old_write_vs_new_folder_renamed_after_a_deletion",
    ];

    public static TheoryData<string> ScenarioNames()
    {
        var data = new TheoryData<string>();
        foreach (var name in AllScenarioNames.OrderBy(k => k, StringComparer.Ordinal))
            data.Add(name);
        return data;
    }

    [Theory]
    [MemberData(nameof(ScenarioNames))]
    public async Task Named_scenario_converges(string scenarioName)
    {
        var scenario = BuildNamedScenario(scenarioName);
        var result = await RunTwoOrdersAsync(scenario);

        result.Diverged.Should().BeFalse(result.DescribeDiff());
    }

    /// <summary>
    /// What a person who may not open the folder sees: the lists of activity and of the MCP log filter a deleted article
    /// by the path its trash row keeps, so that path has to name the closed folder in every order.
    /// </summary>
    [Theory]
    [InlineData("trashed_article_of_a_deleted_folder_vs_late_edit")]
    [InlineData("trashed_article_vs_late_edit_after_a_new_folder_of_the_name")]
    [InlineData("article_delete_vs_folder_delete")]
    public async Task A_deleted_article_of_a_closed_folder_stays_closed_in_every_order(string scenarioName)
    {
        var scenario = BuildNamedScenario(scenarioName);
        var holder = new CallerScopeHolder
        {
            Scope = new HttpCallerScope(isSuperadmin: false, denyPaths: new HashSet<string> { "/r/Inbox" }, allowPaths: []),
        };
        var article = scenario.Common.Concat(scenario.OrderX).Select(e => e.ArticleId).First(id => id != null)!.Value;

        foreach (var order in new[] { scenario.OrderX, scenario.OrderY })
        {
            using var node = await CreateNodeAsync(scenario.Authors);
            await ApplyAndSnapshotAsync(node, scenario.Common.Concat(order).ToArray());

            (await node.Fixture.ArticleRepo.GetByIdAsync(article, includeDeleted: true))!.Status.Should().Be("D");
            (await new ArticleRepository(node.Fixture.Factory, holder).GetByIdAsync(article, includeDeleted: true))
                .Should().BeNull("the title is not for someone the folder of the article is closed to");
        }
    }

    /// <summary>A repeated deletion, and one of a release up to 2.13, name no folder: the one already known stays.</summary>
    [Fact]
    public async Task AnArticleDeletionNamingNoPlace_DoesNotEraseTheKnownOne_InAnyOrder()
    {
        var a = new Author("A");
        var b = new Author("B");
        var f = Guid.NewGuid();
        var one = Guid.NewGuid();
        SyncEvent[] events =
        [
            a.FolderCreate(1, f, "/r/A"), a.Article(2, EventTypes.ArticleCreate, one, "N", "/r/A", "text"),
            a.ArticleDelete(5, one, "/r/A", f), b.ArticleDelete(7, one),
        ];

        foreach (var order in Orders(events.Length, [(0, 1), (1, 2), (1, 3)]))
        {
            using var node = await CreateNodeAsync([a, b]);
            await ApplyAndSnapshotAsync(node, order.Select(i => events[i]).ToArray());
            var told = string.Join(",", order);
            var row = await node.Fixture.ArticleRepo.GetByIdAsync(one, includeDeleted: true);
            row!.TrashFolderId.Should().Be(f, $"order {told}");
            row.LamportTs.Should().Be(7, $"order {told}");
        }
    }

    [Fact]
    public async Task AnOlderDeletionDoesNotPlaceAnArticleWrittenAfterIt()
    {
        var a = new Author("A");
        var b = new Author("B");
        var f = Guid.NewGuid();
        var one = Guid.NewGuid();
        using var node = await CreateNodeAsync([a, b]);

        await ApplyAndSnapshotAsync(node,
        [
            a.FolderCreate(1, f, "/r/A"), a.Article(2, EventTypes.ArticleCreate, one, "N", "/r/A", "text"), b.ArticleDelete(7, one),
            a.Article(6, EventTypes.ArticleUpdate, one, "N", "/r/A", "newer text"), a.ArticleDelete(5, one, "/r/A", f),
        ]);

        (await node.Fixture.ArticleRepo.GetByIdAsync(one, includeDeleted: true))!.TrashFolderId
            .Should().BeNull("where it was at the later deletion is not known: only who sees everything is shown it");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AnEventWithoutItsPath_IsDroppedQuietly(bool asNull)
    {
        var a = new Author("A");
        var f = Guid.NewGuid();
        var one = Guid.NewGuid();
        var made = a.FolderCreate(1, f, "/r/A");
        var written = a.Article(2, EventTypes.ArticleCreate, one, "N", "/r/A", "text");
        SyncEvent Without(long lamport, SyncEvent of, string field, Guid? article = null)
        {
            var payload = System.Text.Json.Nodes.JsonNode.Parse(of.Payload)!.AsObject();
            if (asNull) payload[field] = null;
            else payload.Remove(field);
            return a.Raw(lamport, of.EventType, payload, article);
        }
        var rename = a.FolderRename(3, f, "/r/A", "/r/B");
        SyncEvent[] broken =
        [
            Without(3, a.FolderCreate(3, Guid.NewGuid(), "/r/C"), "path"),
            Without(4, rename, "old_path"), Without(5, rename, "new_path"),
            Without(6, a.FolderDelete(6, f, "/r/A"), "path"),
            Without(7, a.Article(7, EventTypes.ArticleUpdate, one, "N2", "/r/A", "newer"), "tree_path", one),
            Without(8, a.Article(8, EventTypes.ArticleCreate, Guid.NewGuid(), "M", "/r/A", "other"), "tree_path", Guid.NewGuid()),
        ];
        using var node = await CreateNodeAsync([a]);
        var before = await ApplyAndSnapshotAsync(node, [made, written]);

        var after = await ApplyAndSnapshotAsync(node, broken);

        after.ApplyFailures.Should().BeEmpty();
        (NodeVisibleState.Diff(before, after) ?? "").Should().BeEmpty();
    }

    [Theory]
    [InlineData("/r/../x")]
    [InlineData("/")]
    [InlineData("")]
    public async Task AFolderDeletionOrRenameNamingNoFolderPath_WritesNothing(string path)
    {
        var a = new Author("a");
        var delete = a.FolderDelete(1, Guid.NewGuid(), path);
        var rename = a.FolderRename(2, Guid.NewGuid(), path, "/r/B");
        using var node = await CreateNodeAsync([a]);

        await ApplyAndSnapshotAsync(node, [delete, rename]);

        using var conn = node.Factory.CreateConnection();
        conn.Query<string>("SELECT path FROM tbl_folder WHERE path NOT LIKE '/.%' AND path <> '/'").Should().BeEmpty();
    }

    /// <summary>
    /// Folder operations made apart, replayed in every order the authors' own knowledge allows: the same folders and the
    /// same place for every article each time, and the place said here.
    /// </summary>
    [Theory]
    [InlineData("two_deletions_and_a_write_between")]
    [InlineData("a_second_deletion_leaves_the_folder_merged_with_the_deleted_one")]
    [InlineData("a_second_deletion_leaves_another_folder_that_came_to_the_path")]
    [InlineData("two_deletions_by_two_names_and_a_write_between")]
    [InlineData("a_late_write_of_a_deleted_folder_after_another_took_its_name")]
    [InlineData("a_late_rename_of_a_deleted_folder_leaves_the_one_that_has_its_name_now")]
    [InlineData("a_folder_made_apart_on_the_path_of_a_deleted_one")]
    [InlineData("a_deletion_of_a_folder_made_on_the_path_of_a_merged_one_takes_its_share")]
    [InlineData("a_deletion_of_a_folder_made_on_the_renamed_ones_former_path_takes_that_share")]
    [InlineData("both_shares_deleted_one_by_a_folder_made_on_its_path")]
    [InlineData("both_shares_deleted_one_by_a_folder_made_before_the_other_arrived")]
    [InlineData("a_folder_made_apart_on_the_path_of_a_deleted_one_with_a_subfolder")]
    [InlineData("merge_and_delete_of_the_renamed_folder")]
    [InlineData("merge_and_delete_of_the_other_folder")]
    [InlineData("merge_and_delete_older_than_the_rename")]
    [InlineData("merge_delete_and_writes_to_both_names")]
    [InlineData("rename_onto_a_name_the_other_folder_has_left_since")]
    [InlineData("merge_of_subfolders_and_delete_of_the_renamed_folder")]
    [InlineData("merge_of_subfolders_and_delete_of_the_other_folder")]
    [InlineData("merge_of_folders_made_apart_and_delete")]
    [InlineData("folder_delete_before_its_create")]
    [InlineData("folder_delete_before_its_create_and_a_write")]
    [InlineData("folder_renamed_while_another_deletes_it_with_a_trashed_article")]
    [InlineData("one_tag_spelled_differently")]
    [InlineData("one_tag_spelled_differently_renamed_and_deleted")]
    public async Task Every_order_of_folder_operations_gives_one_result(string name)
    {
        var (authors, events, after, places) = BuildFolderCase(name);
        NodeVisibleState? first = null;
        var firstOrder = "";
        foreach (var order in Orders(events.Length, after))
        {
            using var node = await CreateNodeAsync(authors);
            var state = await ApplyAndSnapshotAsync(node, order.Select(i => events[i]).ToArray());
            var told = string.Join(",", order);
            state.ApplyFailures.Should().BeEmpty($"order {told}");
            var (before, after2) = await node.Fixture.RebuildFoldersAsync();
            after2.Should().Be(before, $"order {told}: computing everything again changes nothing");
            foreach (var (article, path) in places)
                (await node.Fixture.ArticleRepo.GetByIdAsync(article, includeDeleted: true))!.TreePath
                    .Should().Be(path, $"order {told}");
            if (first == null)
                (first, firstOrder) = (state, told);
            else
                (NodeVisibleState.Diff(first, state) ?? "").Should().BeEmpty($"order {firstOrder} and order {told}");
        }
    }

    /// <summary>
    /// Two folders brought to one name stay two, and an allow stays on the one that had it, in either order of the
    /// renames: the first keeps the name, the second is shown as "Z (2)".
    /// </summary>
    [Fact]
    public async Task Rules_of_two_folders_renamed_to_one_name_are_the_same_in_both_orders()
    {
        var a = new Author("A");
        var b = new Author("B");
        var f = Guid.NewGuid();
        var g = Guid.NewGuid();
        SyncEvent[] made = [a.FolderCreate(1, f, "/r/A"), a.FolderCreate(2, g, "/r/C")];
        var first = a.FolderRename(5, f, "/r/A", "/r/Z");
        var second = b.FolderRename(6, g, "/r/C", "/r/Z");
        var seen = new List<string>();

        foreach (var order in new[] { new[] { first, second }, [second, first] })
        {
            using var node = await CreateNodeAsync([a, b]);
            await ApplyAndSnapshotAsync(node, made);
            using (var conn = node.Factory.CreateConnection())
                conn.Execute(
                    """
                    INSERT INTO tbl_role_folder_acl_entry (role_name, folder_id, effect, is_read_only, created_at)
                    VALUES ('user', @folder, 'allow', 0, '2026-01-01T00:00:00Z')
                    """, new { folder = f });
            await ApplyAndSnapshotAsync(node, order);
            using var read = node.Factory.CreateConnection();
            seen.Add(string.Join(";", read.Query<string>(
                """
                SELECT f.path || ' ' || r.effect || ' ' || r.is_read_only
                FROM tbl_role_folder_acl_entry r JOIN tbl_folder f ON f.id = r.folder_id ORDER BY 1
                """)));
        }

        seen[1].Should().Be(seen[0]);
        seen[0].Should().Be("/r/Z allow 0");
    }

    /// <summary>
    /// An edit newer than a deletion brings the article back, and the mark of the deletion goes in every order: also
    /// when the edit is what makes the article on this node, the create not having arrived.
    /// </summary>
    [Fact]
    public async Task An_edit_that_outlives_a_deletion_leaves_no_tombstone_in_any_order()
    {
        var a = new Author("A");
        var b = new Author("B");
        var id = Guid.NewGuid();
        SyncEvent[] events =
        [
            a.Article(1, EventTypes.ArticleCreate, id, "N", "/r", "v1"),
            a.ArticleDelete(5, id, "/r"),
            b.Article(7, EventTypes.ArticleUpdate, id, "N back", "/r", "v7"),
        ];

        foreach (var order in Orders(events.Length, []))
        {
            using var node = await CreateNodeAsync([a, b]);
            var state = await ApplyAndSnapshotAsync(node, order.Select(i => events[i]).ToArray());

            var told = string.Join(",", order);
            state.ApplyFailures.Should().BeEmpty(told);
            state.Tombstones.Should().BeEmpty(told);
            (await node.Fixture.ArticleRepo.GetByIdAsync(id, includeDeleted: true))!.Status.Should().Be("A", told);
        }
    }

    [Fact]
    public async Task A_break_while_the_tombstone_goes_leaves_the_revival_to_be_done_again()
    {
        var a = new Author("A");
        var b = new Author("B");
        var id = Guid.NewGuid();
        var back = b.Article(7, EventTypes.ArticleUpdate, id, "N back", "/r", "v7");
        using var node = await CreateNodeAsync([a, b]);
        await ApplyAndSnapshotAsync(node, [a.Article(1, EventTypes.ArticleCreate, id, "N", "/r", "v1"), a.ArticleDelete(5, id, "/r")]);
        void Sql(string sql)
        {
            using var conn = node.Factory.CreateConnection();
            conn.Execute(sql);
        }

        Sql("CREATE TRIGGER fail_tombstone BEFORE DELETE ON tbl_tombstone BEGIN SELECT RAISE(ABORT, 'injected'); END");
        var broken = await ApplyAndSnapshotAsync(node, [back]);

        broken.ApplyFailures.Should().ContainSingle();
        (await node.Fixture.ArticleRepo.GetByIdAsync(id, includeDeleted: true))!.Status.Should().Be("D",
            "the revival and the removal of the tombstone are one step");

        Sql("DROP TRIGGER fail_tombstone");
        var again = await ApplyAndSnapshotAsync(node, [back]);

        again.ApplyFailures.Should().BeEmpty();
        again.Tombstones.Should().BeEmpty();
        again.ConflictVersions.Should().ContainSingle("the redelivered edit is not filed as a losing one");
    }

    [Fact]
    public async Task A_write_of_a_purged_article_with_a_malformed_path_leaves_no_folder_and_no_tag()
    {
        var a = new Author("A");
        var id = Guid.NewGuid();
        using var node = await CreateNodeAsync([a]);

        var state = await ApplyAndSnapshotAsync(node,
        [
            a.HardDelete(5, "article", id.ToString()),
            a.Article(1, EventTypes.ArticleCreate, id, "N", "/r/../x", "v1", "left-over"),
        ]);

        state.Folders.Should().BeEmpty();
        state.Tags.Should().BeEmpty();
    }

    [Fact]
    public async Task A_merge_leaves_the_trash_row_of_a_deleted_folder_where_it_was()
    {
        var a = new Author("A");
        var closed = Guid.NewGuid();
        var again = Guid.NewGuid();
        var shared = Guid.NewGuid();
        var id = Guid.NewGuid();
        using var node = await CreateNodeAsync([a]);

        var state = await ApplyAndSnapshotAsync(node,
        [
            a.FolderCreate(1, closed, "/r/HR"), a.Article(2, EventTypes.ArticleCreate, id, "N", "/r/HR", "v1"),
            a.ArticleDelete(3, id, "/r/HR", closed), a.FolderDelete(4, closed, "/r/HR"),
            a.FolderCreate(5, again, "/r/HR"), a.FolderCreate(6, shared, "/r/Shared"),
            a.FolderRename(7, again, "/r/HR", "/r/Shared"),
        ]);

        state.ApplyFailures.Should().BeEmpty();
        (await node.Fixture.ArticleRepo.GetByIdAsync(id, includeDeleted: true))!.TreePath.Should().Be("/r/HR");
    }

    private static IEnumerable<int[]> Orders(int count, (int First, int Then)[] after, List<int>? taken = null)
    {
        taken ??= [];
        if (taken.Count == count)
        {
            yield return taken.ToArray();
            yield break;
        }
        for (var i = 0; i < count; i++)
        {
            if (taken.Contains(i) || after.Any(a => a.Then == i && !taken.Contains(a.First))) continue;
            taken.Add(i);
            foreach (var order in Orders(count, after, taken))
                yield return order;
            taken.RemoveAt(taken.Count - 1);
        }
    }

    private static (Author[] Authors, SyncEvent[] Events, (int, int)[] After, (Guid, string)[] Places) BuildFolderCase(string name)
    {
        var a = new Author("A");
        var b = new Author("B");
        var c = new Author("C");
        Author[] authors = [a, b, c];
        var f = Guid.NewGuid();
        var g = Guid.NewGuid();
        var one = Guid.NewGuid();
        var two = Guid.NewGuid();
        var three = Guid.NewGuid();
        var four = Guid.NewGuid();
        SyncEvent Write(Author who, long lamport, Guid id, string path) =>
            who.Article(lamport, EventTypes.ArticleCreate, id, "N", path, $"body {id}");
        SyncEvent Tagged(Author who, long lamport, Guid id, string tag) =>
            who.Article(lamport, EventTypes.ArticleCreate, id, "N", "/r", $"body {id}", tag);

        // Both folders and an article in each, known to everyone; then what was done apart.
        SyncEvent[] made = [a.FolderCreate(1, f, "/r/A"), a.FolderCreate(2, g, "/r/B"), Write(a, 3, one, "/r/A"), Write(a, 3, two, "/r/B")];
        // The first four are replayed in one order: what varies is what was done apart.
        (int, int)[] inTurn = [(0, 1), (1, 2), (2, 3)];
        var rename = a.FolderRename(5, f, "/r/A", "/r/B");

        var subOfF = Guid.NewGuid();
        var subOfG = Guid.NewGuid();
        SyncEvent[] nested =
        [
            a.FolderCreate(1, f, "/r/A"), a.FolderCreate(2, g, "/r/B"), a.FolderCreate(3, subOfF, "/r/A/Sub"),
            a.FolderCreate(4, subOfG, "/r/B/Sub"), Write(a, 4, one, "/r/A/Sub"), Write(a, 4, two, "/r/B/Sub"),
        ];
        (int, int)[] nestedInTurn = [(0, 1), (1, 2), (2, 3), (3, 4), (4, 5)];
        switch (name)
        {
            case "rename_onto_a_name_the_other_folder_has_left_since":
                return (authors,
                    [.. made, a.FolderRename(5, f, "/r/A", "/r/Z"), b.FolderRename(6, g, "/r/B", "/r/Z"), a.FolderRename(7, f, "/r/Z", "/r/W")],
                    // Two folders under one name stay two: the rename of one leaves the other.
                    [.. inTurn, (3, 4), (3, 5), (4, 6)], [(one, "/r/W"), (two, "/r/Z")]);
            case "merge_of_subfolders_and_delete_of_the_renamed_folder":
                return (authors, [.. nested, a.FolderRename(5, f, "/r/A", "/r/B"), b.FolderDelete(6, f, "/r/A")],
                    [.. nestedInTurn, (5, 6), (5, 7)], [(one, "/"), (two, "/r/B/Sub")]);
            case "merge_of_subfolders_and_delete_of_the_other_folder":
                return (authors, [.. nested, a.FolderRename(5, f, "/r/A", "/r/B"), b.FolderDelete(6, g, "/r/B")],
                    [.. nestedInTurn, (5, 6), (5, 7)], [(one, "/r/B/Sub"), (two, "/")]);
            case "a_second_deletion_leaves_the_folder_merged_with_the_deleted_one":
            case "a_second_deletion_leaves_another_folder_that_came_to_the_path":
            {
                // One folder deleted twice, by its new name and by its old one; another folder renamed to the new name.
                // With the merge, both devices that delete know of the first rename; without it, one deletes before.
                var d = new Author("D");
                var apartFromMerge = name == "a_second_deletion_leaves_another_folder_that_came_to_the_path";
                List<SyncEvent> events =
                [
                    a.FolderCreate(1, f, "/r/A"), b.FolderCreate(2, g, "/r/B"), Write(b, 3, two, "/r/B"),
                    a.FolderRename(5, f, "/r/A", "/r/Z"), b.FolderRename(6, g, "/r/B", "/r/Z"),
                    c.FolderDelete(7, f, "/r/Z"), d.FolderDelete(9, f, "/r/A"),
                ];
                List<(int, int)> deps = [(0, 1), (1, 2), (2, 4), (0, 3), (3, 5), (2, 6)];
                if (apartFromMerge)
                {
                    events.Add(a.FolderDelete(8, f, "/r/Z"));
                    deps.Add((3, 7));
                }
                return ([a, b, c, d], [.. events], [.. deps], [(two, "/r/Z")]);
            }
            case "two_deletions_by_two_names_and_a_write_between":
            {
                var d = new Author("D");
                return ([a, b, c, d],
                    [
                        a.FolderCreate(1, f, "/r/A"), a.FolderRename(3, f, "/r/A", "/r/Z"), c.FolderDelete(5, f, "/r/Z"),
                        Write(b, 8, one, "/r/Z"), d.FolderDelete(9, f, "/r/A"),
                    ],
                    // The write made a folder after the first deletion: it is another folder, and the later deletion of the
                    // one that was deleted leaves it.
                    [(0, 1), (1, 2), (2, 3), (0, 4)], [(one, "/r/Z")]);
            }
            case "a_late_write_of_a_deleted_folder_after_another_took_its_name":
                return (authors,
                    [
                        a.FolderCreate(1, f, "/r/A"), a.FolderCreate(2, g, "/r/B"), a.FolderDelete(5, f, "/r/A"),
                        a.FolderRename(7, g, "/r/B", "/r/A"), Write(b, 4, one, "/r/A"),
                    ],
                    [(0, 1), (1, 2), (2, 3), (1, 4)], [(one, "/")]);
            case "a_folder_made_apart_on_the_path_of_a_deleted_one":
                return (authors,
                    [a.FolderCreate(1, f, "/r/A"), Write(a, 2, one, "/r/A"), a.FolderDelete(5, f, "/r/A"), b.FolderCreate(6, g, "/r/A")],
                    [(0, 1), (1, 2)], [(one, "/")]);
            case "a_folder_made_apart_on_the_path_of_a_deleted_one_with_a_subfolder":
            {
                var below = Guid.NewGuid();
                var other = Guid.NewGuid();
                return (authors,
                    [
                        a.FolderCreate(1, f, "/r/A"), a.FolderCreate(2, below, "/r/A/Sub"), Write(a, 3, one, "/r/A/Sub"),
                        a.FolderDelete(5, below, "/r/A/Sub"), a.FolderDelete(6, f, "/r/A"),
                        b.FolderCreate(8, g, "/r/A"), b.FolderCreate(9, other, "/r/A/Sub"), Write(b, 10, two, "/r/A/Sub"),
                    ],
                    [(0, 1), (1, 2), (2, 3), (3, 4), (5, 6), (6, 7)], [(one, "/"), (two, "/r/A/Sub")]);
            }
            case "a_late_rename_of_a_deleted_folder_leaves_the_one_that_has_its_name_now":
                return (authors,
                    [
                        a.FolderCreate(1, f, "/r/A"), a.FolderDelete(5, f, "/r/A"), b.FolderCreate(6, g, "/r/A"),
                        Write(b, 7, one, "/r/A"), c.FolderRename(8, f, "/r/A", "/r/B"),
                    ],
                    [(0, 1), (1, 2), (2, 3), (0, 4)], [(one, "/r/A")]);
            case "a_deletion_of_a_folder_made_on_the_path_of_a_merged_one_takes_its_share":
            {
                // /r/Q is renamed to /r/R, which another has; a third device, not knowing, makes /r/R and deletes it.
                var third = Guid.NewGuid();
                return (authors,
                    [
                        a.FolderCreate(1, f, "/r/Q"), Write(a, 3, one, "/r/Q"), c.FolderCreate(2, g, "/r/R"),
                        b.FolderRename(6, f, "/r/Q", "/r/R"), a.FolderCreate(7, third, "/r/R"), a.FolderDelete(11, third, "/r/R"),
                    ],
                    [(0, 1), (0, 3), (1, 4), (4, 5)], [(one, "/r/R")]);
            }
            case "a_deletion_of_a_folder_made_on_the_renamed_ones_former_path_takes_that_share":
            {
                var third = Guid.NewGuid();
                return (authors,
                    [
                        a.FolderCreate(1, f, "/r/Q"), Write(a, 3, one, "/r/Q"), c.FolderCreate(2, g, "/r/R"),
                        Write(c, 4, two, "/r/R"), b.FolderCreate(5, third, "/r/Q"), a.FolderRename(6, f, "/r/Q", "/r/R"),
                        b.FolderDelete(11, third, "/r/Q"),
                    ],
                    // The deletion takes what was on /r/Q: the renamed folder's. The other keeps its own.
                    [(0, 1), (2, 3), (1, 5), (4, 6)], [(one, "/"), (two, "/r/R")]);
            }
            case "both_shares_deleted_one_by_a_folder_made_on_its_path":
            case "both_shares_deleted_one_by_a_folder_made_before_the_other_arrived":
            {
                var third = Guid.NewGuid();
                return (authors,
                    [
                        a.FolderCreate(1, f, "/r/Q"), Write(a, 3, one, "/r/Q"), c.FolderCreate(2, g, "/r/R"),
                        Write(c, 4, two, "/r/R"), b.FolderRename(6, f, "/r/Q", "/r/R"), a.FolderCreate(7, third, "/r/R"),
                        a.FolderDelete(11, third, "/r/R"), b.FolderDelete(12, f, "/r/R"),
                    ],
                    name == "both_shares_deleted_one_by_a_folder_made_on_its_path"
                        ? [(0, 1), (1, 2), (2, 3), (3, 4), (3, 5), (5, 6), (4, 7)]
                        : [(0, 1), (1, 4), (4, 5), (5, 2), (2, 3), (5, 6), (4, 7)],
                    [(one, "/"), (two, "/")]);
            }
            case "two_deletions_and_a_write_between":
                return (authors,
                    [a.FolderCreate(1, f, "/r/A"), Write(a, 2, one, "/r/A"), a.FolderDelete(5, f, "/r/A"), Write(c, 7, two, "/r/A"), b.FolderDelete(9, f, "/r/A")],
                    [(0, 1), (1, 2), (1, 3), (1, 4)], [(one, "/"), (two, "/r/A")]);
            case "merge_and_delete_of_the_renamed_folder":
                return (authors, [.. made, rename, b.FolderDelete(6, f, "/r/A")], [.. inTurn, .. Apart(4, 2)],
                    [(one, "/"), (two, "/r/B")]);
            case "merge_and_delete_of_the_other_folder":
                return (authors, [.. made, rename, b.FolderDelete(6, g, "/r/B")], [.. inTurn, .. Apart(4, 2)],
                    [(one, "/r/B"), (two, "/")]);
            case "merge_and_delete_older_than_the_rename":
                return (authors, [.. made, rename, b.FolderDelete(4, f, "/r/A")], [.. inTurn, .. Apart(4, 2)],
                    [(one, "/"), (two, "/r/B")]);
            case "merge_delete_and_writes_to_both_names":
                return (authors, [.. made, rename, b.FolderDelete(6, f, "/r/A"), Write(c, 4, three, "/r/A"), Write(c, 4, four, "/r/B")],
                    [.. inTurn, .. Apart(4, 4)], [(one, "/"), (two, "/r/B"), (three, "/"), (four, "/r/B")]);
            case "merge_of_folders_made_apart_and_delete":
                return (authors,
                    [a.FolderCreate(1, f, "/r/A"), b.FolderCreate(2, g, "/r/B"), rename, c.FolderDelete(6, f, "/r/A")],
                    [(0, 2), (0, 3)], []);
            case "folder_delete_before_its_create":
                return (authors, [a.FolderCreate(1, f, "/r/A"), a.FolderDelete(5, f, "/r/A")], [], []);
            case "folder_delete_before_its_create_and_a_write":
                return (authors, [a.FolderCreate(1, f, "/r/A"), a.FolderDelete(5, f, "/r/A"), Write(a, 2, one, "/r/A")], [],
                    [(one, "/")]);
            case "folder_renamed_while_another_deletes_it_with_a_trashed_article":
                return (authors,
                    [a.FolderCreate(1, f, "/r/A"), Write(a, 2, one, "/r/A"), a.ArticleDelete(3, one, "/r/A", f),
                     b.FolderRename(4, f, "/r/A", "/r/A2"), c.FolderDelete(5, f, "/r/A")],
                    [(0, 1), (1, 2), (0, 3), (0, 4)], [(one, "/r/A")]);
            case "one_tag_spelled_differently":
                return (authors, [Tagged(a, 1, one, "Todo"), Tagged(b, 1, two, "todo"), Tagged(c, 2, three, "TODO")], [], []);
            case "one_tag_spelled_differently_renamed_and_deleted":
                return (authors,
                    [Tagged(a, 1, one, "todo"), a.TagDelete(3, "todo"), Tagged(b, 4, two, "toDo"), Tagged(c, 2, three, "ToDo"),
                     b.TagRename(6, "todo", "Todo")],
                    [(0, 1)], []);
            default:
                throw new ArgumentOutOfRangeException(nameof(name), name, "Unknown case.");
        }

        // What was done apart comes after what everyone knew.
        static (int, int)[] Apart(int shared, int apart) =>
            (from first in Enumerable.Range(0, shared)
             from then in Enumerable.Range(shared, apart)
             select (first, then)).ToArray();
    }

    [Fact]
    public void All_scenario_names_are_unique_and_defined()
    {
        AllScenarioNames.Should().OnlyHaveUniqueItems();
        foreach (var name in AllScenarioNames)
        {
            var act = () => BuildNamedScenario(name);
            act.Should().NotThrow($"AllScenarioNames entry '{name}' must match a defined scenario");
        }
    }

    [Fact]
    public async Task Random_causal_orders_converge_without_permanent_failures()
    {
        var (authors, events, deps, labels) = BuildConvergingDag();
        var rng = new Random(RandomOrderSeed);

        var orders = new List<int[]>(RandomPermutationCount + 1)
        {
            // Canonical topological order as the reference baseline.
            Enumerable.Range(0, events.Length).ToArray()
        };
        for (var i = 0; i < RandomPermutationCount; i++)
            orders.Add(RandomTopologicalSort(events.Length, deps, rng));

        var referenceOrder = orders[0];
        var referenceState = await ReplayOrderAsync(authors, referenceOrder.Select(i => events[i]).ToArray());

        referenceState.HasPermanentFailure.Should().BeFalse(
            $"seed={RandomOrderSeed}, reference order [{FormatOrder(referenceOrder, labels)}] had permanent apply failure(s):\n" +
            string.Join("\n", referenceState.ApplyFailures));

        for (var p = 1; p < orders.Count; p++)
        {
            var order = orders[p];
            var state = await ReplayOrderAsync(authors, order.Select(i => events[i]).ToArray());

            var diff = NodeVisibleState.Diff(referenceState, state);
            var hasFailure = state.HasPermanentFailure;
            if (diff != null || hasFailure)
            {
                var sb = new StringBuilder();
                sb.AppendLine($"Divergence detected on permutation #{p} (seed={RandomOrderSeed}).");
                sb.AppendLine($"Reference order: [{FormatOrder(referenceOrder, labels)}]");
                sb.AppendLine($"Divergent order: [{FormatOrder(order, labels)}]");
                if (diff != null) sb.AppendLine(diff);
                if (hasFailure)
                {
                    sb.AppendLine("Permanent apply failures:");
                    foreach (var f in state.ApplyFailures) sb.AppendLine("  " + f);
                }
                Assert.Fail(sb.ToString());
            }
        }
    }

    [Fact]
    public async Task Implicit_folder_id_difference_is_not_treated_as_divergence()
    {
        var a = new Author("A");
        var b = new Author("B");
        using var nodeX = await CreateNodeAsync([a, b]);
        using var nodeY = await CreateNodeAsync([a, b]);

        var articleId = Guid.NewGuid();
        var artA = a.Article(1, EventTypes.ArticleCreate, articleId, "Note", "/Auto/Sub", "body-v1", "tag1");
        var artB = b.Article(2, EventTypes.ArticleUpdate, articleId, "Note v2", "/Auto/Sub", "body-v2", "tag1");

        // Pre-create /Auto with distinct local IDs on the two nodes to emulate EnsureExistsAsync.
        using (var cx = nodeX.Factory.CreateConnection())
        using (var cy = nodeY.Factory.CreateConnection())
        {
            var now = DateTime.UtcNow.ToString("o");
            cx.Execute(
                "INSERT INTO tbl_folder (id, path, name, parent_path, status, lamport_ts, source_node_id, created_at, updated_at) VALUES (@id, '/Auto', 'Auto', NULL, 'A', 0, @src, @now, @now)",
                new { id = Guid.NewGuid().ToString(), src = a.Id.ToString(), now });
            cy.Execute(
                "INSERT INTO tbl_folder (id, path, name, parent_path, status, lamport_ts, source_node_id, created_at, updated_at) VALUES (@id, '/Auto', 'Auto', NULL, 'A', 0, @src, @now, @now)",
                new { id = Guid.NewGuid().ToString(), src = b.Id.ToString(), now });
        }

        var stateX = await ApplyAndSnapshotAsync(nodeX, [artA, artB]);
        var stateY = await ApplyAndSnapshotAsync(nodeY, [artB, artA]);

        NodeVisibleState.Diff(stateX, stateY).Should().BeNull(
            "locally generated folder IDs must not cause a false divergence when paths and statuses match");
    }

    private static Scenario BuildNamedScenario(string name)
    {
        var a = new Author("A");
        var b = new Author("B");
        var inbox = Guid.NewGuid();
        var folderA = Guid.NewGuid();
        var folderC = Guid.NewGuid();
        var shared1 = Guid.NewGuid();
        var shared2 = Guid.NewGuid();
        var tmp = Guid.NewGuid();
        var art1 = Guid.NewGuid();
        var art2 = Guid.NewGuid();
        var media1 = Guid.NewGuid();

        switch (name)
        {
            case "folder_rename_vs_article_edit_old_path":
            {
                var rename = a.FolderRename(3, inbox, "/r/Inbox", "/r/Archive");
                var edit = b.Article(4, EventTypes.ArticleUpdate, art1, "N1 edited", "/r/Inbox", "body-edited");
                return new Scenario(
                    name,
                    [a, b],
                    [a.FolderCreate(1, inbox, "/r/Inbox"), a.Article(2, EventTypes.ArticleCreate, art1, "N1", "/r/Inbox", "body-init")],
                    [rename, edit],
                    [edit, rename]);
            }

            case "folder_rename_parent_vs_child":
            {
                var renameParent = a.FolderRename(3, folderA, "/r/A", "/r/A2");
                var renameChild = b.FolderRename(4, folderC, "/r/A/C", "/r/A/D");
                return new Scenario(
                    name,
                    [a, b],
                    [a.FolderCreate(1, folderA, "/r/A"), a.FolderCreate(2, folderC, "/r/A/C")],
                    [renameParent, renameChild],
                    [renameChild, renameParent]);
            }

            case "same_folder_path_created_on_two_nodes":
            {
                var createA = a.FolderCreate(1, shared1, "/r/Shared");
                var createB = b.FolderCreate(1, shared2, "/r/Shared");
                return new Scenario(
                    name,
                    [a, b],
                    [],
                    [createA, createB],
                    [createB, createA]);
            }

            case "tag_rename_vs_article_edit_old_tag":
            {
                var renameTag = b.TagRename(2, "todo", "tasks");
                var edit = a.Article(3, EventTypes.ArticleUpdate, art1, "N1 edited", "/r", "body-edited", "todo");
                return new Scenario(
                    name,
                    [a, b],
                    [a.Article(1, EventTypes.ArticleCreate, art1, "N1", "/r", "body-init", "todo")],
                    [renameTag, edit],
                    [edit, renameTag]);
            }

            case "hard_delete_vs_newer_article_edit":
            {
                var purge = b.HardDelete(2, "article", art1.ToString());
                var edit = a.Article(5, EventTypes.ArticleUpdate, art1, "N1 newer", "/r", "body-newer");
                return new Scenario(
                    name,
                    [a, b],
                    [a.Article(1, EventTypes.ArticleCreate, art1, "N1", "/r", "body-init")],
                    [purge, edit],
                    [edit, purge]);
            }

            case "hard_delete_before_article_create":
            {
                var create = a.Article(1, EventTypes.ArticleCreate, art1, "N1", "/r", "body-init");
                var purge = b.HardDelete(2, "article", art1.ToString());
                return new Scenario(
                    name,
                    [a, b],
                    [],
                    [create, purge],
                    [purge, create]);
            }

            case "media_of_hard_deleted_article":
            {
                // Matches EventLogger.LogMediaCreateAsync: evt.ArticleId is null, payload carries ArticleId.
                var purge = b.HardDelete(2, "article", art1.ToString());
                var media = a.Media(3, media1, art1);
                return new Scenario(
                    name,
                    [a, b],
                    [a.Article(1, EventTypes.ArticleCreate, art1, "N1", "/r", "body-init")],
                    [purge, media],
                    [media, purge]);
            }

            case "old_tag_delete_after_newer_state":
            {
                var deleteTag = b.TagDelete(2, "draft");
                var edit = a.Article(3, EventTypes.ArticleUpdate, art1, "N1 again", "/r", "body-again", "draft");
                return new Scenario(
                    name,
                    [a, b],
                    [a.Article(1, EventTypes.ArticleCreate, art1, "N1", "/r", "body-init", "draft")],
                    [deleteTag, edit],
                    [edit, deleteTag]);
            }

            case "old_folder_rename_after_newer_state":
            {
                // An older folder rename and a newer article create in the old path: the article is in the renamed
                // folder whichever arrives first.
                var rename = a.FolderRename(2, inbox, "/r/Inbox", "/r/Archive");
                var create = b.Article(5, EventTypes.ArticleCreate, art1, "N1", "/r/Inbox", "body-later");
                return new Scenario(
                    name,
                    [a, b],
                    [a.FolderCreate(1, inbox, "/r/Inbox")],
                    [rename, create],
                    [create, rename]);
            }

            case "old_folder_hard_delete_by_path":
            {
                var purgeFolder = b.HardDelete(2, "folder", "/r/Tmp");
                var createArticle = a.Article(5, EventTypes.ArticleCreate, art1, "N3", "/r/Tmp", "body-later");
                return new Scenario(
                    name,
                    [a, b],
                    [a.FolderCreate(1, tmp, "/r/Tmp")],
                    [purgeFolder, createArticle],
                    [createArticle, purgeFolder]);
            }

            case "article_delete_vs_concurrent_edit_trash_content":
            {
                // A delete that outranks an edit: the trash shows the edit, the newest text written before it.
                var delete = a.ArticleDelete(7, art1);
                var edit = b.Article(5, EventTypes.ArticleUpdate, art1, "N1 edited", "/r", "body-edited");
                return new Scenario(
                    name,
                    [a, b],
                    [a.Article(1, EventTypes.ArticleCreate, art1, "N1", "/r", "body-init")],
                    [delete, edit],
                    [edit, delete]);
            }

            case "article_edit_winning_over_delete_tombstone_and_conflict":
            {
                // An edit that outranks a delete: the article lives, without a tombstone, and the text it replaced is
                // kept under that text's own version.
                var delete = a.ArticleDelete(5, art1);
                var edit = b.Article(7, EventTypes.ArticleUpdate, art1, "N1 newer", "/r", "body-newer");
                return new Scenario(
                    name,
                    [a, b],
                    [a.Article(1, EventTypes.ArticleCreate, art1, "N1", "/r", "body-init")],
                    [delete, edit],
                    [edit, delete]);
            }

            case "tag_rename_vs_delete_vs_older_edit":
            {
                var rename = b.TagRename(4, "todo", "tasks");
                var delete = a.TagDelete(3, "todo");
                var edit = b.Article(2, EventTypes.ArticleUpdate, art1, "N1 edited", "/r", "body-edited", "todo");
                return new Scenario(
                    name,
                    [a, b],
                    [a.Article(1, EventTypes.ArticleCreate, art1, "N1", "/r", "body-init", "todo")],
                    [rename, delete, edit],
                    [edit, delete, rename]);
            }

            case "tag_merge_vs_merge_of_one_tag":
            {
                var intoY = a.TagMerge(5, "x", "y");
                var intoZ = b.TagMerge(4, "x", "z");
                return new Scenario(
                    name,
                    [a, b],
                    [a.Article(1, EventTypes.ArticleCreate, art1, "N1", "/r", "body-init", "x"),
                     a.Article(2, EventTypes.ArticleCreate, art2, "N2", "/r", "body-two", "y", "z")],
                    [intoY, intoZ],
                    [intoZ, intoY]);
            }

            case "tag_two_renames_of_one_tag":
            {
                var toOne = a.TagRename(3, "todo", "one");
                var toTwo = b.TagRename(4, "todo", "two");
                return new Scenario(
                    name,
                    [a, b],
                    [a.Article(1, EventTypes.ArticleCreate, art1, "N1", "/r", "body-init", "todo")],
                    [toOne, toTwo],
                    [toTwo, toOne]);
            }

            case "tag_case_only_renames":
            {
                var upper = a.TagRename(3, "todo", "TODO");
                var title = b.TagRename(4, "todo", "Todo");
                return new Scenario(
                    name,
                    [a, b],
                    [a.Article(1, EventTypes.ArticleCreate, art1, "N1", "/r", "body-init", "todo")],
                    [upper, title],
                    [title, upper]);
            }

            case "folder_delete_vs_older_write":
            case "folder_delete_vs_newer_write":
            {
                var delete = a.FolderDelete(5, inbox, "/r/Inbox");
                var write = b.Article(name.EndsWith("older_write") ? 4 : 7, EventTypes.ArticleCreate, art1, "N1", "/r/Inbox", "body");
                return new Scenario(name, [a, b], [a.FolderCreate(1, inbox, "/r/Inbox")], [delete, write], [write, delete]);
            }

            case "folder_delete_vs_rename":
            {
                var delete = a.FolderDelete(4, inbox, "/r/Inbox");
                var rename = b.FolderRename(6, inbox, "/r/Inbox", "/r/Archive");
                return new Scenario(name, [a, b],
                    [a.FolderCreate(1, inbox, "/r/Inbox"), a.Article(2, EventTypes.ArticleCreate, art1, "N1", "/r/Inbox", "body")],
                    [delete, rename], [rename, delete]);
            }

            case "folder_move_vs_rename_of_the_moved":
            {
                var move = a.FolderRename(5, folderC, "/r/C", "/r/A/C");
                var rename = b.FolderRename(4, folderC, "/r/C", "/r/D");
                return new Scenario(name, [a, b],
                    [a.FolderCreate(1, folderA, "/r/A"), a.FolderCreate(2, folderC, "/r/C"),
                     a.Article(3, EventTypes.ArticleCreate, art1, "N1", "/r/C", "body")],
                    [move, rename], [rename, move]);
            }

            case "folder_move_into_renamed_folder":
            {
                var rename = a.FolderRename(3, folderA, "/r/A", "/r/A2");
                var move = b.FolderRename(4, folderC, "/r/C", "/r/A/C");
                return new Scenario(name, [a, b],
                    [a.FolderCreate(1, folderA, "/r/A"), a.FolderCreate(2, folderC, "/r/C")],
                    [rename, move], [move, rename]);
            }

            case "folder_rename_onto_a_path_created_elsewhere":
            {
                var rename = a.FolderRename(4, inbox, "/r/Inbox", "/r/Archive");
                var create = b.FolderCreate(3, shared1, "/r/Archive");
                return new Scenario(name, [a, b],
                    [a.FolderCreate(1, inbox, "/r/Inbox"), a.Article(2, EventTypes.ArticleCreate, art1, "N1", "/r/Inbox", "body")],
                    [rename, create], [create, rename]);
            }

            case "two_folders_renamed_to_one_path":
            {
                var first = a.FolderRename(5, folderA, "/r/A", "/r/Z");
                var second = b.FolderRename(6, folderC, "/r/C", "/r/Z");
                return new Scenario(name, [a, b],
                    [a.FolderCreate(1, folderA, "/r/A"), a.FolderCreate(2, folderC, "/r/C"),
                     a.Article(3, EventTypes.ArticleCreate, art1, "N1", "/r/A", "body"),
                     a.Article(4, EventTypes.ArticleCreate, art2, "N2", "/r/C", "body-two")],
                    [first, second], [second, first]);
            }

            case "folder_two_renames_then_old_write":
            {
                var first = a.FolderRename(2, inbox, "/r/Inbox", "/r/Middle");
                var second = a.FolderRename(3, inbox, "/r/Middle", "/r/Last");
                var write = b.Article(9, EventTypes.ArticleCreate, art1, "N1", "/r/Inbox", "body");
                return new Scenario(name, [a, b], [a.FolderCreate(1, inbox, "/r/Inbox")],
                    [first, second, write], [write, first, second]);
            }

            case "folder_delete_of_a_tree_vs_write_below":
            {
                // The cascade of one deletion, as it is logged: the folders below first.
                var deepest = a.FolderDelete(6, folderC, "/r/A/C");
                var top = a.FolderDelete(7, folderA, "/r/A");
                var write = b.Article(9, EventTypes.ArticleCreate, art1, "N1", "/r/A/C", "body");
                return new Scenario(name, [a, b],
                    [a.FolderCreate(1, folderA, "/r/A"), a.FolderCreate(2, folderC, "/r/A/C")],
                    [deepest, top, write], [write, deepest, top]);
            }

            case "folder_rename_vs_new_subfolder":
            {
                var rename = a.FolderRename(5, folderA, "/r/A", "/r/B");
                var create = b.FolderCreate(8, folderC, "/r/A/New");
                return new Scenario(name, [a, b], [a.FolderCreate(1, folderA, "/r/A")], [rename, create], [create, rename]);
            }

            case "trashed_article_of_a_deleted_folder_vs_late_edit":
            {
                var delete = a.ArticleDelete(5, art1, "/r/Inbox", inbox);
                var folderGone = a.FolderDelete(6, inbox, "/r/Inbox");
                var edit = b.Article(4, EventTypes.ArticleUpdate, art1, "N1 edited", "/r/Inbox", "body-edited");
                return new Scenario(name, [a, b],
                    [a.FolderCreate(1, inbox, "/r/Inbox"), a.Article(2, EventTypes.ArticleCreate, art1, "N1", "/r/Inbox", "body")],
                    [delete, folderGone, edit], [edit, delete, folderGone]);
            }

            case "trashed_article_vs_late_edit_after_a_new_folder_of_the_name":
            {
                var delete = a.ArticleDelete(5, art1, "/r/Inbox", inbox);
                var folderGone = a.FolderDelete(6, inbox, "/r/Inbox");
                var again = a.FolderCreate(7, folderC, "/r/Inbox");
                var away = a.FolderRename(8, folderC, "/r/Inbox", "/r/Public");
                var edit = b.Article(4, EventTypes.ArticleUpdate, art1, "N1 edited", "/r/Inbox", "body-edited");
                return new Scenario(name, [a, b],
                    [a.FolderCreate(1, inbox, "/r/Inbox"), a.Article(2, EventTypes.ArticleCreate, art1, "N1", "/r/Inbox", "body")],
                    [delete, folderGone, again, away, edit], [edit, delete, folderGone, again, away]);
            }

            case "article_delete_vs_folder_delete":
            {
                var delete = a.ArticleDelete(5, art1, "/r/Inbox", inbox);
                var folderGone = b.FolderDelete(6, inbox, "/r/Inbox");
                return new Scenario(name, [a, b],
                    [a.FolderCreate(1, inbox, "/r/Inbox"), a.Article(2, EventTypes.ArticleCreate, art1, "N1", "/r/Inbox", "body")],
                    [folderGone, delete], [delete, folderGone]);
            }

            case "trashed_article_moved_by_an_edit_the_deletion_outranks":
            {
                var delete = a.ArticleDelete(5, art1, "/r/Inbox", inbox);
                var edit = b.Article(4, EventTypes.ArticleUpdate, art1, "N1 moved", "/r/Other", "body-moved");
                return new Scenario(name, [a, b],
                    [a.FolderCreate(1, inbox, "/r/Inbox"), a.FolderCreate(1, folderA, "/r/Other"),
                     a.Article(2, EventTypes.ArticleCreate, art1, "N1", "/r/Inbox", "body")],
                    [delete, edit], [edit, delete]);
            }

            case "old_write_vs_new_folder_renamed_after_a_deletion":
            {
                var write = b.Article(4, EventTypes.ArticleCreate, art1, "N1", "/r/Inbox", "body");
                var folderGone = a.FolderDelete(6, inbox, "/r/Inbox");
                var again = a.FolderCreate(7, folderC, "/r/Inbox");
                var away = a.FolderRename(8, folderC, "/r/Inbox", "/r/Public");
                return new Scenario(name, [a, b], [a.FolderCreate(1, inbox, "/r/Inbox")],
                    [write, folderGone, again, away], [folderGone, again, away, write]);
            }

            default:
                throw new ArgumentOutOfRangeException(nameof(name), name, "Unknown scenario name.");
        }
    }

    private static (Author[] Authors, SyncEvent[] Events, int[][] Deps, string[] Labels) BuildConvergingDag()
    {
        // Deterministic IDs so same-Lamport tiebreaks are reproducible across runs.
        var a = new Author("A", Guid.Parse("00000000-0000-4000-8000-000000000001"));
        var b = new Author("B", Guid.Parse("00000000-0000-4000-8000-000000000002"));
        var c = new Author("C", Guid.Parse("00000000-0000-4000-8000-000000000003"));

        var fWork = Guid.NewGuid();
        var fNotes = Guid.NewGuid();
        var fPersonal = Guid.NewGuid();
        var fScratch = Guid.NewGuid();
        var fTemp = Guid.NewGuid();

        var a1 = Guid.NewGuid();
        var a2 = Guid.NewGuid();
        var a3 = Guid.NewGuid();
        var a4 = Guid.NewGuid();
        var a5 = Guid.NewGuid();
        var a6 = Guid.NewGuid();
        var a7 = Guid.NewGuid();

        var m1 = Guid.NewGuid();
        var m2 = Guid.NewGuid();
        var m3 = Guid.NewGuid();

        var items = new List<(string Label, SyncEvent Event, int[] Deps)>();
        int Add(string label, SyncEvent evt, params int[] deps)
        {
            var idx = items.Count;
            items.Add((label, evt, deps));
            return idx;
        }

        // Independent folder trees.
        var iWork = Add("folder:/Work", a.FolderCreate(1, fWork, "/Work"));
        var iNotes = Add("folder:/Work/Notes", a.FolderCreate(2, fNotes, "/Work/Notes"), iWork);
        var iPersonal = Add("folder:/Personal", b.FolderCreate(1, fPersonal, "/Personal"));
        var iScratch = Add("folder:/Scratch", c.FolderCreate(1, fScratch, "/Scratch"));
        var iTemp = Add("folder:/Temp", b.FolderCreate(1, fTemp, "/Temp"));

        // Scratch folder deleted strictly after creation (no articles ever placed there).
        Add("folder_del:/Scratch", c.FolderDelete(5, fScratch, "/Scratch"), iScratch);

        // Temp folder renamed to Archive strictly after creation (no articles use /Temp).
        Add("folder_ren:/Temp->/Archive", b.FolderRename(8, fTemp, "/Temp", "/Archive"), iTemp);

        // Article a1: concurrent same-Lamport updates resolved deterministically by NodeId, then moved.
        var iA1 = Add("art_create:a1", a.Article(3, EventTypes.ArticleCreate, a1, "A1", "/Work", "a1-v1", "alpha", "beta"), iWork);
        var iA1B = Add("art_upd:a1@B6", b.Article(6, EventTypes.ArticleUpdate, a1, "A1 from B", "/Work", "a1-b6", "alpha", "beta"), iA1);
        var iA1A = Add("art_upd:a1@A6", a.Article(6, EventTypes.ArticleUpdate, a1, "A1 from A", "/Work", "a1-a6", "alpha", "beta"), iA1);
        Add("art_upd:a1@C9", c.Article(9, EventTypes.ArticleUpdate, a1, "A1 moved", "/Work/Notes", "a1-c9", "alpha", "beta"), iA1A, iA1B, iNotes);

        // Article a2: concurrent same-Lamport deletes resolved deterministically by NodeId.
        var iA2 = Add("art_create:a2", b.Article(3, EventTypes.ArticleCreate, a2, "A2", "/Personal", "a2-v1", "gamma"), iPersonal);
        Add("art_del:a2@A7", a.ArticleDelete(7, a2, "/Personal"), iA2);
        Add("art_del:a2@B7", b.ArticleDelete(7, a2, "/Personal"), iA2);

        // Article a3: edited, then hard-deleted causally after all its edits and attachments.
        var iA3 = Add("art_create:a3", c.Article(4, EventTypes.ArticleCreate, a3, "A3", "/Work/Notes", "a3-v1", "alpha"), iNotes);
        var iA3U = Add("art_upd:a3@A10", a.Article(10, EventTypes.ArticleUpdate, a3, "A3 upd", "/Work/Notes", "a3-a10", "alpha"), iA3);
        Add("hard_del:a3@B12", b.HardDelete(12, "article", a3.ToString()), iA3U);

        // Article a4: created, updated, soft-deleted, with an orphan media linked after both exist.
        var iA4 = Add("art_create:a4", a.Article(4, EventTypes.ArticleCreate, a4, "A4", "/Personal", "a4-v1", "delta"), iPersonal);
        var iA4U = Add("art_upd:a4@C8", c.Article(8, EventTypes.ArticleUpdate, a4, "A4 upd", "/Personal", "a4-c8", "delta"), iA4);
        Add("art_del:a4@B11", b.ArticleDelete(11, a4, "/Personal"), iA4U);

        // Media lifecycle: create -> delete on a1, orphan create -> link to a4, create on a2.
        var iM1 = Add("media_create:m1", a.Media(5, m1, a1), iA1);
        Add("media_del:m1", b.MediaDelete(10, m1), iM1);
        var iM2 = Add("media_create:m2", c.Media(5, m2, null));
        Add("media_link:m2->a4", c.MediaLink(6, m2, a4), iM2, iA4);
        Add("media_create:m3", b.Media(5, m3, a2), iA2);

        // Dedicated tag renamed after creation with no concurrent edit re-introducing the old tag.
        var iA5 = Add("art_create:a5", a.Article(4, EventTypes.ArticleCreate, a5, "A5", "/Work", "a5-v1", "solo"), iWork);
        Add("tag_ren:solo->renamed_solo", b.TagRename(7, "solo", "renamed_solo"), iA5);

        // Tags renamed, merged and deleted by people who had not seen each other, with edits that still carry the old names.
        var iA6 = Add("art_create:a6", a.Article(4, EventTypes.ArticleCreate, a6, "A6", "/Work", "a6-v1", "red", "green", "blue"), iWork);
        var iRed = Add("tag_ren:red->crimson@B7", b.TagRename(7, "red", "crimson"), iA6);
        Add("tag_ren:red->scarlet@C8", c.TagRename(8, "red", "scarlet"), iA6);
        Add("tag_merge:crimson->wine@A9", a.TagMerge(9, "crimson", "wine"), iRed);
        Add("tag_del:green@B8", b.TagDelete(8, "green"), iA6);
        Add("tag_merge:green->blue@C7", c.TagMerge(7, "green", "blue"), iA6);
        Add("art_upd:a6@C6", c.Article(6, EventTypes.ArticleUpdate, a6, "A6 upd", "/Work", "a6-c6", "red", "green"), iA6);
        Add("art_create:a7", c.Article(5, EventTypes.ArticleCreate, a7, "A7", "/Personal", "a7-v1", "red", "green"), iPersonal);

        // Folders renamed, moved, merged and deleted while others write into them.
        var fPlans = Guid.NewGuid();
        var fOld = Guid.NewGuid();
        var fBin = Guid.NewGuid();
        var fDup1 = Guid.NewGuid();
        var fDup2 = Guid.NewGuid();
        var a8 = Guid.NewGuid();
        var a9 = Guid.NewGuid();
        var a10 = Guid.NewGuid();
        var a11 = Guid.NewGuid();
        var iPlans = Add("folder:/Plans", a.FolderCreate(1, fPlans, "/Plans"));
        var iOld = Add("folder:/Plans/Old", a.FolderCreate(2, fOld, "/Plans/Old"), iPlans);
        var iA8 = Add("art_create:a8", a.Article(3, EventTypes.ArticleCreate, a8, "A8", "/Plans/Old", "a8-v1", "red"), iOld);
        var iRen = Add("folder_ren:/Plans->/Roadmap@A5", a.FolderRename(5, fPlans, "/Plans", "/Roadmap"), iA8);
        Add("folder_ren:/Plans/Old->/Plans/Done@B7", b.FolderRename(7, fOld, "/Plans/Old", "/Plans/Done"), iA8);
        Add("art_upd:a8@C9", c.Article(9, EventTypes.ArticleUpdate, a8, "A8 upd", "/Plans/Old", "a8-c9", "red"), iA8);
        Add("art_create:a9", c.Article(6, EventTypes.ArticleCreate, a9, "A9", "/Plans", "a9-v1"), iPlans);
        Add("folder_ren:/Roadmap->/Road@A11", a.FolderRename(11, fPlans, "/Roadmap", "/Road"), iRen);
        var iBin = Add("folder:/Bin", b.FolderCreate(2, fBin, "/Bin"));
        Add("folder_del:/Bin@B9", b.FolderDelete(9, fBin, "/Bin"), iBin);
        Add("art_create:a10@C8", c.Article(8, EventTypes.ArticleCreate, a10, "A10", "/Bin", "a10-v1"), iBin);
        Add("art_create:a11@C12", c.Article(12, EventTypes.ArticleCreate, a11, "A11", "/Bin", "a11-v1"), iBin);
        Add("folder:/Same@A4", a.FolderCreate(4, fDup1, "/Same"));
        Add("folder:/Same@B5", b.FolderCreate(5, fDup2, "/Same"));

        // Deletions against edits made without seeing them: edits the deletion outranks, and one that outranks it.
        var a12 = Guid.NewGuid();
        var iA12 = Add("art_create:a12", a.Article(3, EventTypes.ArticleCreate, a12, "A12", "/Work", "a12-v1", "red"), iWork);
        Add("art_del:a12@A9", a.ArticleDelete(9, a12, "/Work"), iA12);
        Add("art_upd:a12@B5", b.Article(5, EventTypes.ArticleUpdate, a12, "A12 from B", "/Work", "a12-b5", "blue"), iA12);
        Add("art_upd:a12@C7", c.Article(7, EventTypes.ArticleUpdate, a12, "A12 from C", "/Personal", "a12-c7", "green"), iA12, iPersonal);
        var a13 = Guid.NewGuid();
        var iA13 = Add("art_create:a13", a.Article(3, EventTypes.ArticleCreate, a13, "A13", "/Work", "a13-v1"), iWork);
        Add("art_del:a13@A5", a.ArticleDelete(5, a13, "/Work"), iA13);
        Add("art_upd:a13@B8", b.Article(8, EventTypes.ArticleUpdate, a13, "A13 back", "/Work", "a13-b8"), iA13);

        // Two folders brought to one name and one of them deleted by someone who had not seen it; and a folder deleted
        // twice with a write between.
        var fLeft = Guid.NewGuid();
        var fRight = Guid.NewGuid();
        var fTwice = Guid.NewGuid();
        var iLeft = Add("folder:/Left", a.FolderCreate(2, fLeft, "/Left"));
        var iRight = Add("folder:/Right", a.FolderCreate(3, fRight, "/Right"));
        var iA14 = Add("art_create:a14", a.Article(4, EventTypes.ArticleCreate, Guid.NewGuid(), "A14", "/Left", "a14-v1"), iLeft);
        var iA15 = Add("art_create:a15", a.Article(4, EventTypes.ArticleCreate, Guid.NewGuid(), "A15", "/Right", "a15-v1"), iRight);
        Add("folder_ren:/Left->/Right@A7", a.FolderRename(7, fLeft, "/Left", "/Right"), iA14, iA15);
        Add("folder_del:/Left@B8", b.FolderDelete(8, fLeft, "/Left"), iA14, iA15);
        var iTwice = Add("folder:/Twice", a.FolderCreate(2, fTwice, "/Twice"));
        Add("folder_del:/Twice@A5", a.FolderDelete(5, fTwice, "/Twice"), iTwice);
        Add("art_create:a16@C7", c.Article(7, EventTypes.ArticleCreate, Guid.NewGuid(), "A16", "/Twice", "a16-v1"), iTwice);
        Add("folder_del:/Twice@B9", b.FolderDelete(9, fTwice, "/Twice"), iTwice);

        return (
            [a, b, c],
            items.Select(x => x.Event).ToArray(),
            items.Select(x => x.Deps).ToArray(),
            items.Select(x => x.Label).ToArray());
    }

    private static int[] RandomTopologicalSort(int count, int[][] deps, Random rng)
    {
        var indegree = new int[count];
        var dependents = Enumerable.Range(0, count).Select(_ => new List<int>()).ToArray();
        for (var i = 0; i < count; i++)
        {
            indegree[i] = deps[i].Length;
            foreach (var d in deps[i])
                dependents[d].Add(i);
        }

        var frontier = new List<int>();
        for (var i = 0; i < count; i++)
        {
            if (indegree[i] == 0)
                frontier.Add(i);
        }

        var result = new int[count];
        var pos = 0;
        while (frontier.Count > 0)
        {
            var pick = rng.Next(frontier.Count);
            var current = frontier[pick];
            frontier[pick] = frontier[^1];
            frontier.RemoveAt(frontier.Count - 1);

            result[pos++] = current;
            foreach (var next in dependents[current])
            {
                if (--indegree[next] == 0)
                    frontier.Add(next);
            }
        }

        pos.Should().Be(count, "the causal DAG must be acyclic");
        return result;
    }

    private static string FormatOrder(int[] order, string[] labels) =>
        string.Join(", ", order.Select(i => labels[i]));

    private static async Task<TwoOrderResult> RunTwoOrdersAsync(Scenario scenario)
    {
        using var nodeX = await CreateNodeAsync(scenario.Authors);
        using var nodeY = await CreateNodeAsync(scenario.Authors);

        var seqX = scenario.Common.Concat(scenario.OrderX).ToArray();
        var seqY = scenario.Common.Concat(scenario.OrderY).ToArray();

        var stateX = await ApplyAndSnapshotAsync(nodeX, seqX);
        var stateY = await ApplyAndSnapshotAsync(nodeY, seqY);

        return new TwoOrderResult(scenario.Name, stateX, stateY);
    }

    private static async Task<NodeVisibleState> ReplayOrderAsync(Author[] authors, SyncEvent[] events)
    {
        using var node = await CreateNodeAsync(authors);
        return await ApplyAndSnapshotAsync(node, events);
    }

    private static async Task<NodeHost> CreateNodeAsync(Author[] authors)
    {
        var fixture = new ConcreteFixture();
        await fixture.InitializeAsync();

        var self = new Author("Self");
        await fixture.NodeRepo.CreateAsync(new NodeIdentity
        {
            NodeId = self.Id,
            DisplayName = self.Name,
            Ed25519PublicKey = self.Keys.Pub,
            Ed25519PrivateKey = self.Keys.Priv,
            Ed25519PrivateKeyV = 0,
            CanGenerateEmbeddings = false,
            CreatedAt = DateTime.UtcNow,
            InitialSyncCompleted = true,
            DekEpoch = 1,
        });

        var now = DateTime.UtcNow;
        foreach (var author in authors)
        {
            await fixture.WhitelistRepo.CreateAsync(new WhitelistEntry
            {
                NodeId = author.Id,
                DisplayName = author.Name,
                Ed25519PublicKey = author.Keys.Pub,
                Status = "A",
                IsSuperadmin = true,
                CreatedAt = now,
                UpdatedAt = now,
            });
        }

        return new NodeHost(fixture);
    }

    private static async Task<NodeVisibleState> ApplyAndSnapshotAsync(NodeHost node, SyncEvent[] events)
    {
        var failures = new List<ApplyFailureRecord>();
        foreach (var evt in events)
        {
            var copy = JsonSerializer.Deserialize<SyncEvent>(JsonSerializer.Serialize(evt))!;
            try
            {
                await node.Fixture.EventApplier.ApplyAsync(copy);
            }
            catch (Exception ex)
            {
                var kind = SyncFailureClassifier.Classify(ex);
                failures.Add(new ApplyFailureRecord(evt.EventId, evt.EventType, kind, ex.GetType().Name, ex.Message));
            }
        }

        return NodeVisibleState.Capture(node.Fixture, failures);
    }

    private sealed class NodeHost(ConcreteFixture fixture) : IDisposable
    {
        public ConcreteFixture Fixture { get; } = fixture;
        public IDbConnectionFactory Factory => Fixture.Factory;
        public void Dispose() => Fixture.DisposeAsync().GetAwaiter().GetResult();
    }

    private sealed class ConcreteFixture : SyncTestFixture { }

    private sealed record Scenario(
        string Name,
        Author[] Authors,
        SyncEvent[] Common,
        SyncEvent[] OrderX,
        SyncEvent[] OrderY);

    private sealed record ApplyFailureRecord(
        Guid EventId,
        string EventType,
        SyncFailureKind Kind,
        string ExceptionType,
        string Message)
    {
        public override string ToString() => $"{EventType} ({EventId}) [{Kind}] {ExceptionType}: {Message}";
    }

    private sealed record TwoOrderResult(string ScenarioName, NodeVisibleState StateX, NodeVisibleState StateY)
    {
        public string? StateDiff { get; } = NodeVisibleState.Diff(StateX, StateY);
        public bool HasPermanentFailure => StateX.HasPermanentFailure || StateY.HasPermanentFailure;
        public bool Diverged => StateDiff != null || HasPermanentFailure;

        public string DescribeDiff()
        {
            var sb = new StringBuilder();
            sb.AppendLine($"Scenario '{ScenarioName}' diverged:");
            if (StateDiff != null) sb.AppendLine(StateDiff);
            if (StateX.HasPermanentFailure)
                sb.AppendLine("Node X permanent failures:\n  " + string.Join("\n  ", StateX.ApplyFailures.Where(f => f.Kind == SyncFailureKind.Permanent)));
            if (StateY.HasPermanentFailure)
                sb.AppendLine("Node Y permanent failures:\n  " + string.Join("\n  ", StateY.ApplyFailures.Where(f => f.Kind == SyncFailureKind.Permanent)));
            return sb.ToString();
        }
    }

    private static readonly string[] DeniedFolders =
    [
        "/r/A", "/r/B", "/r/Z", "/r/HR", "/r/Inbox", "/r/Public", "/r/Other", "/r/Inbox/Sub", "/Work", "/Personal", "/Bin",
        "/Plans", "/Road", "/Right", "/Twice",
    ];

    private sealed class NodeVisibleState
    {
        public required string[] Folders { get; init; }
        public required string[] Articles { get; init; }
        public required string[] Tags { get; init; }
        public required string[] ArticleTags { get; init; }
        public required string[] Media { get; init; }
        public required string[] HardDeleteAudit { get; init; }
        public required string[] Tombstones { get; init; }
        public required string[] ConflictVersions { get; init; }
        public required string[] Quarantine { get; init; }

        /// <summary>For each folder denied to a person, the articles (deleted ones too) that person is shown.</summary>
        public required string[] Seen { get; init; }
        public required ApplyFailureRecord[] ApplyFailures { get; init; }

        public bool HasPermanentFailure => ApplyFailures.Any(f => f.Kind == SyncFailureKind.Permanent);

        private sealed class ConflictVersionRow
        {
            public string ArticleId { get; set; } = "";
            public string SourceNodeId { get; set; } = "";
            public long LamportTs { get; set; }
            public byte[] Ciphertext { get; set; } = [];
            public string? MetadataJson { get; set; }
        }

        public static NodeVisibleState Capture(SyncTestFixture fixture, List<ApplyFailureRecord> failures)
        {
            using var conn = fixture.Factory.CreateConnection();

            var folders = conn.Query<(string Path, string? ParentPath, string Status, long IsOrphan)>(@"
                SELECT f.path AS Path,
                       f.parent_path AS ParentPath,
                       f.status AS Status,
                       CASE WHEN f.status = 'A' AND f.parent_path IS NOT NULL
                                 AND NOT EXISTS (SELECT 1 FROM tbl_folder p WHERE p.status = 'A' AND p.path = f.parent_path)
                            THEN 1 ELSE 0 END AS IsOrphan
                FROM tbl_folder f
                ORDER BY f.path, f.status, COALESCE(f.parent_path, '')")
                .Select(r => $"{r.Path} status={r.Status} parent={r.ParentPath ?? "<root>"}{(r.IsOrphan == 1 ? " ORPHAN" : "")}")
                .Distinct(StringComparer.Ordinal)
                .OrderBy(s => s, StringComparer.Ordinal)
                .ToArray();

            var articles = conn.Query<(string Id, string Title, string TreePath, string FolderPath, string Status, string TrashFolder, long Protected, string BodyHash, long HasBlob)>(@"
                SELECT a.id AS Id,
                       a.title AS Title,
                       a.tree_path AS TreePath,
                       COALESCE(f.path, '<none>') AS FolderPath,
                       a.status AS Status,
                       CASE WHEN a.trash_folder_id IS NULL THEN '<none>' ELSE
                            COALESCE((SELECT t.path || ' ' || t.status FROM tbl_folder t WHERE t.id = a.trash_folder_id), '<unknown>') END AS TrashFolder,
                       a.protected AS Protected,
                       COALESCE(b.ciphertext_hash, '<none>') AS BodyHash,
                       CASE WHEN b.ciphertext_hash IS NOT NULL
                                 AND EXISTS (SELECT 1 FROM tbl_blob bl WHERE bl.hash = b.ciphertext_hash)
                            THEN 1 ELSE 0 END AS HasBlob
                FROM tbl_article a
                LEFT JOIN tbl_folder f ON f.id = a.folder_id
                LEFT JOIN tbl_article_body b ON b.article_id = a.id
                ORDER BY a.id")
                .Select(r => $"{r.Id} '{r.Title}' status={r.Status} tree={r.TreePath} folder={r.FolderPath} trash={r.TrashFolder} protected={r.Protected} body={r.BodyHash} blob={r.HasBlob}")
                .ToArray();

            var tags = conn.Query<string>("SELECT name FROM tbl_concept_tag ORDER BY name").ToArray();

            var articleTags = conn.Query<(string ArticleId, string TagName)>(@"
                SELECT x.article_id AS ArticleId, t.name AS TagName
                FROM tbl_article_concept_tag x
                JOIN tbl_concept_tag t ON t.id = x.concept_tag_id
                ORDER BY x.article_id, t.name")
                .Select(r => $"{r.ArticleId}:{r.TagName}")
                .ToArray();

            var media = conn.Query<(string Id, string? ArticleId, string FileName, string ContentType, long FileSize, string Kind, string Status, string? Sha)>(@"
                SELECT id AS Id, article_id AS ArticleId, file_name AS FileName, content_type AS ContentType,
                       file_size AS FileSize, kind AS Kind, status AS Status, ciphertext_sha256 AS Sha
                FROM tbl_media
                ORDER BY id")
                .Select(r => $"{r.Id} article={r.ArticleId ?? "<orphan>"} name='{r.FileName}' type={r.ContentType} size={r.FileSize} kind={r.Kind} status={r.Status} sha={r.Sha ?? "<none>"}")
                .ToArray();

            var audit = conn.Query<(string EntityType, string EntityIdentifier, long LamportTs)>(@"
                SELECT DISTINCT entity_type AS EntityType, entity_identifier AS EntityIdentifier, lamport_ts AS LamportTs
                FROM tbl_hard_delete_audit
                ORDER BY entity_type, entity_identifier, lamport_ts")
                .Select(r => $"{r.EntityType}:{r.EntityIdentifier}@L{r.LamportTs}")
                .ToArray();

            var tombstones = conn.Query<Tombstone>(@"
                SELECT article_id AS ArticleId, created_at AS CreatedAt, expires_at AS ExpiresAt,
                       lamport_ts AS LamportTs, source_node_id AS SourceNodeId
                FROM tbl_tombstone")
                .Select(t => $"{t.ArticleId}@L{t.LamportTs}:{t.SourceNodeId?.ToString() ?? "<none>"}")
                .OrderBy(s => s, StringComparer.Ordinal)
                .ToArray();

            var conflictVersions = conn.Query<ConflictVersionRow>(@"
                SELECT article_id AS ArticleId, source_node_id AS SourceNodeId, lamport_ts AS LamportTs,
                       ciphertext AS Ciphertext, metadata_json AS MetadataJson
                FROM tbl_conflict_version")
                .Select(r => $"{r.ArticleId}@L{r.LamportTs}:{r.SourceNodeId} body={Convert.ToHexStringLower(SHA256.HashData(r.Ciphertext))} meta={r.MetadataJson ?? "<none>"}")
                .OrderBy(s => s, StringComparer.Ordinal)
                .ToArray();

            // Direct EventApplier.ApplyAsync calls do not populate tbl_sync_quarantine (that table is
            // written by SyncClient / SyncEventQuarantine / StoredEventRepair). Persistent failures
            // from replay are recorded and compared in ApplyFailures; tbl_sync_quarantine is still
            // read so any rows written directly by future applier paths are compared too.
            var quarantine = conn.Query<(string EventId, string EventType, long FailCount, long DefCount, string Kind)>(@"
                SELECT event_id AS EventId, event_type AS EventType, failure_count AS FailCount,
                       deferred_failure_count AS DefCount, last_failure_kind AS Kind
                FROM tbl_sync_quarantine
                ORDER BY event_id")
                .Select(r => $"{r.EventId} {r.EventType} perm={r.FailCount} def={r.DefCount} last={r.Kind}")
                .ToArray();

            var ids = conn.Query<string>("SELECT id FROM tbl_article ORDER BY id").Select(Guid.Parse).ToList();
            var holder = new CallerScopeHolder();
            var repository = new ArticleRepository(fixture.Factory, holder);
            var seen = DeniedFolders.Select(folder =>
            {
                holder.Scope = new HttpCallerScope(isSuperadmin: false, denyPaths: [folder], allowPaths: []);
                var shown = ids.Where(id => repository.GetByIdAsync(id, includeDeleted: true).GetAwaiter().GetResult() != null);
                return $"denied {folder}: {string.Join(" ", shown)}";
            }).ToArray();

            return new NodeVisibleState
            {
                Seen = seen,
                Folders = folders,
                Articles = articles,
                Tags = tags,
                ArticleTags = articleTags,
                Media = media,
                HardDeleteAudit = audit,
                Tombstones = tombstones,
                ConflictVersions = conflictVersions,
                Quarantine = quarantine,
                ApplyFailures = failures
                    .OrderBy(f => f.EventId)
                    .ThenBy(f => f.EventType, StringComparer.Ordinal)
                    .ToArray(),
            };
        }

        public static string? Diff(NodeVisibleState x, NodeVisibleState y)
        {
            var sb = new StringBuilder();
            CompareSection(sb, "folders", x.Folders, y.Folders);
            CompareSection(sb, "articles", x.Articles, y.Articles);
            CompareSection(sb, "tags", x.Tags, y.Tags);
            CompareSection(sb, "article_tags", x.ArticleTags, y.ArticleTags);
            CompareSection(sb, "media", x.Media, y.Media);
            CompareSection(sb, "hard_delete_audit", x.HardDeleteAudit, y.HardDeleteAudit);
            CompareSection(sb, "tombstones", x.Tombstones, y.Tombstones);
            CompareSection(sb, "conflict_versions", x.ConflictVersions, y.ConflictVersions);
            CompareSection(sb, "quarantine", x.Quarantine, y.Quarantine);
            CompareSection(sb, "seen", x.Seen, y.Seen);
            CompareSection(sb, "apply_failures",
                x.ApplyFailures.Select(f => $"{f.EventId} {f.EventType} [{f.Kind}] {f.ExceptionType}").ToArray(),
                y.ApplyFailures.Select(f => $"{f.EventId} {f.EventType} [{f.Kind}] {f.ExceptionType}").ToArray());
            return sb.Length == 0 ? null : sb.ToString();
        }

        private static void CompareSection(StringBuilder sb, string section, string[] x, string[] y)
        {
            if (x.SequenceEqual(y, StringComparer.Ordinal)) return;
            sb.AppendLine($"[{section}]");
            sb.AppendLine("  X:");
            foreach (var line in x) sb.AppendLine("    " + line);
            sb.AppendLine("  Y:");
            foreach (var line in y) sb.AppendLine("    " + line);
        }

        public string Format()
        {
            var sb = new StringBuilder();
            void Dump(string name, IEnumerable<string> lines)
            {
                sb.AppendLine($"[{name}]");
                foreach (var line in lines) sb.AppendLine("  " + line);
            }
            Dump("folders", Folders);
            Dump("articles", Articles);
            Dump("tags", Tags);
            Dump("article_tags", ArticleTags);
            Dump("media", Media);
            Dump("hard_delete_audit", HardDeleteAudit);
            Dump("tombstones", Tombstones);
            Dump("conflict_versions", ConflictVersions);
            Dump("quarantine", Quarantine);
            Dump("seen", Seen);
            Dump("apply_failures", ApplyFailures.Select(f => f.ToString()));
            return sb.ToString();
        }
    }

    private sealed class Author(string name, Guid? id = null)
    {
        public string Name { get; } = name;
        public Guid Id { get; } = id ?? Guid.NewGuid();
        public (byte[] Pub, byte[] Priv) Keys { get; } = Ed25519Signer.GenerateKeyPair();

        private SyncEvent Make(long lamport, string type, object payload, Guid? article = null)
        {
            var evt = new SyncEvent
            {
                EventId = Guid.NewGuid(),
                NodeId = Id,
                LamportTs = lamport,
                EventType = type,
                ArticleId = article,
                Payload = JsonSerializer.Serialize(payload, payload.GetType()),
                ProtocolVersion = 3,
                CreatedAt = DateTime.UtcNow,
            };
            evt.EntityId = EventEntityId.Derive(evt);
            evt.Signature = Ed25519Signer.Sign(Keys.Priv, EventSignature.BuildPayload(evt));
            return evt;
        }

        private static string DeterministicB64(string seed, int length)
        {
            var hash = SHA256.HashData(Encoding.UTF8.GetBytes(seed));
            var buf = new byte[length];
            for (var i = 0; i < length; i++)
                buf[i] = hash[i % hash.Length];
            return Convert.ToBase64String(buf);
        }

        public SyncEvent Article(long lamport, string type, Guid id, string title, string path, string bodyMarker, params string[] tags)
        {
            var body = Encoding.UTF8.GetBytes(bodyMarker);
            return Make(lamport, type, new ArticleEventPayload(
                Title: title,
                TreePath: path,
                ConceptTags: tags,
                CiphertextB64: Convert.ToBase64String(body),
                IvB64: DeterministicB64($"iv:{id}:{lamport}:{bodyMarker}", 12),
                EncryptedDekB64: DeterministicB64($"dek:{id}:{lamport}:{bodyMarker}", 76),
                DekIvB64: DeterministicB64($"dekiv:{id}:{lamport}:{bodyMarker}", 12),
                Status: "A",
                CreatedAt: DateTime.UtcNow,
                UpdatedAt: DateTime.UtcNow), id);
        }

        public SyncEvent Raw(long lamport, string type, object payload, Guid? article = null) => Make(lamport, type, payload, article);

        public SyncEvent ArticleDelete(long lamport, Guid id, string? path = null, Guid? folderId = null) =>
            Make(lamport, EventTypes.ArticleDelete, new ArticleDeletePayload(DateTime.UtcNow, path, folderId), id);

        public SyncEvent FolderCreate(long lamport, Guid id, string path)
        {
            var slash = path.LastIndexOf('/');
            return Make(lamport, EventTypes.FolderCreate, new FolderCreatePayload(
                id, path, path[(slash + 1)..], slash <= 0 ? null : path[..slash], DateTime.UtcNow, DateTime.UtcNow));
        }

        public SyncEvent FolderRename(long lamport, Guid id, string from, string to)
        {
            var slash = to.LastIndexOf('/');
            return Make(lamport, EventTypes.FolderRename, new FolderRenamePayload(
                id, from, to, to[(slash + 1)..], slash <= 0 ? null : to[..slash], DateTime.UtcNow));
        }

        public SyncEvent FolderDelete(long lamport, Guid id, string path) =>
            Make(lamport, EventTypes.FolderDelete, new FolderDeletePayload(id, path, DateTime.UtcNow));

        public SyncEvent TagRename(long lamport, string oldName, string newName) =>
            Make(lamport, EventTypes.ConceptTagRename, new ConceptTagRenamePayload(oldName, newName), Guid.Empty);

        public SyncEvent TagMerge(long lamport, string source, string target) =>
            Make(lamport, EventTypes.ConceptTagMerge, new ConceptTagMergePayload(source, target), Guid.Empty);

        public SyncEvent TagDelete(long lamport, string name) =>
            Make(lamport, EventTypes.ConceptTagDelete, new ConceptTagDeletePayload(name), Guid.Empty);

        public SyncEvent HardDelete(long lamport, string entityType, string entityIdentifier) =>
            Make(lamport, EventTypes.HardDelete, new HardDeleteEventPayload(entityType, entityIdentifier, DateTime.UtcNow));

        public SyncEvent Media(long lamport, Guid mediaId, Guid? articleId)
        {
            var bytes = Encoding.UTF8.GetBytes($"media:{mediaId}:{lamport}");
            // EventLogger.LogMediaCreateAsync passes articleId: null; payload carries ArticleId.
            return Make(lamport, EventTypes.MediaCreate, new MediaEventPayload(
                MediaId: mediaId,
                ArticleId: articleId,
                FileName: $"{mediaId:N}.bin",
                ContentType: "application/octet-stream",
                FileSize: bytes.Length,
                CiphertextB64: Convert.ToBase64String(bytes),
                IvB64: DeterministicB64($"miv:{mediaId}", 12),
                EncryptedDekB64: DeterministicB64($"mdek:{mediaId}", 76),
                DekIvB64: DeterministicB64($"mdekiv:{mediaId}", 12),
                CreatedAt: DateTime.UtcNow));
        }

        public SyncEvent MediaDelete(long lamport, Guid mediaId) =>
            Make(lamport, EventTypes.MediaDelete, new MediaDeletePayload(mediaId, DateTime.UtcNow));

        public SyncEvent MediaLink(long lamport, Guid mediaId, Guid articleId) =>
            // Matches EventLogger.LogMediaLinkAsync: evt.ArticleId carries articleId.
            Make(lamport, EventTypes.MediaLink, new MediaLinkEventPayload(mediaId, articleId), articleId);
    }
}
