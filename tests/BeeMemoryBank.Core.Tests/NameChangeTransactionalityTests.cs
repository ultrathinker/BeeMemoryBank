using BeeMemoryBank.Core.Interfaces;
using BeeMemoryBank.Core.Services;
using BeeMemoryBank.Media;
using BeeMemoryBank.Storage.Sqlite;
using BeeMemoryBank.Sync;
using Dapper;
using Microsoft.Extensions.DependencyInjection;
using MediaModel = BeeMemoryBank.Core.Models.Media;

namespace BeeMemoryBank.Core.Tests;

/// <summary>
/// Folders, tags, comments and attachment links: the change and its sync event are one transaction. When the event cannot be
/// written, nothing is changed; a change no peer ever hears of cannot happen.
/// </summary>
public class NameChangeTransactionalityTests : IAsyncLifetime
{
    private DbConnectionFactory _factory = null!;
    private FailingEventLogRepository _eventLog = null!;
    private TrackingSyncTrigger _trigger = null!;
    private FolderService _folders = null!;
    private ConceptTagService _tags = null!;
    private CommentService _comments = null!;
    private ArticleService _articles = null!;

    public async Task InitializeAsync()
    {
        DapperConfig.Configure();
        _factory = DbConnectionFactory.CreateInMemory($"bmb_names_{Guid.NewGuid():N}");
        await new MigrationRunner(_factory).RunMigrationsAsync();

        var scope = new CallerScopeHolder();
        var keySlots = new KeySlotRepository(_factory);
        var users = new UserRepository(_factory);
        var nodes = new NodeIdentityRepository(_factory);
        await new InitializationService(nodes, keySlots, users, _factory).InitializeAsync("admin", "Names", "password123");
        var session = new SessionService(keySlots);
        await session.UnlockAsync("password123");

        var clock = new LamportClock();
        _trigger = new TrackingSyncTrigger();
        _eventLog = new FailingEventLogRepository(new EventLogRepository(_factory));
        var folderRepo = new FolderRepository(_factory, scope);
        var logger = new EventLogger(nodes, _eventLog, clock, new NullActorProvider(), _trigger, session, new BlobRepository(_factory),
            folders: folderRepo);
        var articleRepo = new ArticleRepository(_factory, scope);
        var bodyRepo = new ArticleBodyRepository(_factory);
        var mediaRepo = new MediaRepository(_factory, scope);
        _tags = new ConceptTagService(new ConceptTagRepository(_factory, scope), new FakeEmbeddingGenerator(), logger);
        _articles = new ArticleService(articleRepo, bodyRepo, session, nodes, clock, logger, mediaRepo, folderRepo,
            new ArticleVersionRepository(_factory, scope), new NullActorProvider(), _tags, _factory);
        _comments = new CommentService(new CommentRepository(_factory, scope), bodyRepo, session, logger);
        var folderAccess = new FolderAccessService(new ServiceCollection()
            .AddScoped<IFolderAclRepository>(_ => new FolderAclRepository(_factory))
            .AddSingleton<IDbConnectionFactory>(_ => _factory)
            .AddScoped<IRoleRepository>(_ => new RoleRepository(_factory))
            .AddScoped<IRoleAclRepository>(_ => new RoleAclRepository(_factory))
            .AddScoped<IFolderRepository>(_ => folderRepo)
            .AddScoped<IUserRepository>(_ => users)
            .AddScoped(_ => scope)
            .BuildServiceProvider());
        _folders = new FolderService(folderRepo, articleRepo, nodes, clock, logger, folderAccess, scope);
    }

    public Task DisposeAsync()
    {
        _factory.Dispose();
        return Task.CompletedTask;
    }

