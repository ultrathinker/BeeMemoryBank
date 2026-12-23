using BeeMemoryBank.Core.Interfaces;
using BeeMemoryBank.Core.Models;
using BeeMemoryBank.Core.Services;
using BeeMemoryBank.Embeddings;
using BeeMemoryBank.Search;
using BeeMemoryBank.Storage.Sqlite;

namespace BeeMemoryBank.Sync.Tests.Search;

/// <summary>What the keyword index and the vectors of one node must still say after restarts, foreign writes and failures.</summary>
public class SearchStateTests : SearchStateTestBase
{
    [Fact]
    public async Task Restart_WithDefaultSealThreshold_StillFindsEveryArticle()
    {
        for (var i = 0; i < 60; i++)
            await Write($"note {i}", $"body number {i} mentions marmalade");
        var first = Boot();
        await first.IndexAll();
        (await first.Indexed("marmalade")).Should().HaveCount(60);

        var second = Boot();
        (await second.Web("marmalade")).Should().HaveCount(60, "before the worker ran, the content search must not trust an empty index");
        await second.IndexAll();

        (await second.Indexed("marmalade")).Should().HaveCount(60);
    }

    [Fact]
    public async Task EditAppliedFromSync_IsFoundByItsNewWordAndNotByTheOldOne()
    {
        var article = await Write("note", "the original wordalpha");
        var process = Boot();
        await process.IndexAll();

        await ApplyEditFromElsewhere(article.Id, "the changed wordbeta");
        await process.IndexAll();

        (await process.Indexed("wordbeta")).Should().Equal(article.Id);
        (await process.Indexed("wordalpha")).Should().BeEmpty();
    }

    [Fact]
    public async Task EditAppliedFromAMirroredShare_IsFoundByItsNewWordAndNotByTheOldOne()
    {
        var scope = new CallerScopeHolder();
        var mirror = new RemoteEventApplier(new FolderRepository(Factory, scope), new ArticleRepository(Factory, scope), BodyRepo,
            NodeRepo, Clock, Session, scope, Factory);
        var sub = new RemoteSubscription { Id = Guid.NewGuid(), MountPath = "/shared" };
        var id = Guid.NewGuid();
        RemoteSnapshot Snapshot(string body, long version) => new("/theirs", [],
            [new RemoteSnapshotArticle(id, "note", "/theirs", body, version, DateTime.UtcNow, DateTime.UtcNow, "them")], version);

        await mirror.ApplySnapshotAsync(sub, Snapshot("the original wordalpha", 1));
        var process = Boot();
        await process.IndexAll();
        (await process.Indexed("wordalpha")).Should().HaveCount(1);

        await mirror.ApplySnapshotAsync(sub, Snapshot("the changed wordbeta", 2));
        await process.IndexAll();

        (await process.Indexed("wordbeta")).Should().HaveCount(1);
        (await process.Indexed("wordalpha")).Should().BeEmpty();
    }

    [Fact]
    public async Task ProtectedAndDeletedArticles_AreNotFoundByTheirFormerWords_AlsoAfterARestart()
    {
        var secret = await Write("diary", "the quokka lives here");
        var gone = await Write("scrap", "the numbat lives here");
        var later = await Write("journal", "the wombat lives here");
        var discarded = await Write("draft", "the dingo lives here");
        for (var i = 0; i < 3; i++) await Write($"filler {i}", "nothing of interest");
        // Every document seals its own segment, so that a restart brings it back from disk.
        var process = Boot(sealThreshold: 1);
        await process.IndexAll();
        process.Index.Lookup(Stem("quokka")).Should().Contain(secret.Id, "test setup");
        process.Index.Lookup(Stem("numbat")).Should().Contain(gone.Id, "test setup");

        await ArticleService.ProtectAsync(secret.Id, "passphrase-1", null);
        await ArticleService.DeleteAsync(gone.Id);
        await process.IndexAll();

        // The index itself, not only what a search lets through its filters.
        process.Index.Lookup(Stem("quokka")).Should().BeEmpty();
        process.Index.Lookup(Stem("numbat")).Should().BeEmpty();
        (await process.Web("quokka")).Should().BeEmpty();

        // Protected and deleted with nobody indexing: the next process loads their documents and has to take them out.
        await ArticleService.ProtectAsync(later.Id, "passphrase-1", null);
        await ArticleService.DeleteAsync(discarded.Id);
        var second = Boot(sealThreshold: 1);
        await second.Lifecycle.EnsureWarmStartedAsync(CancellationToken.None);
        second.Index.Lookup(Stem("wombat")).Should().Contain(later.Id, "test setup");
        second.Index.Lookup(Stem("dingo")).Should().Contain(discarded.Id, "test setup");
        await second.IndexAll();

        foreach (var word in new[] { "quokka", "numbat", "wombat", "dingo" })
        {
            second.Index.Lookup(Stem(word)).Should().BeEmpty();
            (await second.Web(word)).Should().BeEmpty();
        }
    }

