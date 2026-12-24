using BeeMemoryBank.Core.Models;
using BeeMemoryBank.Storage.Folders;

namespace BeeMemoryBank.Storage.Tests;

/// <summary>The rules by which folder operations give one tree, whatever order they arrived in.</summary>
public class FolderTreeTests
{
    private static readonly Guid A = new("aaaaaaaa-0000-0000-0000-000000000000");
    private static readonly Guid B = new("bbbbbbbb-0000-0000-0000-000000000000");
    private static readonly Guid C = new("cccccccc-0000-0000-0000-000000000000");
    private static readonly Guid D = new("dddddddd-0000-0000-0000-000000000000");

    private static Guid Id(int n) => new(n, 0, 0, new byte[8]);

    private static readonly Guid F = Id(1), G = Id(2), H = Id(3), S = Id(4), T = Id(5);
    private static readonly Guid One = Id(101), Two = Id(102), Three = Id(103), Four = Id(104);

    private static RowVersion V(long lamport, Guid node) => new(lamport, node);

    private static FolderOp Create(long t, Guid by, Guid id, string path) => FolderOp.Create(id, path, V(t, by));
    /// <summary>A rename or a move as an updated node sends it: which of the two it is said.</summary>
    private static FolderOp Move(long t, Guid by, Guid id, string from, string to) =>
        FolderOp.Relocate(id, from, to, V(t, by),
            from[..from.LastIndexOf('/')] == to[..to.LastIndexOf('/')] ? RelocateKind.Rename : RelocateKind.Move);

    /// <summary>The same as release 2.13 sends it: the whole path.</summary>
    private static FolderOp Old(long t, Guid by, Guid id, string from, string to) =>
        FolderOp.Relocate(id, from, to, V(t, by), RelocateKind.Path);

    /// <summary>A write that made its folder on its author's node.</summary>
    private static FolderOp Made(long t, Guid by, Guid article, string path) =>
        FolderOp.Write(article, FolderTree.ImplicitId(path, V(t, by)), path, V(t, by));
    private static FolderOp Delete(long t, Guid by, Guid id, string path) => FolderOp.Delete(id, path, V(t, by));
    private static FolderOp Write(long t, Guid by, Guid article, Guid? id, string path) => FolderOp.Write(article, id, path, V(t, by));
    private static FolderOp Trashed(long t, Guid by, Guid article, Guid? id, string path) => FolderOp.Lookup(article, id, path, V(t, by));

    private static FolderTree Tree(params FolderOp[] ops) => FolderTree.Build(ops);

    private static string Live(FolderTree tree) =>
        string.Join(' ', tree.Folders.Where(f => f.IsAlive).Select(f => f.Path).Order(StringComparer.Ordinal));

    private static string In(FolderTree tree, Guid article) => tree.FolderOf(article)?.Path ?? "/";

    private static string Place(FolderTree tree, Guid article) =>
        tree.TrashPlaceOf(article) is { } folder ? folder.Path + (folder.IsAlive ? "" : " (deleted)") : "unknown";

    // ── Rows taken over from before the history ────────────────────────────────

    [Theory]
    [InlineData(5, 10)]
    [InlineData(10, 5)]
    public void TheKeyOfAPathBelongsToItsLiveRow_WhicheverOfTheTwoIsNewer(long deleted, long live)
    {
        var key = FolderTree.RowKey("/Old");

        // H is a row id of another node: only the key says which folder it renamed.
        var tree = Tree(FolderOp.Row(F, "/Old", V(deleted, A), deleted: true), FolderOp.Row(G, "/Old", V(live, A)),
            Old(20, B, H, "/Old", "/HQ") with { Key = key });

        Live(tree).Should().Be("/HQ");
        tree.ById(key).Should().BeSameAs(tree.ById(G));
    }

    [Theory]
    [InlineData(5, 9)]
    [InlineData(9, 5)]
    public void AmongDeletedRowsOfOnePath_TheKeyBelongsToTheOneDeletedLast(long first, long second)
    {
        var tree = Tree(FolderOp.Row(F, "/Old", V(first, A), deleted: true), FolderOp.Row(G, "/Old", V(second, A), deleted: true));

        tree.ById(FolderTree.RowKey("/Old")).Should().BeSameAs(tree.ById(first > second ? F : G));
    }

    [Theory]
    [InlineData("/Work")]
    [InlineData("/Papers")]
    public void ADeletionFindsAFolderKnownOnlyFromItsRow_AlsoWhenTheRowIsNewer(string rowNow)
    {
        var tree = Tree(FolderOp.Row(F, rowNow, V(100, B)), Trashed(5, A, One, F, "/Work"));

        Place(tree, One).Should().Be(rowNow);
        var history = FolderHistory.Build([FolderOp.Row(F, rowNow, V(100, B)), Trashed(5, A, One, F, "/Work")]);
        history.TrashPlaceOf(One)?.Path.Should().Be(rowNow);
    }

    [Fact]
    public void AWriteDoesNotFindARowNewerThanItself() =>
        In(Tree(FolderOp.Row(F, "/Papers", V(100, B)), Write(5, A, One, F, "/Work")), One).Should().Be("/Work");

