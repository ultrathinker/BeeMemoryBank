using BeeMemoryBank.Core.Interfaces;
using Microsoft.Extensions.DependencyInjection;
using BeeMemoryBank.Core.Models;
using BeeMemoryBank.Core.Services;
using BeeMemoryBank.Storage;
using BeeMemoryBank.Storage.Sqlite;
using BeeMemoryBank.Sync;

namespace BeeMemoryBank.Sync.Tests;

internal sealed class FakeEmbeddingGenerator : BeeMemoryBank.Core.Interfaces.IEmbeddingGenerator
{
    public int Dimension => 384;
    public string Version => "fake-v1";
    public float[] Generate(string text) => new float[Dimension];
}

/// <summary>
/// Sets up an isolated in-memory database with real repositories + LamportClock + EventLogger.
/// Used in Step 2.1 tests (without HTTP).
/// </summary>
public abstract class SyncTestFixture : IAsyncLifetime
{
    public DbConnectionFactory Factory { get; private set; } = null!;
    public SessionService Session { get; private set; } = null!;
    public InitializationService InitService { get; private set; } = null!;
    public ArticleService ArticleService { get; private set; } = null!;
    public LamportClock Clock { get; private set; } = null!;
    public EventLogger EventLogger { get; private set; } = null!;
    public EventApplier EventApplier { get; private set; } = null!;
    public IEventLogRepository EventLogRepo { get; private set; } = null!;
    public IArticleRepository ArticleRepo { get; private set; } = null!;
    public EmbeddingVectorCache VectorCache { get; private set; } = null!;
    public SearchQueryCache QueryCache { get; private set; } = null!;
    public ConceptTagRepository ConceptTagRepo { get; private set; } = null!;
    public IArticleBodyRepository BodyRepo { get; private set; } = null!;
    public IWhitelistRepository WhitelistRepo { get; private set; } = null!;
    public IAccountsHomeRepository AccountsHomeRepo { get; private set; } = null!;
    public ISharedDoorsStateRepository SharedDoorsStateRepo { get; private set; } = null!;
    public IUserRepository UserRepo { get; private set; } = null!;
    public IKeySlotRepository KeySlotRepo { get; private set; } = null!;
    public ISyncQuarantineRepository QuarantineRepo { get; private set; } = null!;
    public IConflictVersionRepository ConflictRepo { get; private set; } = null!;
    public ITombstoneRepository TombstoneRepo { get; private set; } = null!;
    public ICommentRepository CommentRepo { get; private set; } = null!;
    public INodeIdentityRepository NodeRepo { get; private set; } = null!;
    public HardDeleteService HardDeleteService { get; private set; } = null!;
    public BeeMemoryBank.Storage.Sqlite.FolderRepository FolderRepo { get; private set; } = null!;
    public FolderService FolderService { get; private set; } = null!;
    public FolderAccessService FolderAccess { get; private set; } = null!;
    /// <summary>Step A: this node's protocol policy (per node, as in a host), the drain requests and the activation observers.</summary>
    public BeeMemoryBank.Sync.Metadata.SyncProtocolPolicy ProtocolPolicy { get; private set; } = null!;
    public RecordingHeldEventDrain Drain { get; } = new();
    public List<BeeMemoryBank.Sync.Metadata.IMetadataActivationObserver> ActivationObservers { get; } = [];
    public BeeMemoryBank.Vault.Metadata.MetadataKeyRing KeyRing { get; private set; } = null!;
    public RecordingBaselineScheduler BaselineScheduler { get; } = new();

    /// <summary>The sync loop as the applier sees it (BMB-313, BMB-307): which peers a replicated whitelist event told it to forget.</summary>
    public RecordingPeerState PeerState { get; } = new();
    protected const string Password = "syncTestPassword";