    private static string Stem(string word) => new DefaultStemmer().Stem(new DefaultTokenizer().Tokenize(word).First());

    [Theory]
    [InlineData("before the worker ran")]
    [InlineData("after the worker cleared the vectors")]
    [InlineData("on a node that no longer makes vectors")]
    public async Task AProtectedArticle_IsNotReturnedByAnySearchOverVectors(string when)
    {
        var secret = await Write("diary", "the quokka lives here");
        await Write("plain", "the numbat lives there");
        var process = Boot();
        await process.EmbedAll();

        await ArticleService.ProtectAsync(secret.Id, "passphrase-1", null);
        if (when == "on a node that no longer makes vectors") await NodeRepo.SetCanGenerateEmbeddingsAsync(false);
        if (when != "before the worker ran") await process.EmbedAll();

        foreach (var mode in new[] { SearchMode.Semantic, SearchMode.Hybrid })
            (await process.NewHybrid().SearchAsync("quokka", mode)).Select(a => a.Id).Should().NotContain(secret.Id, $"{mode}, {when}");
        var projection = await process.NewProjection().ProjectQueryAsync("quokka");
        (await ArticleRepo.SearchByEmbeddingAsync(projection, 10)).Select(a => a.Id).Should().NotContain(secret.Id, when);
    }

    [Fact]
    public async Task EditMadeWhileTheArticleIsBeingIndexed_IsNotLost()
    {
        var article = await Write("note", "the first wordalpha");
        var process = Boot();
        process.Tokenizer.OnTokenize = text =>
        {
            if (!text.Contains("wordalpha")) return;
            process.Tokenizer.OnTokenize = null;
            ArticleService.UpdateAsync(article.Id, plaintext: "the second wordbeta").GetAwaiter().GetResult();
        };

        await process.IndexAll();

        (await process.Indexed("wordbeta")).Should().Equal(article.Id);
        (await process.Indexed("wordalpha")).Should().BeEmpty();
    }

    [Fact]
    public async Task EditMadeWhileTheVectorIsBeingComputed_IsNotLost()
    {
        var article = await Write("note", "the first wordalpha");
        var process = Boot();
        Generator.OnGenerate = text =>
        {
            if (!text.Contains("wordalpha")) return;
            Generator.OnGenerate = null;
            ArticleService.UpdateAsync(article.Id, plaintext: "the second text, much longer than the first one wordbeta").GetAwaiter().GetResult();
        };
        var computed = new List<string>();

        await process.EmbedAll();
        Generator.OnGenerate = computed.Add;
        await process.EmbedAll();

        Generator.Calls.Should().BeGreaterThanOrEqualTo(2, "the text written during the first computation needs a vector of its own");
    }

    [Fact]
    public async Task ArticlesThatAlwaysFail_DoNotBlockTheOthers()
    {
        for (var i = 0; i < 50; i++)
        {
            var broken = await Write($"broken {i}", "soon gone");
            await Execute("DELETE FROM tbl_article_body WHERE article_id = @id COLLATE NOCASE", new { id = broken.Id.ToString() });
        }
        var good = await Write("good", "the only marmalade");
        var process = Boot();

        await process.IndexAll();

        (await process.Indexed("marmalade")).Should().Equal(good.Id);
    }

