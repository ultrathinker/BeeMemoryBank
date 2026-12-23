using BeeMemoryBank.Core.Interfaces;
using BeeMemoryBank.Core.Models;
using BeeMemoryBank.Core.Services;
using BeeMemoryBank.Crypto;
using BeeMemoryBank.Storage.Sqlite;
using Dapper;

namespace BeeMemoryBank.Core.Tests;

/// <summary>What a poll of a folder mirrored from another node does to the local copy.</summary>
public class RemoteMirrorApplyTests : TestFixture
{
    private static readonly DateTime Written = new(2026, 3, 1, 10, 0, 0, DateTimeKind.Utc);
    private readonly RemoteSubscription _subscription = new() { Id = Guid.NewGuid(), MountPath = "/Shared" };
    private readonly Guid _folder = Guid.NewGuid();
    private readonly Guid _subFolder = Guid.NewGuid();
    private readonly Guid _article = Guid.NewGuid();
    private CountingBodyRepository _bodies = null!;

    public override async Task InitializeAsync()
    {
        await base.InitializeAsync();
        await InitService.InitializeAsync("admin", "TestNode", "password");
        await Session.UnlockAsync("password");
        _bodies = new CountingBodyRepository(new ArticleBodyRepository(Factory));
    }

    private RemoteEventApplier Mirror(IArticleRepository? articles = null) => new(FolderRepo, articles ?? ArticleRepo, _bodies,
        new NodeIdentityRepository(Factory), new NullLamportClock(), Session, ScopeHolder, Factory);

    private RemoteSnapshot Snapshot(string? content, string title = "Note", string path = "/Team", int minute = 0, long number = 5,
        params Guid[] more) => new("/Team",
        [
            new RemoteSnapshotFolder(_folder, "/Team", "Team", null, 1, Written, Written),
            new RemoteSnapshotFolder(_subFolder, "/Team/Sub", "Sub", "/Team", 1, Written, Written)
        ],
        [
            new RemoteSnapshotArticle(_article, title, path, content, number, Written, Written.AddMinutes(minute), null),
            .. more.Select(id => new RemoteSnapshotArticle(id, "Unread", "/Team", null, 1, Written, Written, null))
        ], number);

    private async Task<List<Article>> MirroredAsync() =>
        await ScopeHolder.RunAsSystemAsync(async () =>
            (await ArticleRepo.ListAsync()).Where(a => a.RemoteSubscriptionId == _subscription.Id).ToList());

    private Task<string> TextAsync(Article article) => ArticleService.GetContentAsync(article.Id);

    [Fact]
    public async Task AnEditOfTheOwnerWithTheSameNumber_ReachesTheMirror_AndMovesTheLocalVersion()
    {
        await Mirror().ApplySnapshotAsync(_subscription, Snapshot("written on one of the owner's nodes"));
        var first = (await MirroredAsync()).Single();

        // Another of the owner's nodes wrote at the same time and won there: other text, the same number.
        await Mirror().ApplySnapshotAsync(_subscription, Snapshot("written on another of them", minute: 1));
        var second = (await MirroredAsync()).Single();

        (await TextAsync(second)).Should().Be("written on another of them");
        ArticleVersionToken.Of(second).Should().NotBe(ArticleVersionToken.Of(first), "the text a reader holds is no longer current");
    }

    [Fact]
    public async Task APollThatBringsNothingNew_OpensNoBody_AndChangesNoVersion()
    {
        await Mirror().ApplySnapshotAsync(_subscription, Snapshot("text"));
        var before = (await MirroredAsync()).Single();
        _bodies.Reads = 0;

        await Mirror().ApplySnapshotAsync(_subscription, Snapshot("text"));

        _bodies.Reads.Should().Be(0, "a poll of an unchanged share decrypts nothing");
        ArticleVersionToken.Of((await MirroredAsync()).Single()).Should().Be(ArticleVersionToken.Of(before));
    }

    [Fact]
    public async Task AnArticleTheOwnerCouldNotRead_KeepsItsTextAndVersion_AndNoEmptyOneAppears()
    {
        var secret = ProtectedContentCodec.Wrap("kept", "article-password");
        await Mirror().ApplySnapshotAsync(_subscription, Snapshot(secret));
        var before = (await MirroredAsync()).Single();

        await Mirror().ApplySnapshotAsync(_subscription, Snapshot(null, title: "Renamed", minute: 1, number: 6, more: Guid.NewGuid()));

        var after = (await MirroredAsync()).Single();
        (await TextAsync(after)).Should().Be(secret);
        after.Protected.Should().BeTrue();
        ArticleVersionToken.Of(after).Should().Be(ArticleVersionToken.Of(before));

        await Mirror().ApplySnapshotAsync(_subscription, Snapshot("readable again", title: "Renamed", minute: 1, number: 6));

        var caughtUp = (await MirroredAsync()).Single();
        caughtUp.Title.Should().Be("Renamed");
        (await TextAsync(caughtUp)).Should().Be("readable again");
    }

    [Fact]
    public async Task APollCutShort_LeavesTheCopyWhole_AndTheNextOneDoesAllOfIt()
    {
        await Mirror().ApplySnapshotAsync(_subscription, Snapshot("before"));
        var before = (await MirroredAsync()).Single();
        var won = Snapshot(ProtectedContentCodec.Wrap("after", "article-password"), minute: 1);

        var cut = () => Mirror(new FailingMirrorWrite(Factory, ScopeHolder)).ApplySnapshotAsync(_subscription, won);
        await cut.Should().ThrowAsync<InvalidOperationException>();

        var between = (await MirroredAsync()).Single();
        (await TextAsync(between)).Should().Be("before", "the body is not written without its row");

        await Mirror().ApplySnapshotAsync(_subscription, won);
        var after = (await MirroredAsync()).Single();
        after.Protected.Should().BeTrue();
        ArticleVersionToken.Of(after).Should().NotBe(ArticleVersionToken.Of(before));
    }