    public virtual async Task InitializeAsync()
    {
        DapperConfig.Configure();
        Factory = CreateFactory();
        var runner = new MigrationRunner(Factory);
        await runner.RunMigrationsAsync();

        VectorCache = new EmbeddingVectorCache(Factory);
        QueryCache = new SearchQueryCache();
        ArticleRepo = new ArticleRepository(Factory, new CallerScopeHolder(), VectorCache);
        BodyRepo = new ArticleBodyRepository(Factory);
        var keySlotRepo = new KeySlotRepository(Factory);
        KeySlotRepo = keySlotRepo;
        NodeRepo = new NodeIdentityRepository(Factory);
        WhitelistRepo = new WhitelistRepository(Factory);
        AccountsHomeRepo = new AccountsHomeRepository(Factory);
        SharedDoorsStateRepo = new SharedDoorsStateRepository(Factory);
        QuarantineRepo = new SyncQuarantineRepository(Factory);
        var userRepo = new UserRepository(Factory);
        UserRepo = userRepo;
        EventLogRepo = new EventLogRepository(Factory);
        var syncPositionRepo = new SyncPositionRepository(Factory);
        TombstoneRepo = new TombstoneRepository(Factory);
        ConflictRepo = new ConflictVersionRepository(Factory);

        ProtocolPolicy = new BeeMemoryBank.Sync.Metadata.SyncProtocolPolicy(Factory);
        Clock = new LamportClock();
        var maxTs = await EventLogRepo.GetMaxLamportTimestampAsync();
        Clock.Initialize(maxTs);

        Session = new SessionService(keySlotRepo);
        KeyRing = new BeeMemoryBank.Vault.Metadata.MetadataKeyRing(Factory, Session);
        InitService = new InitializationService(NodeRepo, keySlotRepo, userRepo, Factory);
        CommentRepo = new CommentRepository(Factory, new CallerScopeHolder());
        var commentRepo = CommentRepo;
        var folderRepo = new BeeMemoryBank.Storage.Sqlite.FolderRepository(Factory, new CallerScopeHolder());
        EventLogger = new EventLogger(NodeRepo, EventLogRepo, Clock, new BeeMemoryBank.Core.Services.NullActorProvider(), new BeeMemoryBank.Sync.SyncTrigger(), Session, new BlobRepository(Factory),
            ProtocolPolicy, KeyRing, folders: folderRepo);
        var mediaRepo = new MediaRepository(Factory, new CallerScopeHolder());
        var versionRepo = new ArticleVersionRepository(Factory, new CallerScopeHolder());
        var conceptTagRepo = ConceptTagRepo = new ConceptTagRepository(Factory, new CallerScopeHolder(), VectorCache);
        var conceptTagService = new ConceptTagService(conceptTagRepo, new FakeEmbeddingGenerator(), EventLogger);
        HardDeleteService = new HardDeleteService(Factory, EventLogger, Clock, NodeRepo, new MediaStorageOptions(Path.GetTempPath()));
        ArticleService = new ArticleService(ArticleRepo, BodyRepo, Session, NodeRepo, Clock, EventLogger, mediaRepo, folderRepo, versionRepo, new NullActorProvider(), conceptTagService, Factory);
        var replayShieldRepo = new BeeMemoryBank.Storage.Sqlite.RestoreReplayShieldRepository(Factory);
        var restoreEventStateRepo = new BeeMemoryBank.Storage.Sqlite.RestoreEventStateRepository(Factory);
        var dekRotationStateRepo = new BeeMemoryBank.Storage.Sqlite.DekRotationStateRepository(Factory);
        // EventApplier invalidates the folder-ACL cache when a folder rename or delete arrives
        // over sync — the cache stores resolved paths, so a remote rename would otherwise leave
        // rules pointing at a path that no longer exists.
        var aclScopeHolder = new CallerScopeHolder();
        var folderAccess = new FolderAccessService(new Microsoft.Extensions.DependencyInjection.ServiceCollection()
            .AddSingleton<BeeMemoryBank.Core.Interfaces.IDbConnectionFactory>(_ => Factory)
            .AddScoped<IFolderAclRepository>(_ => new BeeMemoryBank.Storage.Sqlite.FolderAclRepository(Factory))
            .AddScoped<IRoleRepository>(_ => new BeeMemoryBank.Storage.Sqlite.RoleRepository(Factory))
            .AddScoped<IRoleAclRepository>(_ => new BeeMemoryBank.Storage.Sqlite.RoleAclRepository(Factory))
            .AddScoped<IUserRepository>(_ => userRepo)
            .AddScoped<IFolderRepository>(_ => folderRepo)
            .AddScoped(_ => aclScopeHolder)
            .BuildServiceProvider());
        FolderAccess = folderAccess;
        FolderRepo = folderRepo;
        FolderService = new FolderService(folderRepo, ArticleRepo, NodeRepo, Clock, EventLogger, folderAccess, new CallerScopeHolder());
        EventApplier = new EventApplier(ArticleRepo, BodyRepo, EventLogRepo, WhitelistRepo,
            ApplierConflictRepository(ConflictRepo), TombstoneRepo, WhitelistRepo, commentRepo, folderRepo, Clock, ApplierMediaRepository(mediaRepo), NodeRepo, conceptTagService, conceptTagRepo,
            new FakeEmbeddingGenerator(), HardDeleteService, null,
            replayShieldRepo, restoreEventStateRepo, CreateRestoreInitiator(),
            dekRotationStateRepo, CreateDekRotationApplier(), folderAccess, Factory, new BlobRepository(Factory),
            CreateApplierLogger(),
            ProtocolPolicy, Drain, ActivationObservers, CreateEnvelopeOpener(), BaselineScheduler, PeerState, relayInbox: CreateRelayInbox(),
            accountsHomeRepo: AccountsHomeRepo,
            sharedDoorsStateRepo: SharedDoorsStateRepo,
            searchResultCache: QueryCache);
    }