    [Fact]
    public async Task ABacklog_IsWorkedThroughWithoutWaitingForTheNextInterval()
    {
        const int count = 2000;
        for (var i = 0; i < count; i++) await Write($"note {i}", "the word marmalade");
        var process = Boot(interval: TimeSpan.FromHours(1));

        await process.Indexer.StartAsync(CancellationToken.None);
        var deadline = DateTime.UtcNow.AddSeconds(60);
        while (await Waiting(process) > 0 && DateTime.UtcNow < deadline)
            await Task.Delay(200);
        await process.Indexer.StopAsync(CancellationToken.None);

        (await Waiting(process)).Should().Be(0, "40 batches follow one another; none waits for the next hour");
    }

    [Fact]
    public async Task SearchAnswers_SayHowManyArticlesAreWaiting()
    {
        for (var i = 0; i < 3; i++) await Write($"note {i}", "the word marmalade");
        var process = Boot();

        (await process.Search.SearchAsync("note")).IndexPending.Should().Be(3);
        (await process.Search.SearchWebContentAsync("marmalade")).IndexPending.Should().Be(3);
        await process.IndexAll();

        (await process.Search.SearchAsync("note")).IndexPending.Should().Be(0);
        (await process.Search.SearchWebContentAsync("marmalade")).IndexPending.Should().Be(0);
    }

    [Fact]
    public async Task ACallerWithFolderRules_IsToldThatTheIndexIsBuilding_AndNotHowManyArticlesWait()
    {
        for (var i = 0; i < 3; i++) await Write($"note {i}", "the word marmalade");
        var process = Boot();
        var search = process.Search; // one query cache for every caller below
        (await search.SearchAsync("note")).IndexPending.Should().Be(3);
        (await search.SearchWebContentAsync("marmalade")).IndexPending.Should().Be(3);

        ICallerScope[] narrowed =
        [
            new HttpCallerScope(isSuperadmin: false, denyPaths: [], allowPaths: ["/open"]),
            new HttpCallerScope(isSuperadmin: false, denyPaths: ["/closed"], allowPaths: []),
        ];
        foreach (var caller in narrowed)
        {
            process.Scope.Scope = caller;
            foreach (var answer in new[]
            {
                await search.SearchAsync("note"), await search.SearchWebContentAsync("marmalade"),
                await search.SearchWithContentAsync("marmalade"),
            })
            {
                answer.IndexBuilding.Should().BeTrue();
                answer.IndexPending.Should().BeNull("the number counts articles of folders this caller cannot see");
            }
        }

        process.Scope.Scope = SystemCallerScope.Instance;
        await process.IndexAll();
        process.Scope.Scope = narrowed[0];
        (await process.Search.SearchAsync("note")).IndexBuilding.Should().BeFalse();
    }

    [Fact]
    public async Task AnAnswerThatDidNotUseTheIndex_StillSaysThatItIsBehind()
    {
        for (var i = 0; i < 3; i++) await Write($"note {i}", "the word marmalade");
        var process = Boot();

        (await process.Search.SearchWithContentAsync("marmalade")).IndexPending.Should().Be(3, "a linear scan");
        Session.Lock();
        (await process.Search.SearchWithContentAsync("marmalade")).IndexPending.Should().Be(3, "a locked session");
        (await process.Search.SearchWebContentAsync("marmalade")).IndexPending.Should().Be(3, "a locked session");
    }

    [Fact]
    public async Task ANewTitleOrTag_MovesTheMarkAndRecomputesNothing()
    {
        var article = await Write("note", "the unchanged wordalpha");
        var process = Boot(sealThreshold: 1);
        await process.IndexAll();
        await process.EmbedAll();
        var seals = process.Index.SealCount;
        var embedded = new List<string>();
        Generator.OnGenerate = text => { if (text.Contains("wordalpha")) embedded.Add(text); };

        await ArticleService.UpdateAsync(article.Id, title: "another title");
        await ArticleService.UpdateAsync(article.Id, tags: ["a-tag"]);
        (await Waiting(process)).Should().Be(1, "the version moved");
        await process.IndexAll();
        await process.EmbedAll();

        embedded.Should().BeEmpty("the text is the one the vector was computed from");
        process.Index.SealCount.Should().Be(seals, "and the one the index holds");
        (await Waiting(process)).Should().Be(0);
        (await ArticleRepo.GetEmbeddingPendingAsync(Generator.Version, 10)).Should().BeEmpty();
    }