    [Theory]
    [InlineData("/A/")]
    [InlineData("//A")]
    [InlineData("/A//")]
    public void APathWithASlashTooMany_IsTheSameFolder(string written)
    {
        var tree = Tree(Create(1, A, F, "/A"), Create(2, B, G, written), Write(3, C, One, null, written),
            FolderOp.Row(H, written + "/", V(4, A)));

        Live(tree).Should().Be("/A");
        In(tree, One).Should().Be("/A");
    }

    [Fact]
    public void ARenameToAPathWithASlashTooMany_AndARootWrittenTwice_MakeNoFolderWithoutAName() =>
        Live(Tree(Create(1, A, F, "/A"), Old(2, A, F, "/A", "/B/"), Create(3, A, G, "//"), Write(4, A, One, null, "//")))
            .Should().Be("/B");

    // ── Create ─────────────────────────────────────────────────────────────────

    [Fact]
    public void ACreatedFolderHasItsParents() =>
        Live(Tree(Create(1, A, F, "/r/a"))).Should().Be("/r /r/a");

    [Fact]
    public void TwoFoldersMadeApartUnderOneNameAreOne()
    {
        var tree = Tree(Create(1, A, F, "/a"), Create(2, B, G, "/a"));

        Live(tree).Should().Be("/a");
        tree.ById(G).Should().BeSameAs(tree.ById(F));
        tree.ById(F)!.RowId.Should().Be(F, "the first creation names the row");
    }

    [Fact]
    public void AFolderMadeWhereARenameHadBroughtOneIsAnother_AndSoIsTheSecondMadeThere_WhichJoinsTheFirst()
    {
        var tree = Tree(Create(1, A, F, "/q"), Move(2, B, F, "/q", "/r"), Create(3, C, G, "/r"), Create(4, D, H, "/r"));

        tree.ById(F)!.Path.Should().Be("/r");
        tree.ById(G)!.Path.Should().Be("/r (2)");
        tree.ById(H).Should().BeSameAs(tree.ById(G), "the two made under that name are one");
    }

    [Fact]
    public void ADeletedFolderCreatedAgainComesBack()
    {
        var tree = Tree(Create(1, A, F, "/a"), Delete(2, A, F, "/a"), Create(3, A, F, "/a"));

        Live(tree).Should().Be("/a");
        tree.ById(F)!.IsAlive.Should().BeTrue();
    }

    // ── Rename and move ────────────────────────────────────────────────────────

    [Fact]
    public void FoldersBroughtToOneNameStayApart_NumberedByWhoHadItFirst()
    {
        var tree = Tree(Create(1, A, F, "/a"), Create(2, A, G, "/b"), Create(3, A, H, "/c"),
            Move(4, B, F, "/a", "/c"), Move(5, C, G, "/b", "/c"));

        tree.ById(H)!.Path.Should().Be("/c");
        tree.ById(F)!.Path.Should().Be("/c (2)");
        tree.ById(G)!.Path.Should().Be("/c (3)");
    }

    [Fact]
    public void ANumberGoesWhenTheNameIsNoLongerShared()
    {
        var tree = Tree(Create(1, A, F, "/a"), Create(2, A, H, "/c"), Move(3, B, F, "/a", "/c"), Delete(4, A, H, "/c"));

        tree.ById(F)!.Path.Should().Be("/c");
    }

    [Fact]
    public void ANumberedNameSkipsAFolderThatReallyHasIt()
    {
        var tree = Tree(Create(1, A, F, "/c"), Create(2, A, H, "/c (2)"), Create(3, A, G, "/b"), Move(4, B, G, "/b", "/c"));

        tree.ById(H)!.Path.Should().Be("/c (2)");
        tree.ById(G)!.Path.Should().Be("/c (3)");
    }

    [Fact]
    public void ARenameOfAFolderNotKnownHereSaysThatItWasThere()
    {
        var tree = Tree(Write(1, A, One, null, "/old"), Move(2, B, F, "/old", "/new"), Move(3, B, G, "/none", "/else"));

        Live(tree).Should().Be("/else /new");
        In(tree, One).Should().Be("/new");
    }

    [Fact]
    public void ADeletedFolderIsNotRenamed() =>
        Live(Tree(Create(1, A, F, "/a"), Delete(2, A, F, "/a"), Move(3, B, F, "/a", "/b"))).Should().BeEmpty();

    [Fact]
    public void AMoveKeepsTheName_AndIsNumberedWhereItIsTaken()
    {
        var tree = Tree(Create(1, A, F, "/a/x"), Create(2, A, G, "/b/x"), Move(3, B, F, "/a/x", "/b/x"));

        tree.ById(G)!.Path.Should().Be("/b/x");
        tree.ById(F)!.Path.Should().Be("/b/x (2)");
    }

    [Fact]
    public void OfTwoMovesThatCrossTheFirstStands() =>
        Live(Tree(Create(1, A, F, "/a"), Create(2, A, G, "/b"), Move(3, B, F, "/a", "/b/a"), Move(4, C, G, "/b", "/a/b")))
            .Should().Be("/b /b/a");

    // ── Delete ─────────────────────────────────────────────────────────────────

