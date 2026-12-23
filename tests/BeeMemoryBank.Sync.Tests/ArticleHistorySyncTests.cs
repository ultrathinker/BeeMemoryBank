using BeeMemoryBank.Core.Models;
using BeeMemoryBank.Core.Services;
using BeeMemoryBank.Crypto;
using BeeMemoryBank.Storage.Sqlite;
using Dapper;

namespace BeeMemoryBank.Sync.Tests;

/// <summary>
/// What an article's history keeps when edits arrive from another node, and what it must not keep once the article
/// is password protected. Two nodes that share one master key, as a joined pair does.
/// </summary>
public class ArticleHistorySyncTests : IAsyncLifetime
{
    private sealed class Node : SyncTestFixture;

    private Node _a = null!;
    private Node _b = null!;
    private long _sentFromA;
    private long _sentFromB;

    public async Task InitializeAsync()
    {
        _a = new Node();
        await _a.InitializeAsync();
        await _a.InitService.InitializeAsync("admin", "NodeA", "passwordA");
        await _a.Session.UnlockAsync("passwordA");

        _b = new Node();
        await _b.InitializeAsync();
        await _b.InitService.InitializeAsync("admin", "NodeB", "passwordB");
        await _b.Session.UnlockAsync("passwordB");
        await ShareMasterKeyAsync(_a, _b);

        await TrustAsync(_b, _a);
        await TrustAsync(_a, _b);
    }

    public async Task DisposeAsync()
    {
        await _a.DisposeAsync();
        await _b.DisposeAsync();
    }

    private static async Task ShareMasterKeyAsync(Node from, Node to)
    {
        var mine = to.Session.GetMasterDek();
        var theirs = from.Session.GetMasterDek();
        var identity = (await to.NodeRepo.GetAsync())!;
        var seed = NodeIdentityVault.GetDecryptedPrivateKey(
            identity.Ed25519PrivateKey, identity.Ed25519PrivateKeyIV, identity.Ed25519PrivateKeyV, identity.NodeId, mine);
        var (wrapped, iv) = NodeIdentityVault.EncryptPrivateKey(seed, theirs, identity.NodeId);
        using var conn = to.Factory.CreateConnection();
        await conn.ExecuteAsync("UPDATE tbl_node_identity SET ed25519_private_key = @wrapped, ed25519_private_key_iv = @iv, ed25519_private_key_v = 1",
            new { wrapped, iv });
        to.Session.UnlockWithDek(theirs);
    }

    private static async Task TrustAsync(Node owner, Node peer)
    {
        var identity = (await peer.NodeRepo.GetAsync())!;
        await owner.WhitelistRepo.CreateAsync(new WhitelistEntry
        {
            NodeId = identity.NodeId,
            DisplayName = identity.DisplayName,
            Ed25519PublicKey = identity.Ed25519PublicKey,
            IsSuperadmin = true,
            Status = "A",
            CreatedAt = DateTime.UtcNow,
            UpdatedAt = DateTime.UtcNow
        });
    }

    private async Task<List<SyncEvent>> NewEventsAsync(Node from)
    {
        var since = from == _a ? _sentFromA : _sentFromB;
        var all = await from.EventLogRepo.GetAfterSequenceAsync(since);
        var own = (await from.NodeRepo.GetAsync())!.NodeId;
        if (all.Count > 0)
        {
            var last = all.Max(e => e.SequenceNum);
            if (from == _a) _sentFromA = last; else _sentFromB = last;
        }
        return all.Where(e => e.NodeId == own).ToList();
    }

    private async Task SendAsync(Node from, Node to, IEnumerable<SyncEvent>? events = null)
    {
        foreach (var evt in events ?? await NewEventsAsync(from))
            await to.ApplyFromAsync(from, evt);
    }

    private static ArticleVersionRepository Versions(Node node) =>
        new(node.Factory, new CallerScopeHolder { Scope = SystemCallerScope.Instance });

    private static async Task<List<string>> HistoryTextsAsync(Node node, Guid articleId)
    {
        var texts = new List<string>();
        var versions = Versions(node);
        foreach (var row in await versions.GetByArticleIdAsync(articleId))
            texts.Add(node.ArticleService.DecryptVersionContent((await versions.GetAsync(articleId, row.VersionNumber))!));
        return texts;
    }

    private static async Task<int> CountAsync(Node node, string table, Guid articleId)
    {
        using var conn = node.Factory.CreateConnection();
        return await conn.ExecuteScalarAsync<int>($"SELECT COUNT(*) FROM {table} WHERE article_id = @articleId", new { articleId });
    }