    [Fact]
    public async Task AVersionThatGoesBack_AndAnotherSpellingOfTheNodeId_AreComparedRight()
    {
        var article = await Write("note", "the word marmalade");
        var process = Boot();
        await process.IndexAll();

        await Execute("UPDATE tbl_article SET source_node_id = upper(source_node_id)");
        (await Waiting(process)).Should().Be(0, "the same node, written in another case");

        await Execute("UPDATE tbl_article SET lamport_ts = lamport_ts - 1");
        (await Waiting(process)).Should().Be(1, "a network restore takes numbers back: not equal, not only greater");

        await process.IndexAll();
        await Execute("UPDATE tbl_article SET source_node_id = NULL");
        (await Waiting(process)).Should().Be(1);
        await process.IndexAll();
        (await Waiting(process)).Should().Be(0);
    }

    [Fact]
    public async Task ANewMatrixOrModel_RecomputesTheVectorsByItself()
    {
        await Write("note", "the word marmalade");
        var process = Boot();
        await process.EmbedAll();
        var calls = Generator.Calls;

        Generator.Version = "probe-v2";
        await process.EmbedAll();
        Generator.Calls.Should().BeGreaterThan(calls, "another model");

        calls = Generator.Calls;
        await Execute("DELETE FROM tbl_projection_matrix");
        await process.EmbedAll();
        Generator.Calls.Should().BeGreaterThan(calls, "another matrix");
    }

    [Fact]
    public async Task VectorsThatAlwaysFail_DoNotBlockTheOthers()
    {
        for (var i = 0; i < 50; i++)
        {
            var broken = await Write($"broken {i}", "soon gone");
            await Execute("DELETE FROM tbl_article_body WHERE article_id = @id COLLATE NOCASE", new { id = broken.Id.ToString() });
        }
        var good = await Write("good", "the only marmalade");
        await Execute("UPDATE tbl_article SET updated_at = '2000-01-01T00:00:00.0000000Z' WHERE id = @id COLLATE NOCASE",
            new { id = good.Id.ToString() });
        var process = Boot();

        await process.EmbedAll();

        (await ArticleRepo.GetByIdAsync(good.Id))!.EmbeddingPending.Should().BeFalse("the oldest of 51 is in the second batch");
    }

    [Fact]
    public async Task ADatabaseReplacedUnderTheProcess_IsReadAgain()
    {
        await Write("note", "the word marmalade");
        var process = Boot(sealThreshold: 1);
        await process.IndexAll();

        process.Lifecycle.ResetAfterDatabaseReplaced();

        (await process.Indexed("marmalade")).Should().BeEmpty("the index belonged to the database that is gone");
        (await process.Web("marmalade")).Should().HaveCount(1, "until then the content search reads the bodies");
        await process.IndexAll();
        (await process.Indexed("marmalade")).Should().HaveCount(1);
    }

    [Fact]
    public async Task AWarmStartCutShortByALock_IsMadeAgain()
    {
        await Write("note", "the word marmalade");
        await Boot(sealThreshold: 1).IndexAll();
        var second = Boot(sealThreshold: 1);

        Session.Lock();
        await second.Lifecycle.Awaiting(l => l.EnsureWarmStartedAsync()).Should().ThrowAsync<InvalidOperationException>();
        (await Session.UnlockAsync(Password)).Should().BeTrue();
        await second.Lifecycle.EnsureWarmStartedAsync();

        (await second.Indexed("marmalade")).Should().HaveCount(1, "the saved segment is loaded on the second try");
        second.Index.SealCount.Should().Be(0, "nothing was rebuilt");
    }

    [Fact]
    public async Task ARebuild_IndexesEveryArticleAgain()
    {
        for (var i = 0; i < 3; i++) await Write($"note {i}", "the word marmalade");
        var process = Boot(sealThreshold: 1);
        await process.IndexAll();

        (await process.Indexer.RebuildAsync(CancellationToken.None)).Should().Be(3);

        (await process.Indexed("marmalade")).Should().BeEmpty();
        await process.IndexAll();
        (await process.Indexed("marmalade")).Should().HaveCount(3);
    }