    [Fact]
    public void ADeletionTakesWhatIsUnderTheFolderThen_AndNothingMadeAfter()
    {
        var tree = Tree(Create(1, A, F, "/a"), Create(2, A, S, "/a/s"), Write(3, A, One, S, "/a/s"), Delete(4, B, F, "/a"),
            Write(5, C, Two, null, "/a/s"));

        In(tree, One).Should().Be("/");
        In(tree, Two).Should().Be("/a/s");
        tree.ById(S)!.IsAlive.Should().BeFalse();
    }

    [Fact]
    public void ADeletionOfNothingKnownDoesNothing() =>
        Live(Tree(Create(1, A, F, "/a"), Delete(2, B, G, "/b"))).Should().Be("/a");

    // ── Writes ─────────────────────────────────────────────────────────────────

    [Fact]
    public void AWriteThatNamesItsFolderIsInItWhereverItIs()
    {
        var tree = Tree(Create(1, A, F, "/a"), Move(3, B, F, "/a", "/b"), Write(4, C, One, F, "/a"));

        In(tree, One).Should().Be("/b");
    }

    [Fact]
    public void AWriteThatMadeItsFolderDoesNotFollowARenameOfThatName()
    {
        var tree = Tree(Create(1, A, F, "/a"), Move(2, B, F, "/a", "/b"), Made(3, C, One, "/a"));

        In(tree, One).Should().Be("/a");
        Live(tree).Should().Be("/a /b");
    }

    [Fact]
    public void AboveTheNameAWriteFollowsARenameUnlessItsWriterKnewOfIt()
    {
        FolderOp[] renamed = [Create(1, A, F, "/a"), Move(2, B, F, "/a", "/b")];

        In(Tree([.. renamed, Made(3, C, One, "/a/s")]), One).Should().Be("/b/s");
        In(Tree([.. renamed, FolderOp.Write(One, null, "/a/s", V(3, C))]), One).Should().Be("/b/s");
        In(Tree([.. renamed, FolderOp.Write(One, null, "/a/s", V(3, C), knownUpTo: V(2, B))]), One).Should().Be("/a/s");
    }

    [Fact]
    public void AWriteThatNamesNoFolderFollowsARenameItsWriterMayNotHaveSeen()
    {
        var tree = Tree(Create(1, A, F, "/a/x"), Move(2, B, Id(9), "/a", "/b"), Write(3, C, One, null, "/a/x"),
            Write(4, C, Two, null, "/a/new"));

        In(tree, One).Should().Be("/b/x");
        In(tree, Two).Should().Be("/b/new");
    }

    [Fact]
    public void AWriteThatNamesNoFolderGoesToTheOneItsNodeMadeUnderThatName()
    {
        var tree = Tree(Create(1, A, F, "/q"), Move(2, B, F, "/q", "/r"), Create(3, C, G, "/r"),
            Write(4, C, One, null, "/r"), Write(5, A, Two, null, "/r"));

        In(tree, One).Should().Be("/r (2)");
        In(tree, Two).Should().Be("/r");
    }

    [Fact]
    public void AWriteIntoADeletedFolder_AfterTheDeletionKeepsANewOne_BeforeItGoesToTheRoot()
    {
        var tree = Tree(Create(1, A, F, "/a"), Write(2, B, One, F, "/a"), Delete(3, A, F, "/a"), Write(4, C, Two, F, "/a"));

        In(tree, One).Should().Be("/");
        In(tree, Two).Should().Be("/a");
        tree.FolderOf(Two).Should().NotBeSameAs(tree.ById(F));
    }

    [Fact]
    public void TheNewestWriteSaysWhereAnArticleIs() =>
        In(Tree(Write(3, A, One, null, "/b"), Write(2, B, One, null, "/a")), One).Should().Be("/b");

    [Fact]
    public void AFolderMadeByAWriteTakesItsIdFromThatWrite_AndAnOlderOneThatComesLaterOnlyAddsItsOwn()
    {
        var later = FolderTree.ImplicitId("/a", V(5, A));
        var earlier = FolderTree.ImplicitId("/a", V(3, B));

        var tree = Tree(Made(5, A, One, "/a"), Made(3, B, Two, "/a"));

        tree.FolderOf(Two).Should().BeSameAs(tree.FolderOf(One));
        tree.FolderOf(One)!.Ids.Should().Contain([earlier, later]);
    }

    [Fact]
    public void WhatWasNotKnownToTheWriterDoesNotChangeTheIdOfTheFolderItMade()
    {
        var tree = Tree(Create(1, A, F, "/a"), Delete(4, A, F, "/a"), Made(10, A, One, "/a"), Create(5, D, G, "/a"),
            Delete(7, D, G, "/a"));

        tree.FolderOf(One)!.RowId.Should().Be(FolderTree.ImplicitId("/a", V(10, A)));
    }

    [Fact]
    public void ADeletionOfAFolderDeletedAlreadyLeavesWhatAWriteHasMadeSince()
    {
        var tree = Tree(Create(1, A, F, "/a"), Delete(5, A, F, "/a"), Made(10, B, One, "/a"), Delete(15, C, F, "/a"));

        In(tree, One).Should().Be("/a");
    }