    private async Task<Guid> ArticleOnBothAsync(string text)
    {
        var article = await _a.ArticleService.CreateAsync("Shared", "/Notes", [], text);
        await SendAsync(_a, _b);
        return article.Id;
    }

    [Fact]
    public async Task TextReplacedByAnEditFromAnotherNode_IsInHistory()
    {
        var id = await ArticleOnBothAsync("first text");

        await _a.ArticleService.UpdateAsync(id, plaintext: "second text");
        await SendAsync(_a, _b);

        (await HistoryTextsAsync(_b, id)).Should().Equal("first text");
    }

    [Fact]
    public async Task ParallelEdits_BothTextsAreReachableOnTheReceiver()
    {
        var id = await ArticleOnBothAsync("base");

        await _a.ArticleService.UpdateAsync(id, plaintext: "written on A");
        await _b.ArticleService.UpdateAsync(id, plaintext: "written on B");
        await SendAsync(_a, _b);

        var reachable = await HistoryTextsAsync(_b, id);
        reachable.Add(await _b.ArticleService.GetContentAsync(id));
        reachable.Should().Contain("written on A").And.Contain("written on B").And.Contain("base");
    }

    [Fact]
    public async Task ProtectionArrivingFromAnotherNode_LeavesNoReadableTextBehind()
    {
        var id = await ArticleOnBothAsync("secret text");
        await _b.ArticleService.UpdateAsync(id, plaintext: "secret text, edited on B");
        await SendAsync(_b, _a);
        (await CountAsync(_b, "tbl_article_version", id)).Should().BePositive("B's own edit left a version");

        await _a.ArticleService.ProtectAsync(id, "pass-1234", "hint");
        await SendAsync(_a, _b);

        (await _b.ArticleRepo.GetByIdAsync(id))!.Protected.Should().BeTrue();
        (await CountAsync(_b, "tbl_article_version", id)).Should().Be(0);
        (await CountAsync(_b, "tbl_conflict_version", id)).Should().Be(0);
    }

    [Fact]
    public async Task PassphraseChangeArrivingFromAnotherNode_DropsTheHistoryUnderTheOldOne()
    {
        var id = await ArticleOnBothAsync("secret text");
        await _a.ArticleService.ProtectAsync(id, "old-pass", null);
        await SendAsync(_a, _b);
        await _b.ArticleService.UpdateProtectedContentAsync(id, "edited on B", "old-pass");
        await SendAsync(_b, _a);
        (await CountAsync(_b, "tbl_article_version", id)).Should().BePositive("B's own edit left a version");

        await _a.ArticleService.ChangePassphraseAsync(id, "old-pass", "new-pass", null);
        await SendAsync(_a, _b);

        (await CountAsync(_b, "tbl_article_version", id)).Should().Be(0);
        (await CountAsync(_b, "tbl_conflict_version", id)).Should().Be(0);
    }

    [Fact]
    public async Task OrdinaryEditOfAProtectedArticle_KeepsItsHistory()
    {
        var id = await ArticleOnBothAsync("secret text");
        await _a.ArticleService.ProtectAsync(id, "pass-1234", null);
        await SendAsync(_a, _b);
        await _b.ArticleService.UpdateProtectedContentAsync(id, "edited on B", "pass-1234");
        await SendAsync(_b, _a);

        await _a.ArticleService.UpdateProtectedContentAsync(id, "edited on A", "pass-1234");
        await SendAsync(_a, _b);

        (await CountAsync(_b, "tbl_article_version", id)).Should().BeGreaterThanOrEqualTo(1, "an edit is not a change of protection");
    }

    [Fact]
    public async Task ArticleThatArrivedLate_IsFoundByUpdatedAfter_ThoughItWasWrittenEarlier()
    {
        var article = await _a.ArticleService.CreateAsync("Late", "/Notes", [], "written before the mark");
        await Task.Delay(20);
        var mark = DateTime.UtcNow;
        await Task.Delay(20);

        await SendAsync(_a, _b);

        var found = await _b.ArticleRepo.ListAsync(updatedAfter: mark);
        found.Select(a => a.Id).Should().Contain(article.Id);
    }

    [Fact]
    public async Task TheChangedTimeIsACursor_NothingIsSeenTwice_AndAClockSetBackHidesNothing()
    {
        var id = await ArticleOnBothAsync("first");
        var cursor = (await _b.ArticleRepo.GetByIdAsync(id))!.ChangedAt!.Value;
        (await _b.ArticleRepo.ListAsync(updatedAfter: cursor)).Should().BeEmpty("nothing changed after the last change");
        (await _b.ArticleRepo.ListAsync(updatedAfter: cursor.AddMilliseconds(-1))).Should().ContainSingle();

        // The node's clock was ahead when it saw that change and has been set right since.
        var ahead = cursor.AddDays(1);
        using (var conn = _b.Factory.CreateConnection())
            await conn.ExecuteAsync("UPDATE tbl_article SET changed_at = @ahead WHERE id = @id", new { ahead, id });
        await _a.ArticleService.UpdateAsync(id, plaintext: "second");
        await SendAsync(_a, _b);

        (await _b.ArticleRepo.ListAsync(updatedAfter: ahead)).Select(a => a.Id).Should().Contain(id);
    }