    /// <summary>The media repository the applier writes through; a test of two applies at once puts its own step in front.</summary>
    protected virtual IMediaRepository ApplierMediaRepository(IMediaRepository repository) => repository;

    /// <summary>The conflict repository the applier reads and writes through; a test of what it asks puts itself in front.</summary>
    protected virtual IConflictVersionRepository ApplierConflictRepository(IConflictVersionRepository repository) => repository;

    /// <summary>
    /// What this node does with a sealed event (step-a-spec 6.3): a full node opens it with its key ring. A test of a blind
    /// host overrides this with the relay opener.
    /// </summary>
    /// <summary>
    /// The database. A "restart" test builds a second fixture over the first one's database (and lets the first one own it).
    /// </summary>
    protected virtual DbConnectionFactory CreateFactory() => DbConnectionFactory.CreateInMemory($"bmb_sync_{Guid.NewGuid():N}");

    protected virtual bool OwnsFactory => true;

    /// <summary>The boot relay inbox the applier cleans for a revoked or re-keyed peer; none by default.</summary>
    protected virtual BeeMemoryBank.Storage.Boot.IRelayInbox? CreateRelayInbox() => null;

    /// <summary>The applier's logger; a log canary test (step-a-spec 16.2 item 9) overrides it with a capturing one.</summary>
    protected virtual Microsoft.Extensions.Logging.ILogger<EventApplier> CreateApplierLogger() =>
        Microsoft.Extensions.Logging.Abstractions.NullLogger<EventApplier>.Instance;

    protected virtual BeeMemoryBank.Sync.Metadata.IEnvelopeOpener CreateEnvelopeOpener() =>
        new BeeMemoryBank.Vault.Metadata.VaultEnvelopeOpener(Session, KeyRing);

    /// <summary>
    /// The restore initiator the applier is built with. A test that drives the auto-accept dispatch
    /// (<c>EventApplier.Restore.cs</c>) overrides this to watch the detached task it starts.
    /// </summary>
    protected virtual BeeMemoryBank.Sync.IRestoreInitiator CreateRestoreInitiator() => new NullRestoreInitiator();