    [Fact]
    public void AFolderCreatedOnTheNameOfADeletedOneIsAnother()
    {
        var tree = Tree(Create(1, A, F, "/HR"), Delete(5, A, F, "/HR"), Create(10, B, G, "/HR"));

        tree.ById(F)!.IsAlive.Should().BeFalse("what was allowed on it does not open the new one");
        tree.ById(G)!.IsAlive.Should().BeTrue();
        tree.ById(G).Should().NotBeSameAs(tree.ById(F));
    }

    // ── Nodes that upgraded at different times ─────────────────────────────────

    [Fact]
    public void ARenameOfAnOldReleaseSetsTheWholePath_AndSoDoesARow()
    {
        var move = Move(5, C, F, "/A/X", "/B/X");
        var rename = Old(10, A, F, "/A/X", "/A/Y");

        var upgradedFirst = Tree(FolderOp.Row(F, "/A/X", V(1, A)), move, rename);
        var upgradedLast = Tree(FolderOp.Row(F, "/A/Y", V(10, A)), move);

        Live(upgradedFirst).Should().Be("/A /A/Y /B");
        Live(upgradedLast).Should().Be("/A /A/Y /B");
    }

    [Fact]
    public void NodesWhoseRowsOfOnePathCarryDifferentIdsAgreeByTheSharedKey()
    {
        var f1 = Id(11);
        var g1 = Id(12);
        FolderOp[] since =
        [
            Move(10, A, f1, "/A", "/B"), Create(11, A, G, "/A"), Delete(12, B, g1, "/A") with { Key = FolderTree.RowKey("/A") },
        ];

        var onA = Tree([FolderOp.Row(f1, "/A", V(0, A)), .. since]);
        var onB = Tree([FolderOp.Row(g1, "/A", V(0, B)), .. since]);

        Live(onA).Should().Be("/A");
        Live(onB).Should().Be("/A");
        onA.ById(G)!.IsAlive.Should().BeTrue();
        onB.ById(G)!.IsAlive.Should().BeTrue();
    }

    // ── Trash places ───────────────────────────────────────────────────────────

    [Fact]
    public void ADeletionPlacesAnArticle_UntilItIsWrittenAgain()
    {
        FolderOp[] ops = [Create(1, A, F, "/a"), Write(2, A, One, F, "/a"), Trashed(3, A, One, F, "/a")];

        Place(Tree(ops), One).Should().Be("/a");
        Place(Tree([.. ops, Write(4, B, One, null, "/b")]), One).Should().Be("unknown");
        Place(Tree([.. ops, Delete(4, B, F, "/a")]), One).Should().Be("/a (deleted)");
        Place(Tree([.. ops, Trashed(5, B, One, G, "/nowhere")]), One).Should().Be("unknown", "the newest deletion that names a place");
    }

    // ── Deleted for good, and rows from before the history ─────────────────────

    [Fact]
    public void NothingIsDoneToAFolderDeletedForGood()
    {
        var tree = Tree(Create(1, A, F, "/a"), Create(2, A, S, "/a/s"), Write(3, A, One, S, "/a/s"), Trashed(4, A, Two, F, "/a"),
            FolderOp.Purge(F, V(5, A)), Move(6, B, F, "/a", "/b"), Delete(7, B, S, "/a/s"));

        tree.Folders.Should().BeEmpty();
        In(tree, One).Should().Be("/");
        Place(tree, Two).Should().Be("unknown");
    }

    [Fact]
    public void ARowSetsItsFolderAtTheRowsVersion()
    {
        var tree = Tree(FolderOp.Row(F, "/a", V(5, A)), FolderOp.Row(G, "/a/s", V(0, A)), FolderOp.Row(H, "/a/gone", V(2, A), deleted: true),
            FolderOp.Row(T, "/dead/below", V(2, A), deleted: true),
            Move(4, B, F, "/a", "/older"), Move(6, C, F, "/a", "/y"));

        Live(tree).Should().Be("/y /y/s");
        tree.ById(H)!.Path.Should().Be("/y/gone", "a deleted folder lies under the names its parents have now");
        tree.ById(T)!.Path.Should().Be("/dead/below");
    }

    // ── Article writes one by one ──────────────────────────────────────────────

    [Fact]
    public void OldWritesIntoARenamedFolderNeverRebuildTheTree()
    {
        var history = FolderHistory.Build([Create(1, A, F, "/a"), Move(20_000, A, F, "/a", "/b")]);

        for (var i = 0; i < 100; i++)
        {
            history.Add(FolderOp.Write(Id(1000 + i), F, "/a", V(100 + i, B)));
            history.Add(FolderOp.Write(Id(2000 + i), null, "/a", V(300 + i, C)));
        }

        history.Cost.Replays.Should().Be(0);
        history.FolderOf(Id(1000))!.Path.Should().Be("/b");
        history.FolderOf(Id(2099))!.Path.Should().Be("/b");
    }