    private static async Task<List<string?>> KindsAsync(Node node, Guid articleId) =>
        (await Versions(node).GetByArticleIdAsync(articleId)).Select(v => v.ReplacedKind).ToList();

    [Fact]
    public async Task AnEditMadeOnTopOfOurText_IsNotCalledAConflict()
    {
        var id = await ArticleOnBothAsync("one");
        await _a.ArticleService.UpdateAsync(id, plaintext: "two");
        await SendAsync(_a, _b);
        await _b.ArticleService.UpdateAsync(id, plaintext: "three");
        await SendAsync(_b, _a);
        await _a.ArticleService.UpdateAsync(id, plaintext: "four");
        await SendAsync(_a, _b);

        (await KindsAsync(_b, id)).Should().Equal("replaced", null, "replaced");
    }

    [Fact]
    public async Task ParallelEdits_AreMarkedAsAConflict_OnBothNodes()
    {
        var id = await ArticleOnBothAsync("base");
        await _a.ArticleService.UpdateAsync(id, plaintext: "written on A");
        await _b.ArticleService.UpdateAsync(id, plaintext: "written on B");

        await SendAsync(_a, _b);
        await SendAsync(_b, _a);

        foreach (var node in new[] { _a, _b })
            (await KindsAsync(node, id)).Where(k => k != null).Should().ContainSingle()
                .Which.Should().StartWith("conflict");
        (await _a.ArticleService.GetContentAsync(id)).Should().Be(await _b.ArticleService.GetContentAsync(id));
    }

    [Fact]
    public async Task AnEventOfAnOlderRelease_IsNotCalledAConflict()
    {
        var id = await ArticleOnBothAsync("base");
        await _a.ArticleService.UpdateAsync(id, plaintext: "written on A");
        await _b.ArticleService.UpdateAsync(id, plaintext: "written on B");

        var events = await NewEventsAsync(_a);
        foreach (var evt in events) await ResignWithoutNewMembersAsync(_a, evt);
        await SendAsync(_a, _b, events);

        (await KindsAsync(_b, id)).Where(k => k != null).Should().ContainSingle()
            .Which.Should().StartWith("unknown");
    }

    // The event as release 2.12 writes it: the same members, none of the new ones, signed by its author.
    private static async Task ResignWithoutNewMembersAsync(Node author, SyncEvent evt)
    {
        var payload = System.Text.Json.Nodes.JsonNode.Parse(evt.Payload)!.AsObject();
        payload.Remove("base_version");
        payload.Remove("protection_reset");
        evt.Payload = payload.ToJsonString();
        var identity = (await author.NodeRepo.GetAsync())!;
        var seed = NodeIdentityVault.GetDecryptedPrivateKey(identity.Ed25519PrivateKey, identity.Ed25519PrivateKeyIV,
            identity.Ed25519PrivateKeyV, identity.NodeId, author.Session.GetMasterDek());
        evt.Signature = Ed25519Signer.Sign(seed, EventSignature.BuildPayload(evt));
    }

    // What a node of release 2.12 does with the new members: it reads the payload into a record without them.
    private sealed record PayloadOfRelease212(
        [property: System.Text.Json.Serialization.JsonPropertyName("title")] string Title,
        [property: System.Text.Json.Serialization.JsonPropertyName("tree_path")] string TreePath,
        [property: System.Text.Json.Serialization.JsonPropertyName("protected")] bool? Protected = null);

    [Fact]
    public async Task AnOlderReceiver_ReadsAnEventWithTheNewMembers()
    {
        var id = await ArticleOnBothAsync("base");
        await _a.ArticleService.ProtectAsync(id, "pass-1234", null);
        var evt = (await NewEventsAsync(_a)).Single(e => e.EventType == EventTypes.ArticleUpdate);

        evt.Payload.Should().Contain("\"base_version\"").And.Contain("\"protection_reset\"");
        var old = System.Text.Json.JsonSerializer.Deserialize<PayloadOfRelease212>(evt.Payload)!;

        old.Title.Should().Be("Shared");
        old.Protected.Should().BeTrue();
    }

