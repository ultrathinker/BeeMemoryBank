using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using BeeMemoryBank.Core.Interfaces;
using BeeMemoryBank.Core.Models;
using BeeMemoryBank.Crypto;
using Dapper;

using Xunit.Abstractions;

namespace BeeMemoryBank.Sync.Tests;

/// <summary>
/// Replays the same signed sync events through the real <see cref="EventApplier"/> on two nodes in
/// different orders and compares all visible state: folders (path, parent, status, orphan check),
/// articles (path, title, body digest, status, protected), concept tags and article-tag links,
/// attachments, hard-delete audit rows, tombstones, conflict versions, quarantine rows, and
/// persistent apply failures. Implicitly created folder IDs are excluded from comparison because
/// nodes generate them locally.
/// </summary>
public class EventOrderConvergenceTests(ITestOutputHelper output)
{
    private const int RandomOrderSeed = 20261222;
    private const int RandomPermutationCount = 40;

    /// <summary>
    /// Complete registry of all named scenarios. Drives the theory independently of
    /// <see cref="KnownDivergences"/> so that removing a fixed scenario from
    /// <see cref="KnownDivergences"/> keeps running it as a regression guard that must converge.
    /// </summary>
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
    ];

    /// <summary>
    /// Scenarios currently known to diverge, mapped to the area responsible for fixing them.
    /// Every listed scenario must still diverge; if one starts converging, the test fails so the
    /// fix removes it from this list (it then continues running via <see cref="AllScenarioNames"/>
    /// and must converge).
    /// </summary>
    private static readonly IReadOnlyDictionary<string, string> KnownDivergences = new Dictionary<string, string>
    {
        ["folder_rename_vs_article_edit_old_path"] = "names",
        ["folder_rename_parent_vs_child"] = "names",
        ["same_folder_path_created_on_two_nodes"] = "names",
        ["tag_rename_vs_article_edit_old_tag"] = "names",
        // The folder the create makes on the way stays, empty, where the create came first; who owns an implicit folder is a
        // question of folder identity.
        ["hard_delete_before_article_create"] = "names",
        ["old_tag_delete_after_newer_state"] = "names",
        ["old_folder_rename_after_newer_state"] = "names",
        ["article_delete_vs_concurrent_edit_trash_content"] = "article-delete",
        ["article_edit_winning_over_delete_tombstone_and_conflict"] = "article-delete",
    };

    public static TheoryData<string> ScenarioNames()
    {
        var data = new TheoryData<string>();
        foreach (var name in AllScenarioNames.OrderBy(k => k, StringComparer.Ordinal))
            data.Add(name);
        return data;
    }

    [Theory]
    [MemberData(nameof(ScenarioNames))]
    public async Task Named_scenario_matches_known_divergence_expectation(string scenarioName)
    {
        var scenario = BuildNamedScenario(scenarioName);
        var result = await RunTwoOrdersAsync(scenario);

        if (KnownDivergences.TryGetValue(scenarioName, out var owner))
        {
            result.AssertNoHarnessErrors();
            result.Diverged.Should().BeTrue(
                $"known divergence '{scenarioName}' ({owner}) converged — divergence fixed, remove it from KnownDivergences.\n" +
                $"State X:\n{result.StateX.Format()}");
            output.WriteLine(result.DescribeDiff());
        }
        else
        {
            result.Diverged.Should().BeFalse(result.DescribeDiff());
        }
    }

    [Fact]
    public void All_scenario_names_and_known_divergences_are_consistent()
    {
        AllScenarioNames.Should().OnlyHaveUniqueItems();
        foreach (var name in KnownDivergences.Keys)
            AllScenarioNames.Should().Contain(name, $"KnownDivergences entry '{name}' must be listed in AllScenarioNames");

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
                // Older folder rename arriving after a newer article create in the old path:
                // rename-first leaves /r/Archive and lets article_create re-vivify /r/Inbox;
                // create-first applies the older rename to the folder row and moves both to /r/Archive.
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
                // When the delete outranks an edit: delete-first drops the edit so the deleted row
                // keeps the initial title/body; edit-first applies the edit and soft-delete only
                // flips status to 'D', leaving the losing title/body in Trash.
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
                // When an edit outranks a delete: delete-first leaves a stale tombstone behind on
                // the live article and records the pre-delete body in tbl_conflict_version stamped
                // with the delete's (lamport_ts, source_node_id); edit-first writes no tombstone
                // and stamps the conflict row with the body's real version.
                var delete = a.ArticleDelete(5, art1);
                var edit = b.Article(7, EventTypes.ArticleUpdate, art1, "N1 newer", "/r", "body-newer");
                return new Scenario(
                    name,
                    [a, b],
                    [a.Article(1, EventTypes.ArticleCreate, art1, "N1", "/r", "body-init")],
                    [delete, edit],
                    [edit, delete]);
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

        // Article a2: concurrent same-Lamport deletes resolved deterministically by NodeId
        // (avoids the known delete-vs-edit trash/tombstone/conflict divergences in this clean DAG).
        var iA2 = Add("art_create:a2", b.Article(3, EventTypes.ArticleCreate, a2, "A2", "/Personal", "a2-v1", "gamma"), iPersonal);
        Add("art_del:a2@A7", a.ArticleDelete(7, a2), iA2);
        Add("art_del:a2@B7", b.ArticleDelete(7, a2), iA2);

        // Article a3: edited, then hard-deleted causally after all its edits and attachments.
        var iA3 = Add("art_create:a3", c.Article(4, EventTypes.ArticleCreate, a3, "A3", "/Work/Notes", "a3-v1", "alpha"), iNotes);
        var iA3U = Add("art_upd:a3@A10", a.Article(10, EventTypes.ArticleUpdate, a3, "A3 upd", "/Work/Notes", "a3-a10", "alpha"), iA3);
        Add("hard_del:a3@B12", b.HardDelete(12, "article", a3.ToString()), iA3U);

        // Article a4: created, updated, soft-deleted, with an orphan media linked after both exist.
        var iA4 = Add("art_create:a4", a.Article(4, EventTypes.ArticleCreate, a4, "A4", "/Personal", "a4-v1", "delta"), iPersonal);
        var iA4U = Add("art_upd:a4@C8", c.Article(8, EventTypes.ArticleUpdate, a4, "A4 upd", "/Personal", "a4-c8", "delta"), iA4);
        Add("art_del:a4@B11", b.ArticleDelete(11, a4), iA4U);

        // Media lifecycle: create -> delete on a1, orphan create -> link to a4, create on a2.
        var iM1 = Add("media_create:m1", a.Media(5, m1, a1), iA1);
        Add("media_del:m1", b.MediaDelete(10, m1), iM1);
        var iM2 = Add("media_create:m2", c.Media(5, m2, null));
        Add("media_link:m2->a4", c.MediaLink(6, m2, a4), iM2, iA4);
        Add("media_create:m3", b.Media(5, m3, a2), iA2);

        // Dedicated tag renamed after creation with no concurrent edit re-introducing the old tag.
        var iA5 = Add("art_create:a5", a.Article(4, EventTypes.ArticleCreate, a5, "A5", "/Work", "a5-v1", "solo"), iWork);
        Add("tag_ren:solo->renamed_solo", b.TagRename(7, "solo", "renamed_solo"), iA5);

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

        public void AssertNoHarnessErrors()
        {
            foreach (var (side, state) in new[] { ("X", StateX), ("Y", StateY) })
            {
                foreach (var failure in state.ApplyFailures)
                {
                    if (failure.ExceptionType is "InvalidDataException" or "OriginatorNotWhitelistedException"
                        or "NotSupportedException" or "UnauthorizedAccessException" or "BlobMissingException"
                        or "JsonException")
                    {
                        Assert.Fail($"Scenario '{ScenarioName}' hit unexpected harness error on node {side}: {failure}");
                    }
                }
            }
        }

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

            var articles = conn.Query<(string Id, string Title, string TreePath, string FolderPath, string Status, long Protected, string BodyHash, long HasBlob)>(@"
                SELECT a.id AS Id,
                       a.title AS Title,
                       a.tree_path AS TreePath,
                       COALESCE(f.path, '<none>') AS FolderPath,
                       a.status AS Status,
                       a.protected AS Protected,
                       COALESCE(b.ciphertext_hash, '<none>') AS BodyHash,
                       CASE WHEN b.ciphertext_hash IS NOT NULL
                                 AND EXISTS (SELECT 1 FROM tbl_blob bl WHERE bl.hash = b.ciphertext_hash)
                            THEN 1 ELSE 0 END AS HasBlob
                FROM tbl_article a
                LEFT JOIN tbl_folder f ON f.id = a.folder_id
                LEFT JOIN tbl_article_body b ON b.article_id = a.id
                ORDER BY a.id")
                .Select(r => $"{r.Id} '{r.Title}' status={r.Status} tree={r.TreePath} folder={r.FolderPath} protected={r.Protected} body={r.BodyHash} blob={r.HasBlob}")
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

            return new NodeVisibleState
            {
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

        public SyncEvent ArticleDelete(long lamport, Guid id) =>
            Make(lamport, EventTypes.ArticleDelete, new ArticleDeletePayload(DateTime.UtcNow), id);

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