    [Fact]
    public void AFolderThatAnOldWriteMadeIsThereForTheWritesAfterIt()
    {
        var history = FolderHistory.Build([Create(1, A, F, "/a"), Move(20, A, F, "/a", "/b")]);

        history.Add(FolderOp.Write(Two, null, "/a/new", V(9, C)));
        history.Add(FolderOp.Write(One, null, "/a/new", V(5, B)));

        history.FolderOf(One)!.Path.Should().Be("/b/new");
        history.FolderOf(Two).Should().BeSameAs(history.FolderOf(One));
    }

    // ── What the reviews found, in every order of arrival ──────────────────────

    private sealed record Scenario(FolderOp[] Ops, string Expected);

    private static readonly Dictionary<string, Scenario> Scenarios = BuildScenarios();

    public static TheoryData<string> Names() => new(Scenarios.Keys);

    [Theory]
    [MemberData(nameof(Names))]
    public void EveryOrderOfArrivalGivesTheExpectedTree(string name)
    {
        var (ops, expected) = Scenarios[name];

        Outcome(FolderTree.Build(ops), ops).Should().Be(expected);
        // Eight operations are 40,320 orders; a longer scenario is sampled.
        var orders = ops.Length <= 8 ? Permutations(ops) : Enumerable.Range(0, 5000).Select(seed => Shuffled(ops, new Random(seed)));
        foreach (var order in orders)
        {
            var got = Outcome(FolderTree.Build(order), ops);
            if (got != expected) got.Should().Be(expected, "arrived as " + string.Join(", ", order.Select(o => $"{o.Kind}@{o.Version.LamportTs}")));
        }
    }

    /// <summary>The live folders, where each article is, and the place of each deleted one.</summary>
    private static string Outcome(FolderTree tree, FolderOp[] ops)
    {
        var names = new Dictionary<Guid, string> { [One] = "one", [Two] = "two", [Three] = "three", [Four] = "four" };
        var parts = new List<string> { Live(tree) };
        foreach (var (id, name) in names)
        {
            if (ops.Any(o => o.Kind == FolderOpKind.Write && o.ArticleId == id)) parts.Add($"{name}={In(tree, id)}");
            if (ops.Any(o => o.Kind == FolderOpKind.Lookup && o.ArticleId == id)) parts.Add($"{name}~{Place(tree, id)}");
        }
        return string.Join("; ", parts);
    }