    [Fact]
    public async Task ADiffSinceAMark_SeesAnEditThatArrivedBySync()
    {
        var id = await ArticleOnBothAsync("before the mark");
        await _a.ArticleService.UpdateAsync(id, plaintext: "written elsewhere, before the mark");
        await Task.Delay(20);
        var mark = DateTime.UtcNow;
        await Task.Delay(20);

        await SendAsync(_a, _b);

        var baseline = await Versions(_b).GetEarliestAfterAsync(id, mark);
        baseline.Should().NotBeNull();
        _b.ArticleService.DecryptVersionContent(baseline!).Should().Be("before the mark");
        var changedAt = (await _b.ArticleRepo.GetByIdAsync(id))!.ChangedAt;
        (await Versions(_b).GetEarliestAfterAsync(id, changedAt!.Value)).Should().BeNull("nothing changed after the change itself");
    }

    [Fact]
    public async Task ReadableTextLeftBesideAProtectedArticle_IsRemovedAfterUnlock_SealedTextStays()
    {
        var id = await ArticleOnBothAsync("once readable");
        await _a.ArticleService.UpdateAsync(id, plaintext: "readable, second");
        await SendAsync(_a, _b);
        // What an older release leaves: the article turns protected and the history of the receiver stays.
        using (var conn = _b.Factory.CreateConnection())
            await conn.ExecuteAsync("UPDATE tbl_article SET protected = 1 WHERE id = @id", new { id });
        var sealedBlob = ProtectedContentCodec.Wrap("sealed", "pass-1234");
        await AddSealedHistoryRowAsync(_b, id, sealedBlob);
        (await CountAsync(_b, "tbl_article_version", id)).Should().Be(2);

        var removed = await ProtectedHistoryCleanup.RunAsync(new ConflictVersionRepository(_b.Factory), _b.Session);
        var again = await ProtectedHistoryCleanup.RunAsync(new ConflictVersionRepository(_b.Factory), _b.Session);

        removed.Should().Be(2, "one history row and one conflict copy held readable text");
        again.Should().Be(0);
        (await HistoryTextsAsync(_b, id)).Should().Equal(sealedBlob);
        (await CountAsync(_b, "tbl_conflict_version", id)).Should().Be(0);
    }

    [Fact]
    public async Task ADamagedRowDoesNotStopTheCleanup_AndACheckedArticleIsNotOpenedAgain()
    {
        var damaged = await ArticleOnBothAsync("first");
        var other = await ArticleOnBothAsync("second");
        foreach (var id in new[] { damaged, other })
        {
            await _a.ArticleService.UpdateAsync(id, plaintext: "readable");
            await SendAsync(_a, _b);
        }
        using (var conn = _b.Factory.CreateConnection())
        {
            await conn.ExecuteAsync("UPDATE tbl_article SET protected = 1 WHERE id IN (@damaged, @other)", new { damaged, other });
            await conn.ExecuteAsync("UPDATE tbl_article_version SET iv = x'0102030405060708' WHERE article_id = @damaged", new { damaged });
        }
        var history = new ConflictVersionRepository(_b.Factory);

        await ProtectedHistoryCleanup.RunAsync(history, _b.Session);

        (await CountAsync(_b, "tbl_article_version", other)).Should().Be(0, "the damaged row of another article is no reason to stop");
        (await history.ListProtectedToCheckAsync(10)).Should().BeEmpty("both were checked, so the next unlock opens nothing");
    }

    private static async Task AddSealedHistoryRowAsync(Node node, Guid articleId, string sealedBlob)
    {
        var own = (await node.BodyRepo.GetByArticleIdAsync(articleId))!;
        var master = node.Session.GetMasterDek();
        var dek = EnvelopeFraming.Article.UnwrapDek(articleId, own.EncryptedDek, own.DekIV, master);
        var (ciphertext, iv, wrapped, dekIv) = EnvelopeFraming.Article.SealText(articleId, sealedBlob, dek, master);
        using var conn = node.Factory.CreateConnection();
        using var tx = conn.BeginTransaction();
        await new ConflictVersionRepository(node.Factory).AddReplacedTextAsync(new ReplacedText(
            articleId, "Shared", "/Notes", ciphertext, iv, wrapped, dekIv, null, DateTime.UtcNow, ReplacedKind.Unknown), tx);
        tx.Commit();
    }

    [Fact]
    public async Task HistoryStaysWithinFiftyVersionsUnderManySyncedEdits()
    {
        var id = await ArticleOnBothAsync("v0");
        for (var i = 1; i <= 60; i++)
            await _a.ArticleService.UpdateAsync(id, plaintext: $"v{i}");
        await SendAsync(_a, _b);

        (await CountAsync(_b, "tbl_article_version", id)).Should().Be(50);
        (await HistoryTextsAsync(_b, id))[0].Should().Be("v59");
    }
}