    /// <summary>Everything a change here can touch, as one text.</summary>
    private string State()
    {
        using var conn = _factory.CreateConnection();
        var rows = new List<string>();
        foreach (var sql in new[]
        {
            "SELECT 'folder ' || path || ' ' || status FROM tbl_folder ORDER BY path, status",
            "SELECT 'article ' || title || ' ' || tree_path || ' ' || ifnull(folder_id, '-') FROM tbl_article ORDER BY title",
            "SELECT 'tag ' || name FROM tbl_concept_tag ORDER BY name",
            "SELECT 'link ' || article_id || ' ' || concept_tag_id FROM tbl_article_concept_tag ORDER BY 1",
            "SELECT 'history ' || kind || ' ' || subject FROM tbl_name_operation ORDER BY 1",
            "SELECT 'comment ' || comment_id || ' ' || (deleted_at IS NULL) FROM tbl_comment ORDER BY 1",
            "SELECT 'media ' || id || ' ' || ifnull(article_id, '-') FROM tbl_media ORDER BY 1",
            "SELECT 'event ' || count(*) FROM tbl_event",
        })
            rows.AddRange(conn.Query<string>(sql));
        return string.Join("\n", rows);
    }

    private async Task AssertNothingChangesWithoutTheEvent(Func<Task> change)
    {
        var before = State();
        var signals = _trigger.SignalCount;
        _eventLog.FailAppend = true;

        await change.Should().ThrowAsync<InvalidOperationException>().WithMessage("Injected event log failure");

        _eventLog.FailAppend = false;
        State().Should().Be(before);
        _trigger.SignalCount.Should().Be(signals);
    }

    [Fact]
    public async Task FolderCreate_IsUndone() =>
        await AssertNothingChangesWithoutTheEvent(() => _folders.CreateAsync("/Parent/New"));

    [Fact]
    public async Task FolderRename_IsUndone()
    {
        var folder = await _folders.CreateAsync("/Work");
        await _articles.CreateAsync("Note", "/Work", [], "body");

        await AssertNothingChangesWithoutTheEvent(() => _folders.RenameAsync(folder.Id, "Play"));
    }

    [Fact]
    public async Task FolderMove_IsUndone()
    {
        var folder = await _folders.CreateAsync("/Work");
        await _folders.CreateAsync("/Elsewhere");

        await AssertNothingChangesWithoutTheEvent(() => _folders.MoveAsync(folder.Id, "/Elsewhere"));
    }

    [Fact]
    public async Task FolderDelete_IsUndone()
    {
        var folder = await _folders.CreateAsync("/Work");
        await _folders.CreateAsync("/Work/Sub");
        await _articles.CreateAsync("Note", "/Work/Sub", [], "body");

        await AssertNothingChangesWithoutTheEvent(() => _folders.DeleteAsync(folder.Id));
    }

    [Fact]
    public async Task TagRenameMergeAndDelete_AreUndone()
    {
        await _articles.CreateAsync("Note", "/", ["one", "two"], "body");

        await AssertNothingChangesWithoutTheEvent(() => _tags.RenameAsync("one", "first"));
        await AssertNothingChangesWithoutTheEvent(() => _tags.MergeAsync("one", "two"));
        await AssertNothingChangesWithoutTheEvent(() => _tags.DeleteAsync("one"));
    }

    [Fact]
    public async Task CommentCreateAndDelete_AreUndone()
    {
        var article = await _articles.CreateAsync("Note", "/", [], "body");
        await AssertNothingChangesWithoutTheEvent(() => _comments.CreateAsync(article.Id, "lost"));

        var comment = await _comments.CreateAsync(article.Id, "kept");
        await AssertNothingChangesWithoutTheEvent(() => _comments.DeleteAsync(comment.Id));
    }

    [Fact]
    public async Task AttachmentLink_IsUndone()
    {
        var article = await _articles.CreateAsync("Note", "/", [], "body");
        var mediaId = Guid.NewGuid();
        await new MediaRepository(_factory, new CallerScopeHolder()).CreateAsync(new MediaModel
        {
            Id = mediaId, FileName = "a.txt", ContentType = "text/plain", FileSize = 1, Kind = "attachment", Status = "A",
            EncryptedDek = [1], DekIV = [1], IV = [1], CreatedAt = DateTime.UtcNow
        });

        await AssertNothingChangesWithoutTheEvent(() => _articles.LinkAttachmentsAsync(article.Id, [mediaId], uploadedBy: null));
    }
}