    private static Dictionary<string, Scenario> BuildScenarios()
    {
        var third = Id(6);
        var sg = Id(7);
        var implicitX = FolderTree.ImplicitId("/X", V(2, A));
        FolderOp[] made = [Create(1, A, F, "/r/A"), Create(2, A, G, "/r/B"), Write(3, A, One, F, "/r/A"), Write(4, A, Two, G, "/r/B")];
        var rename = Move(5, A, F, "/r/A", "/r/B");
        FolderOp[] nested =
        [
            Create(1, A, F, "/r/A"), Create(2, A, G, "/r/B"), Create(3, A, S, "/r/A/Sub"), Create(4, A, sg, "/r/B/Sub"),
            Write(5, A, One, S, "/r/A/Sub"), Write(6, A, Two, sg, "/r/B/Sub"),
        ];
        FolderOp[] shares =
        [
            Create(1, A, F, "/r/Q"), Write(3, A, One, F, "/r/Q"), Create(2, C, G, "/r/R"), Write(4, C, Two, G, "/r/R"),
        ];
        FolderOp[] twiceDeleted =
        [
            Create(1, A, F, "/r/A"), Create(2, B, G, "/r/B"), Write(3, B, Two, G, "/r/B"), Move(5, A, F, "/r/A", "/r/Z"),
            Move(6, B, G, "/r/B", "/r/Z"), Delete(7, C, F, "/r/Z"), Delete(9, D, F, "/r/A"),
        ];

        return new Dictionary<string, Scenario>
        {
            ["a name the other folder has left since"] = new(
                [.. made, Move(5, A, F, "/r/A", "/r/Z"), Move(6, B, G, "/r/B", "/r/Z"), Move(7, A, F, "/r/Z", "/r/W")],
                "/r /r/W /r/Z; one=/r/W; two=/r/Z"),
            ["subfolders, the renamed folder deleted"] = new(
                [.. nested, Move(7, A, F, "/r/A", "/r/B"), Delete(8, B, F, "/r/A")], "/r /r/B /r/B/Sub; one=/; two=/r/B/Sub"),
            ["subfolders, the other folder deleted"] = new(
                [.. nested, Move(7, A, F, "/r/A", "/r/B"), Delete(8, B, G, "/r/B")], "/r /r/B /r/B/Sub; one=/r/B/Sub; two=/"),
            ["a second deletion leaves the folder that came to the name"] = new(
                twiceDeleted, "/r /r/Z; two=/r/Z"),
            ["a second deletion by the new name leaves it too"] = new(
                [.. twiceDeleted, Delete(8, A, F, "/r/Z")], "/r /r/Z; two=/r/Z"),
            ["two deletions by two names with a write between"] = new(
                [Create(1, A, F, "/r/A"), Move(3, A, F, "/r/A", "/r/Z"), Delete(5, C, F, "/r/Z"), Write(8, B, One, null, "/r/Z"), Delete(9, D, F, "/r/A")],
                "/r /r/Z; one=/r/Z"),
            ["two deletions with a write between"] = new(
                [Create(1, A, F, "/r/A"), Write(2, A, One, F, "/r/A"), Delete(5, A, F, "/r/A"), Write(7, C, Two, null, "/r/A"), Delete(9, B, F, "/r/A")],
                "/r /r/A; one=/; two=/r/A"),
            ["a late write of a deleted folder after another took its name"] = new(
                [Create(1, A, F, "/r/A"), Create(2, A, G, "/r/B"), Delete(5, A, F, "/r/A"), Move(7, A, G, "/r/B", "/r/A"), Write(4, B, One, F, "/r/A")],
                "/r /r/A; one=/"),
            ["a folder made apart on the path of a deleted one"] = new(
                [Create(1, A, F, "/r/A"), Write(2, A, One, F, "/r/A"), Delete(5, A, F, "/r/A"), Create(6, B, G, "/r/A")],
                "/r /r/A; one=/"),
            ["the same with a subfolder"] = new(
                [
                    Create(1, A, F, "/r/A"), Create(2, A, S, "/r/A/Sub"), Write(3, A, One, S, "/r/A/Sub"), Delete(5, A, S, "/r/A/Sub"),
                    Delete(6, A, F, "/r/A"), Create(8, B, G, "/r/A"), Create(9, B, T, "/r/A/Sub"), Write(10, B, Two, T, "/r/A/Sub"),
                ],
                "/r /r/A /r/A/Sub; one=/; two=/r/A/Sub"),
            ["a late rename of a deleted folder"] = new(
                [Create(1, A, F, "/r/A"), Delete(5, A, F, "/r/A"), Create(6, B, G, "/r/A"), Write(7, B, One, G, "/r/A"), Move(8, C, F, "/r/A", "/r/B")],
                "/r /r/A; one=/r/A"),
            ["a deletion of a folder made under the name a renamed one came to"] = new(
                [
                    Create(1, A, F, "/r/Q"), Write(3, A, One, F, "/r/Q"), Create(2, C, G, "/r/R"), Move(6, B, F, "/r/Q", "/r/R"),
                    Create(7, A, third, "/r/R"), Delete(11, A, third, "/r/R"),
                ],
                "/r /r/R; one=/r/R"),
            ["a deletion of a folder made under the name a renamed one had"] = new(
                [.. shares, Create(5, B, third, "/r/Q"), Move(6, A, F, "/r/Q", "/r/R"), Delete(11, B, third, "/r/Q")],
                "/r /r/R; one=/; two=/r/R"),
            ["both folders of one name deleted"] = new(
                [.. shares, Move(6, B, F, "/r/Q", "/r/R"), Create(7, A, third, "/r/R"), Delete(11, A, third, "/r/R"), Delete(12, B, F, "/r/R")],
                "/r; one=/; two=/"),
            ["renamed to a taken name, the renamed one deleted"] = new([.. made, rename, Delete(6, B, F, "/r/A")], "/r /r/B; one=/; two=/r/B"),
            ["renamed to a taken name, the other deleted"] = new([.. made, rename, Delete(6, B, G, "/r/B")], "/r /r/B; one=/r/B; two=/"),
            ["a deletion older than the rename"] = new([.. made, rename, Delete(4, B, F, "/r/A")], "/r /r/B; one=/; two=/r/B"),
            ["writes to both names"] = new(
                [.. made, rename, Delete(6, B, F, "/r/A"), Write(4, C, Three, F, "/r/A"), Write(4, D, Four, G, "/r/B")],
                "/r /r/B; one=/; two=/r/B; three=/; four=/r/B"),
            ["folders made apart, renamed together, one deleted"] = new(
                [Create(1, A, F, "/r/A"), Create(2, B, G, "/r/B"), rename, Delete(6, C, F, "/r/A")], "/r /r/B"),
            ["a deletion that arrives before the creation"] = new(
                [Create(1, A, F, "/r/A"), Delete(5, A, F, "/r/A"), Write(2, A, One, F, "/r/A")], "/r; one=/"),
            ["renamed while another deletes it, with a deleted article"] = new(
                [
                    Create(1, A, F, "/r/A"), Write(2, A, One, F, "/r/A"), Trashed(3, A, One, F, "/r/A"), Move(4, B, F, "/r/A", "/r/A2"),
                    Delete(5, C, F, "/r/A"),
                ],
                "/r; one=/; one~/r/A2 (deleted)"),
            ["a deletion naming no place after a write between"] = new(
                [Create(1, A, F, "/Pub"), Write(2, A, One, F, "/Pub"), Trashed(5, A, One, F, "/Pub"), Write(6, B, One, null, "/HR")],
                "/HR /Pub; one=/HR; one~unknown"),
            ["a write older than the deletion that names the place"] = new(
                [Create(1, A, F, "/Pub"), Write(2, A, One, F, "/Pub"), Trashed(5, A, One, F, "/Pub"), Write(4, B, One, null, "/HR")],
                "/HR /Pub; one=/HR; one~/Pub"),
            ["a new folder under the name a renamed one left"] = new(
                [
                    Create(1, A, F, "/r/A"), Move(5, A, F, "/r/A", "/r/B"), Create(6, B, G, "/r/A"), Write(7, B, One, G, "/r/A"),
                    Trashed(8, B, One, G, "/r/A"),
                ],
                "/r /r/A /r/B; one=/r/A; one~/r/A"),
            ["a place in a folder another node made of its own, deleted and replaced"] = new(
                [
                    Made(2, A, One, "/X"), Delete(6, B, Id(8), "/X"), Create(8, B, G, "/X"), Move(10, B, G, "/X", "/Public"),
                    Trashed(7, A, One, implicitX, "/X"),
                ],
                "/Public; one=/; one~/X (deleted)"),
            ["a deleted subfolder follows its parent's rename"] = new(
                [
                    Create(1, A, F, "/A"), Create(2, A, S, "/A/Sub"), Write(3, A, One, S, "/A/Sub"), Trashed(4, A, One, S, "/A/Sub"),
                    Delete(5, A, S, "/A/Sub"), Move(6, B, F, "/A", "/B"),
                ],
                "/B; one=/; one~/B/Sub (deleted)"),
            ["a late edit of a deleted article in a deleted folder"] = new(
                [
                    Create(1, A, F, "/HR"), Write(2, A, One, F, "/HR"), Trashed(10, A, One, F, "/HR"), Delete(11, A, F, "/HR"),
                    Write(5, B, One, F, "/HR"),
                ],
                "; one=/; one~/HR (deleted)"),
            ["an old release's rename and a move made apart"] = new(
                [FolderOp.Row(F, "/A/X", V(1, A)), Move(5, C, F, "/A/X", "/B/X"), Old(10, A, F, "/A/X", "/A/Y")], "/A /A/Y /B"),
            ["nodes upgraded apart delete by their own ids"] = new(
                [
                    FolderOp.Row(F, "/A", V(0, A)), Move(10, A, F, "/A", "/B"), Create(11, A, G, "/A"), Write(13, A, One, G, "/A"),
                    Delete(12, B, H, "/A") with { Key = FolderTree.RowKey("/A") },
                ],
                "/A; one=/A"),
            ["the id of a write does not depend on what its writer had not seen"] = new(
                [Create(1, A, F, "/a"), Delete(4, A, F, "/a"), Made(10, A, One, "/a"), Create(5, D, G, "/a"), Delete(7, D, G, "/a")],
                "/a; one=/a"),
            ["a folder created on the name of a deleted one"] = new(
                [Create(1, A, F, "/HR"), Write(2, A, One, F, "/HR"), Delete(5, A, F, "/HR"), Create(10, B, G, "/HR")], "/HR; one=/"),
        };
    }