    /// <summary>
    /// Applies an event that originated on <paramref name="source"/> the way a real sync would:
    /// any blob the event references is copied into this node's store first — that is what
    /// BlobTransport does over HTTP before EventApplier ever sees the event — then the applier
    /// runs. Handing an article/media event straight to EventApplier without this step fails with
    /// BlobMissingException, by design. Hand-built events with inline ciphertext are unaffected.
    /// </summary>
    /// <summary>What is computed from the folder history: the folder rows, and the folder each article is in.</summary>
    public string FolderRows()
    {
        using var conn = Factory.CreateConnection();
        var folders = Dapper.SqlMapper.Query<string>(conn,
            "SELECT id || ' ' || path || ' ' || name || ' ' || ifnull(parent_path, '') || ' ' || status || ' ' || lamport_ts || ' ' || ifnull(source_node_id, '') FROM tbl_folder ORDER BY id");
        var articles = Dapper.SqlMapper.Query<string>(conn,
            "SELECT id || ' ' || ifnull(folder_id, '-') || ' ' || ifnull(trash_folder_id, '-') || ' ' || tree_path FROM tbl_article ORDER BY id");
        return string.Join("\n", folders.Concat(articles));
    }

    /// <summary>Computing everything again from what was recorded: the rows before and after.</summary>
    public async Task<(string Before, string After)> RebuildFoldersAsync()
    {
        var before = FolderRows();
        await FolderRepo.RebuildFoldersAsync();
        return (before, FolderRows());
    }

    public async Task<EventApplyResult> ApplyFromAsync(SyncTestFixture source, SyncEvent evt)
    {
        var mine = new BlobRepository(Factory);
        var theirs = new BlobRepository(source.Factory);
        foreach (var hash in BlobReferences.Collect([evt]))
        {
            var data = await theirs.GetAsync(hash);
            if (data != null) await mine.StoreAsync(data);
        }
        return await EventApplier.ApplyAsync(evt);
    }

    public sealed class RecordingPeerState : BeeMemoryBank.Sync.IPeerStateResetter
    {
        public List<Guid> Changed { get; } = [];
        public void PeerChanged(Guid nodeId) { lock (Changed) Changed.Add(nodeId); }
    }

    public sealed class RecordingBaselineScheduler : BeeMemoryBank.Sync.Metadata.IBaselineScheduler
    {
        public List<string> Reasons { get; } = [];
        public void RequestEarly(string reasonCode) { lock (Reasons) Reasons.Add(reasonCode); }
    }

    public sealed class RecordingHeldEventDrain : BeeMemoryBank.Sync.Metadata.IHeldEventDrain
    {
        public int Requests;

        /// <summary>Runs where the applier asks for a drain, in the applier's own flow.</summary>
        public Action? OnRequest;

        public void RequestDrain()
        {
            Interlocked.Increment(ref Requests);
            OnRequest?.Invoke();
        }
    }

    private sealed class NullRestoreInitiator : BeeMemoryBank.Sync.IRestoreInitiator
    {
        public Task AcceptRestoreAsync(string eventId, BeeMemoryBank.Sync.RestoreNetworkEventPayload payload, BeeMemoryBank.Core.Models.SyncEvent restoreEvent, CancellationToken ct = default)
            => Task.CompletedTask;
        public Task RetryPendingRestoresAsync() => Task.CompletedTask;
    }

    /// <summary>What the applier of this fixture hands key rotations to; a test that watches the calls overrides it.</summary>
    protected virtual BeeMemoryBank.Core.Interfaces.IDekRotationApplier CreateDekRotationApplier() => new NullDekRotationApplier();

    private sealed class NullDekRotationApplier : BeeMemoryBank.Core.Interfaces.IDekRotationApplier
    {
        public Task AutoAcceptCommitAsync(BeeMemoryBank.Core.Models.SyncEvent commitEvent)
            => Task.CompletedTask;
        public Task RetryPendingAutoAcceptsAsync() => Task.CompletedTask;
    }

    public Task DisposeAsync()
    {
        Session.Lock();
        if (OwnsFactory) Factory.Dispose();
        return Task.CompletedTask;
    }
}
