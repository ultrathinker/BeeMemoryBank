using BeeMemoryBank.Core.Interfaces;
using Microsoft.Extensions.DependencyInjection;
using BeeMemoryBank.Core.Services;
using BeeMemoryBank.Search.Indexing;
using BeeMemoryBank.Storage;
using BeeMemoryBank.Storage.Sqlite;

namespace BeeMemoryBank.Core.Tests;

internal sealed class FakeEmbeddingGenerator : IEmbeddingGenerator
{
    public int Dimension => 384;
    public string Version => "fake-v1";
    public float[] Generate(string text) => new float[Dimension];
}

public abstract class TestFixture : IAsyncLifetime
{
    /// <summary>The node's one clock: every service that stamps a version takes it.</summary>
    protected ILamportClock Clock { get; } = new NullLamportClock();

    protected DbConnectionFactory Factory { get; private set; } = null!;
    protected SessionService Session { get; private set; } = null!;
    protected InitializationService InitService { get; private set; } = null!;
    protected ArticleService ArticleService { get; private set; } = null!;
    protected KeyManagementService KeyManagement { get; private set; } = null!;
    protected TreeService TreeService { get; private set; } = null!;
    protected IFolderRepository FolderRepo { get; private set; } = null!;
    protected FolderService FolderService { get; private set; } = null!;
    protected FolderAccessService FolderAccess { get; private set; } = null!;
    protected SearchService SearchService { get; private set; } = null!;
    protected SearchQueryCache QueryCache { get; private set; } = null!;
    protected CallerScopeHolder ScopeHolder { get; private set; } = null!;

    // Exposed so tests can drive the search state directly (e.g. MarkIndexedUnscopedAsync) to
    // simulate PendingIndexProcessor's progress without actually running that background service --
    // see SearchIndexedContentTests' own IndexBuilder-exposure comment for the same rationale.
    protected IArticleRepository ArticleRepo { get; private set; } = null!;

    // The exact EmbeddingVectorCache instance ArticleRepo scores semantic search against. Exposed
    // (rather than left as ArticleRepository's own private "new EmbeddingVectorCache(factory)"
    // fallback) so tests can assert on RebuildCount / snapshot identity to prove a given write path
    // does (or does not) force a full cache rebuild -- see the cache invalidation tests.
    protected EmbeddingVectorCache VectorCache { get; private set; } = null!;

    // The exact IndexBuilder instance SearchService.SearchIndexedContentAsync queries.
    // Exposed so tests can feed it content directly (bypassing PendingIndexProcessor, which this
    // fixture does not run) to exercise the ranked-search integration end to end.
    protected IndexBuilder IndexBuilder { get; private set; } = null!;

    public virtual async Task InitializeAsync()
    {
        DapperConfig.Configure();

        Factory = DbConnectionFactory.CreateInMemory($"bmb_core_{Guid.NewGuid():N}");
        var runner = new MigrationRunner(Factory);
        await runner.RunMigrationsAsync();

        ScopeHolder = new CallerScopeHolder();

        VectorCache = new EmbeddingVectorCache(Factory);
        var articleRepo = new ArticleRepository(Factory, ScopeHolder, VectorCache);
        ArticleRepo = articleRepo;
        var bodyRepo = new ArticleBodyRepository(Factory);
        var keySlotRepo = new KeySlotRepository(Factory);
        var nodeRepo = new NodeIdentityRepository(Factory);
        var whitelistRepo = new WhitelistRepository(Factory);
        var userRepo = new UserRepository(Factory);

        var eventLogRepo = new EventLogRepository(Factory);
        var clock = Clock;

        Session = new SessionService(keySlotRepo);
        InitService = new InitializationService(nodeRepo, keySlotRepo, userRepo, Factory);
        var mediaRepo = new MediaRepository(Factory, ScopeHolder);
        var folderRepo = new FolderRepository(Factory, ScopeHolder);
        var versionRepo = new ArticleVersionRepository(Factory, ScopeHolder);
        var conceptTagRepo = new ConceptTagRepository(Factory, ScopeHolder);
        var conceptTagService = new ConceptTagService(conceptTagRepo, new FakeEmbeddingGenerator(), new NullEventLogger());
        QueryCache = new SearchQueryCache();
        ArticleService = new ArticleService(articleRepo, bodyRepo, Session, nodeRepo, clock, new NullEventLogger(), mediaRepo, folderRepo, versionRepo, new NullActorProvider(), conceptTagService, Factory, QueryCache);
        var userRepoForKeyMgmt = new BeeMemoryBank.Storage.Sqlite.UserRepository(Factory);
        KeyManagement = new KeyManagementService(keySlotRepo, Session, userRepoForKeyMgmt, Factory);
        FolderRepo = folderRepo;

        var folderAccess = FolderAccess = new FolderAccessService(new ServiceCollection()
            .AddScoped<IFolderAclRepository>(_ => new FolderAclRepository(Factory))
            .AddSingleton<IDbConnectionFactory>(_ => Factory)
            .AddScoped<IRoleRepository>(_ => new RoleRepository(Factory))
            .AddScoped<IRoleAclRepository>(_ => new RoleAclRepository(Factory))
            .AddScoped<IFolderRepository>(_ => folderRepo)
            .AddScoped<IUserRepository>(_ => userRepo)
            .AddScoped<CallerScopeHolder>(_ => ScopeHolder)
            .BuildServiceProvider());
        FolderService = new FolderService(folderRepo, articleRepo, nodeRepo, clock, new NullEventLogger(), folderAccess, ScopeHolder);

        TreeService = new TreeService(articleRepo, folderRepo);
        IndexBuilder = new IndexBuilder();
        SearchService = new SearchService(articleRepo, bodyRepo, folderRepo, Session, ScopeHolder, QueryCache, IndexBuilder);
    }

    public virtual Task DisposeAsync()
    {
        Session.Lock();
        Factory.Dispose();
        return Task.CompletedTask;
    }
}