    private static IEnumerable<FolderOp[]> Permutations(FolderOp[] ops)
    {
        var order = ops.ToArray();
        var counters = new int[order.Length];
        yield return order;
        for (var i = 1; i < order.Length;)
        {
            if (counters[i] < i)
            {
                var other = i % 2 == 0 ? 0 : counters[i];
                (order[other], order[i]) = (order[i], order[other]);
                yield return order;
                counters[i]++;
                i = 1;
            }
            else
            {
                counters[i++] = 0;
            }
        }
    }

    private static FolderOp[] Shuffled(IEnumerable<FolderOp> ops, Random random)
    {
        var copy = ops.ToArray();
        random.Shuffle(copy);
        return copy;
    }

    // ── The same operations, the same tree ─────────────────────────────────────

    [Fact]
    public void RandomSetsGiveOneTree_HoweverTheyArriveAndHoweverOftenRepeated()
    {
        for (var seed = 0; seed < 1000; seed++)
        {
            var random = new Random(seed);
            var ops = RandomOps(random);
            var expected = Everything(FolderTree.Build(ops));

            var again = Shuffled(ops.Concat(ops.Where(_ => random.Next(4) == 0)), random);
            Everything(FolderTree.Build(again)).Should().Be(expected, "seed {0}: the order and repeats of arrival", seed);

            var tree = FolderTree.Build(ops);
            var live = tree.Folders.Where(f => f.IsAlive).ToList();
            live.Select(f => f.Path).Should().OnlyHaveUniqueItems("seed {0}: no two live folders at one path", seed);
            live.All(f => f.Parent!.Parent == null || f.Parent.IsAlive).Should().BeTrue("seed {0}: nothing live below a deleted one", seed);
            foreach (var article in new[] { One, Two, Three, Four })
                if (tree.FolderOf(article) is { } folder)
                    folder.IsAlive.Should().BeTrue("seed {0}: an article is in a live folder or at the root", seed);
        }
    }

    [Fact]
    public void RandomSetsGiveTheSameArticlePlaces_WhenTheArticleOperationsComeOneByOne()
    {
        for (var seed = 0; seed < 3000; seed++)
        {
            var random = new Random(seed);
            var ops = RandomOps(random).Distinct().ToList();
            var later = Shuffled(ops.Where(o => o.Kind is FolderOpKind.Write or FolderOpKind.Lookup && random.Next(3) > 0), random);

            var history = FolderHistory.Build(ops.Except(later));
            foreach (var op in later) history.Add(op);

            var full = FolderTree.Build(ops);
            Seen(history.Tree, history.FolderOf, history.TrashPlaceOf).Should()
                .Be(Seen(full, full.FolderOf, full.TrashPlaceOf), "seed {0}: {1} added one by one", seed,
                    string.Join(", ", later.Select(o => $"{o.Kind}@{o.Version.LamportTs}")));
        }
    }

