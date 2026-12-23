using BeeMemoryBank.Core.Interfaces;
using BeeMemoryBank.Core.Models;
using BeeMemoryBank.Core.Services;
using BeeMemoryBank.Embeddings;
using BeeMemoryBank.Search;
using BeeMemoryBank.Search.Indexing;
using BeeMemoryBank.Storage.Search;
using BeeMemoryBank.Storage.Sqlite;
using BeeMemoryBank.Sync.Search;
using Dapper;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace BeeMemoryBank.Sync.Tests.Search;

/// <summary>Counts every inference and lets a test run something in the middle of one.</summary>
internal sealed class ProbeEmbeddingGenerator : IEmbeddingGenerator
{
    public int Dimension => 384;
    public string Version { get; set; } = "probe-v1";
    public int Calls { get; private set; }
    public Action<string>? OnGenerate { get; set; }

    public float[] Generate(string text)
    {
        Calls++;
        OnGenerate?.Invoke(text);
        var vector = new float[Dimension];
        vector[Math.Abs(text.Length) % Dimension] = 1f;
        return vector;
    }
}

/// <summary>Lets a test run something while the index builder is reading a document.</summary>
internal sealed class HookTokenizer : ITokenizer
{
    private readonly DefaultTokenizer _inner = new();
    public Action<string>? OnTokenize { get; set; }

    public IEnumerable<string> Tokenize(string? text)
    {
        OnTokenize?.Invoke(text ?? "");
        return _inner.Tokenize(text);
    }
}

/// <summary>
/// One "process" over a node's database: its own in-memory index (with the production thresholds), index processor,
/// embedding processor and search service. A second call to <see cref="SearchStateTestBase.Boot"/> is a restart.
/// </summary>
internal sealed class SearchProcess
{
    public required IndexBuilder Index { get; init; }
    public required HookTokenizer Tokenizer { get; init; }
    /// <summary>The caller every repository and service of this process reads as.</summary>
    public required CallerScopeHolder Scope { get; init; }
    public required SearchIndexLifecycleService Lifecycle { get; init; }
    public required PendingIndexProcessor Indexer { get; init; }
    public required PendingEmbeddingProcessor Embedder { get; init; }
    public required Func<SearchService> NewSearch { get; init; }
    public required Func<HybridSearchService> NewHybrid { get; init; }
    public required Func<EmbeddingProjectionService> NewProjection { get; init; }

    /// <summary>A service with an empty query cache: every read asks the index and the database again.</summary>
    public SearchService Search => NewSearch();

    public Task<int> IndexAll() => Indexer.DrainAllPendingAsync(CancellationToken.None);
    public Task<int> EmbedAll() => Embedder.DrainAllPendingAsync(CancellationToken.None);

    /// <summary>What the keyword index answers, no fallback scan.</summary>
    public async Task<List<Guid>> Indexed(string word) =>
        (await Search.SearchIndexedContentAsync(word, 1000)).Select(a => a.Id).ToList();

    /// <summary>What the web content search answers (index plus its fallback for what is pending).</summary>
    public async Task<List<Guid>> Web(string word) =>
        (await Search.SearchWebContentAsync(word)).Articles.Select(a => a.Id).ToList();
}

/// <summary>A node with real repositories whose search side can be started and restarted.</summary>
public abstract class SearchStateTestBase : SyncTestFixture
{
    private readonly string _segmentsDir = Path.Combine(Path.GetTempPath(), "bmb_searchstate_" + Guid.NewGuid().ToString("N"));
    internal ProbeEmbeddingGenerator Generator { get; } = new();

    public override async Task InitializeAsync()
    {
        await base.InitializeAsync();
        Directory.CreateDirectory(_segmentsDir);
        await InitService.InitializeAsync("admin", "TestNode", Password, canGenerateEmbeddings: true);
        (await Session.UnlockAsync(Password)).Should().BeTrue();
    }

    internal static SearchProcess Boot(SyncTestFixture node, ProbeEmbeddingGenerator generator, string segmentsDir, TimeSpan? interval = null,
        int sealThreshold = IndexBuilder.DefaultHotBufferSealThreshold)
    {
        var scope = new CallerScopeHolder();
        var articles = new ArticleRepository(node.Factory, scope);
        var folders = new FolderRepository(node.Factory, scope);
        var manifests = new SegmentManifestRepository(node.Factory);
        var tombstones = new SegmentTombstoneRepository(node.Factory);
        var tokenizer = new HookTokenizer();
        var index = new IndexBuilder(tokenizer, hotBufferSealThreshold: sealThreshold);
        var lifecycle = new SearchIndexLifecycleService(index, new SearchIndexRuntimeState(), manifests,
            new EncryptedSegmentStore(manifests, node.Session, segmentsDir), tombstones, articles,
            NullLogger<SearchIndexLifecycleService>.Instance);
        var projection = new EmbeddingProjectionService(generator, new ProjectionMatrixRepository(node.Factory), articles,
            node.Session, ArticleChunker.CreateDefault(), new ArticleChunkEmbeddingRepository(node.Factory));

        var services = new ServiceCollection();
        services.AddSingleton(node.Session);
        services.AddSingleton<IArticleRepository>(articles);
        services.AddSingleton(node.BodyRepo);
        services.AddSingleton(node.NodeRepo);
        services.AddSingleton(node.ArticleService);
        services.AddSingleton(lifecycle);
        services.AddSingleton(projection);
        services.AddSingleton<IEmbeddingGenerator>(generator);
        services.AddSingleton(new ConceptTagService(new ConceptTagRepository(node.Factory, scope), generator, node.EventLogger));
        var scopes = services.BuildServiceProvider().GetRequiredService<IServiceScopeFactory>();

        Func<SearchService> search = () => new SearchService(articles, node.BodyRepo, folders, node.Session, scope, new SearchQueryCache(), index);
        return new SearchProcess
        {
            Index = index,
            Tokenizer = tokenizer,
            Scope = scope,
            Lifecycle = lifecycle,
            Indexer = new PendingIndexProcessor(scopes, NullLogger<PendingIndexProcessor>.Instance, interval,
                startDelay: TimeSpan.Zero, batchPause: TimeSpan.FromMilliseconds(10)),
            Embedder = new PendingEmbeddingProcessor(scopes, NullLogger<PendingEmbeddingProcessor>.Instance),
            NewSearch = search,
            NewHybrid = () => new HybridSearchService(search(), articles, projection, node.Session),
            NewProjection = () => projection,
        };
    }

    internal SearchProcess Boot(TimeSpan? interval = null, int sealThreshold = IndexBuilder.DefaultHotBufferSealThreshold) =>
        Boot(this, Generator, _segmentsDir, interval, sealThreshold);

    internal Task<Article> Write(string title, string body) => ArticleService.CreateAsync(title, "/", [], body);

    internal async Task<T> Scalar<T>(string sql, object? args = null)
    {
        using var conn = Factory.CreateConnection();
        return (await conn.ExecuteScalarAsync<T>(sql, args))!;
    }

    internal async Task Execute(string sql, object? args = null)
    {
        using var conn = Factory.CreateConnection();
        await conn.ExecuteAsync(sql, args);
    }
}