    // Ids are written in capitals; a row that came from elsewhere may hold its id in small letters.
    private Task SmallLetterArticleIds() =>
        Execute("PRAGMA foreign_keys = OFF; UPDATE tbl_article SET id = lower(id); PRAGMA foreign_keys = ON;");

    [Fact]
    public async Task AnArticleRowWithAnIdInSmallLetters_IsIndexedOnce_AndStaysInTheIndex()
    {
        var article = await Write("note", "the word marmalade");
        await SmallLetterArticleIds();
        var process = Boot(sealThreshold: 1);

        await process.Indexer.ProcessPendingAsync(CancellationToken.None);
        await process.Embedder.ProcessPendingAsync(CancellationToken.None);
        var (seals, vectors) = (process.Index.SealCount, Generator.Calls);
        await process.Indexer.ProcessPendingAsync(CancellationToken.None);
        await process.Embedder.ProcessPendingAsync(CancellationToken.None);

        process.Index.GetLiveDocumentIds().Should().Equal([article.Id], "it is not taken for an article that is gone");
        (await ArticleRepo.GetIndexPendingAsync(process.Index.Generation, 10)).Should().BeEmpty("its mark is found");
        (await ArticleRepo.GetEmbeddingPendingAsync(Generator.Version, 10)).Should().BeEmpty();
        (await Scalar<long>("SELECT COALESCE(length(embedding_projection), 0) FROM tbl_article")).Should().BePositive("and the vector is in the row");
        (process.Index.SealCount, Generator.Calls).Should().Be((seals, vectors), "nothing is done a second time");
    }

    [Fact]
    public async Task ADocumentLoadedFromDisk_ForARowWithAnIdInSmallLetters_IsKept()
    {
        var article = await Write("note", "the word marmalade");
        await Boot(sealThreshold: 1).IndexAll();
        await Execute("DELETE FROM tbl_search_state");
        await SmallLetterArticleIds();
        var second = Boot(sealThreshold: 1);

        await second.Indexer.ProcessPendingAsync(CancellationToken.None);

        second.Index.GetLiveDocumentIds().Should().Equal([article.Id]);
        (await Scalar<long>("SELECT COUNT(*) FROM tbl_search_state")).Should().Be(1);
    }

    private Task<int> Waiting(SearchProcess process) => ArticleRepo.CountIndexPendingUnscopedAsync(process.Index.Generation);

    /// <summary>A newer edit of the same article made on another node and applied the way sync applies it: the applier flags nothing.</summary>
    private async Task ApplyEditFromElsewhere(Guid id, string body)
    {
        var other = new OtherNode();
        await other.InitializeAsync();
        await other.InitService.InitializeAsync("admin", "Other", "otherPassword1!");
        (await other.Session.UnlockAsync("otherPassword1!")).Should().BeTrue();
        var identity = (await other.NodeRepo.GetAsync())!;
        await WhitelistRepo.CreateAsync(new WhitelistEntry
        {
            NodeId = identity.NodeId, DisplayName = identity.DisplayName, Ed25519PublicKey = identity.Ed25519PublicKey,
            Status = "A", CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow,
        });

        var article = (await ArticleRepo.GetByIdAsync(id))!;
        article.LamportTs += 100;
        var articleDek = BeeMemoryBank.Crypto.DekManager.GenerateArticleDek();
        var (ciphertext, iv, encryptedDek, dekIv) =
            BeeMemoryBank.Crypto.EnvelopeFraming.Article.SealText(id, body, articleDek, Session.GetMasterDek());
        await other.EventLogger.LogUpdateAsync(article,
            new EncryptedArticleBody { ArticleId = id, Ciphertext = ciphertext, IV = iv, EncryptedDek = encryptedDek, DekIV = dekIv }, []);
        var evt = (await other.EventLogRepo.GetAfterSequenceAsync(0, 100)).Single(e => e.ArticleId == id);
        await ApplyFromAsync(other, evt);
        (await ArticleService.GetContentAsync(id)).Should().Be(body, "the edit has to be applied for the test to mean anything");
        await other.DisposeAsync();
    }

    private sealed class OtherNode : SyncTestFixture { }
}