    private static List<FolderOp> RandomOps(Random random)
    {
        Guid[] nodes = [A, B, C];
        Guid[] folders = [F, G, H, S, T];
        Guid[] articles = [One, Two, Three, Four];
        string[] names = ["a", "b", "c"];
        string Path() => random.Next(3) == 0 ? $"/{names[random.Next(3)]}/{names[random.Next(3)]}" : "/" + names[random.Next(3)];
        // Versions are unique, as a node's Lamport times are. A row has 0 (a folder a write made) or a folder operation's.
        var versions = new HashSet<RowVersion>();
        RowVersion Next()
        {
            RowVersion version;
            do version = V(random.Next(1, 60), nodes[random.Next(3)]);
            while (!versions.Add(version));
            return version;
        }

        var ops = new List<FolderOp>();
        for (var i = random.Next(4, 30); i > 0; i--)
        {
            var folder = folders[random.Next(5)];
            var path = Path();
            var version = Next();
            // A folder somebody created, the one this operation derives, one an earlier write derived, or none.
            var named = random.Next(4) switch
            {
                0 => folder,
                1 => FolderTree.ImplicitId(path, version),
                2 => ops.Where(o => o.Kind == FolderOpKind.Write && o.Version.LamportTs < version.LamportTs)
                    .Select(o => (Guid?)FolderTree.ImplicitId(o.Path, o.Version)).LastOrDefault(),
                _ => (Guid?)null,
            };
            RowVersion? knew = random.Next(4) == 0 ? V(random.Next(1, (int)version.LamportTs + 1), nodes[random.Next(3)]) : null;
            ops.Add(random.Next(12) switch
            {
                0 or 1 => FolderOp.Create(folder, path, version),
                2 or 3 => FolderOp.Relocate(folder, path, Path(), version, (RelocateKind)random.Next(3)),
                4 => FolderOp.Delete(folder, path, version),
                5 => FolderOp.Lookup(articles[random.Next(4)], named, path, version),
                6 when random.Next(4) == 0 => FolderOp.Purge(folder, version),
                _ => FolderOp.Write(articles[random.Next(4)], named, path, version, knew),
            });
        }
        var ofFolders = ops.Where(o => o.Kind is FolderOpKind.Create or FolderOpKind.Relocate or FolderOpKind.Delete).Select(o => o.Version).ToList();
        for (var i = random.Next(3); i > 0; i--)
        {
            var version = ofFolders.Count > 0 && random.Next(2) == 0
                ? ofFolders[random.Next(ofFolders.Count)] : V(0, nodes[random.Next(3)]);
            ops.Add(FolderOp.Row(folders[random.Next(5)], Path(), version, random.Next(3) == 0));
        }
        if (random.Next(3) != 0) return ops;

        // A bank from before the history: a deleted and a live row of one path, a row newer than a deletion it is named by,
        // and what other nodes did to the live one, which they know by the key of its path only.
        var (deadRow, liveRow) = (Id(20), Id(21));
        var rowed = Next();
        ops.Add(FolderOp.Row(deadRow, "/a", Next(), deleted: true));
        ops.Add(FolderOp.Row(liveRow, "/a", rowed));
        ops.Add(FolderOp.Lookup(articles[random.Next(4)], random.Next(2) == 0 ? liveRow : deadRow, "/a",
            V(random.Next(1, (int)rowed.LamportTs + 1), nodes[random.Next(3)])));
        ops.Add(FolderOp.Relocate(Id(22), "/a", Path(), Next(), RelocateKind.Path) with { Key = FolderTree.RowKey("/a") });
        return ops;
    }

    /// <summary>What a person could see: the folders, where each article is, and each place in the trash.</summary>
    private static string Seen(FolderTree tree, Func<Guid, TreeFolder?> folderOf, Func<Guid, TreeFolder?> placeOf)
    {
        var folders = tree.Folders.Select(f => $"{f.Path}|{(f.IsAlive ? "A" : "D")}").Order(StringComparer.Ordinal);
        var articles = new[] { One, Two, Three, Four }.Select(a =>
            $"{folderOf(a)?.Path ?? "/"} ~ {(placeOf(a) is { } place ? place.Path + (place.IsAlive ? "" : " (deleted)") : "unknown")}");
        return string.Join('\n', folders.Concat(articles));
    }

    private static string Everything(FolderTree tree)
    {
        var folders = tree.Folders
            .Select(f => $"{f.Path}|{(f.IsAlive ? "A" : "D")}|{f.RowId}|{string.Join(',', f.Ids.Order())}|{f.Version.LamportTs}")
            .Order(StringComparer.Ordinal);
        var articles = new[] { One, Two, Three, Four }
            .Select(a => $"{tree.FolderOf(a)?.RowId}:{tree.TrashPlaceOf(a)?.RowId}:{Place(tree, a)}");
        return string.Join('\n', folders.Concat(articles));
    }
}