    [Fact]
    public async Task AnArticleTheOwnerMoved_MovesInTheMirror_Once()
    {
        await Mirror().ApplySnapshotAsync(_subscription, Snapshot("text"));

        await Mirror().ApplySnapshotAsync(_subscription, Snapshot("text", path: "/Team/Sub"));
        var moved = (await MirroredAsync()).Single();
        moved.TreePath.Should().Be("/Shared/Sub");

        _bodies.Reads = 0;
        await Mirror().ApplySnapshotAsync(_subscription, Snapshot("text", path: "/Team/Sub"));
        _bodies.Reads.Should().Be(0);
        ArticleVersionToken.Of((await MirroredAsync()).Single()).Should().Be(ArticleVersionToken.Of(moved));
    }

    [Fact]
    public async Task WritingAMirroredRow_LeavesTheVectorComputedMeanwhile()
    {
        await Mirror().ApplySnapshotAsync(_subscription, Snapshot("text"));
        var id = (await MirroredAsync()).Single().Id;
        var vector = new byte[] { 1, 2, 3, 4 };
        // The vector is stored after the poll read the row and before it writes it.
        _bodies.OnRead = () =>
        {
            using var conn = Factory.CreateConnection();
            conn.Execute("UPDATE tbl_article SET embedding_projection = @vector WHERE id = @id", new { vector, id });
        };

        await Mirror().ApplySnapshotAsync(_subscription, Snapshot("newer text", minute: 1, number: 6));

        using var check = Factory.CreateConnection();
        (await check.ExecuteScalarAsync<byte[]>("SELECT embedding_projection FROM tbl_article WHERE id = @id", new { id }))
            .Should().Equal(vector);
    }

    [Fact]
    public async Task ADamagedLocalBody_DoesNotStopThePollFromUpdatingItOrLaterArticles()
    {
        var secondId = Guid.NewGuid();
        var initial = new RemoteSnapshot("/Team",
            [
                new RemoteSnapshotFolder(_folder, "/Team", "Team", null, 1, Written, Written),
                new RemoteSnapshotFolder(_subFolder, "/Team/Sub", "Sub", "/Team", 1, Written, Written)
            ],
            [
                new RemoteSnapshotArticle(_article, "Note", "/Team", "text", 5, Written, Written, null),
                new RemoteSnapshotArticle(secondId, "Second", "/Team", "second-v1", 5, Written, Written, null)
            ], 5);
        await Mirror().ApplySnapshotAsync(_subscription, initial);
        var mirrored = await MirroredAsync();
        var first = mirrored.Single(a => a.Title == "Note");
        var second = mirrored.Single(a => a.Title == "Second");
        // Corrupt both body IV and DEK IV on the first article: neither HoldsAsync nor SealBodyAsync may abort the poll.
        using (var conn = Factory.CreateConnection())
            conn.Execute("UPDATE tbl_article_body SET iv = X'0102', dek_iv = X'0304' WHERE article_id = @id", new { id = first.Id });

        var updated = new RemoteSnapshot("/Team",
            initial.Folders,
            [
                new RemoteSnapshotArticle(_article, "Note", "/Team", "repaired text", 6, Written, Written.AddMinutes(1), null),
                new RemoteSnapshotArticle(secondId, "Second", "/Team", "second-v2", 6, Written, Written.AddMinutes(1), null)
            ], 6);
        await Mirror().ApplySnapshotAsync(_subscription, updated);

        (await TextAsync(first)).Should().Be("repaired text");
        (await TextAsync(second)).Should().Be("second-v2");
    }

    [Fact]
    public void SelectingUncheckedProtectedArticles_UsesThePartialIndex()
    {
        using var conn = Factory.CreateConnection();
        var details = conn.Query("EXPLAIN QUERY PLAN SELECT id FROM tbl_article WHERE protected = 1 AND history_checked = 0 LIMIT 50")
            .Select(r => (string)r.detail).ToList();
        string.Join(" | ", details).Should().Contain("idx_article_protected_unchecked");
    }

    private sealed class FailingMirrorWrite(DbConnectionFactory factory, CallerScopeHolder scope)
        : ArticleRepository(factory, scope), IArticleRepository
    {
        public new Task UpdateMirrorAsync(Article article, System.Data.IDbTransaction transaction) =>
            throw new InvalidOperationException("Injected row write failure");
    }

    private sealed class CountingBodyRepository(IArticleBodyRepository inner) : IArticleBodyRepository
    {
        public int Reads { get; set; }
        public Action? OnRead { get; set; }

        public Task<EncryptedArticleBody?> GetByArticleIdAsync(Guid articleId)
        {
            Reads++;
            OnRead?.Invoke();
            return inner.GetByArticleIdAsync(articleId);
        }

        public Task UpsertAsync(EncryptedArticleBody body, System.Data.IDbTransaction? transaction = null) => inner.UpsertAsync(body, transaction);
        public Task<List<EncryptedArticleBody>> GetAllActiveAsync() => inner.GetAllActiveAsync();
        public Task<List<EncryptedArticleBody>> GetByArticleIdsAsync(IReadOnlyCollection<Guid> articleIds) => inner.GetByArticleIdsAsync(articleIds);
        public IAsyncEnumerable<EncryptedArticleBody> StreamActiveAsync(CancellationToken cancellationToken = default) => inner.StreamActiveAsync(cancellationToken);
        public Task<int> PurgeForDeletedArticlesOlderThanAsync(DateTime cutoff) => inner.PurgeForDeletedArticlesOlderThanAsync(cutoff);
    }
}
