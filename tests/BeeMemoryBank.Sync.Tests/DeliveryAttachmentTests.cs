using BeeMemoryBank.Core.Models;
using BeeMemoryBank.Core.Services;
using BeeMemoryBank.Storage.Sqlite;
using BeeMemoryBank.Sync;
using Dapper;
using FluentAssertions;
using BeeMemoryBank.Core.Interfaces;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;
using MediaModel = BeeMemoryBank.Core.Models.Media;

namespace BeeMemoryBank.Sync.Tests;

/// <summary>
/// An attachment and the link that puts it into an article travel as two events: a link that comes first is kept and made
/// when the attachment arrives, an attachment lives on this node from the moment it arrived, and only a node with that right can put
/// another node's unpublished file into an article.
/// </summary>
public class DeliveryAttachmentTests : IAsyncLifetime
{
    private SyncTestFixture _a = null!;
    private SteppedFixture _b = null!;

    public async Task InitializeAsync()
    {
        _a = await NewNodeAsync(new ConcreteFixture(), "NodeA");
        _b = await NewNodeAsync(new SteppedFixture(), "NodeB");
        var identityA = (await _a.NodeRepo.GetAsync())!;
        var identityB = (await _b.NodeRepo.GetAsync())!;
        await TrustAsync(_b, identityA, superadmin: true);
        await TrustAsync(_a, identityB, superadmin: true);
    }

    public async Task DisposeAsync()
    {
        await _a.DisposeAsync();
        await _b.DisposeAsync();
    }

    [Fact]
    public async Task ALinkThatArrivesBeforeItsAttachment_IsKept_AndMadeWhenTheAttachmentComes()
    {
        var article = await _a.ArticleService.CreateAsync("With a file", "/Work", [], "body");
        await _b.ApplyFromAsync(_a, (await OwnEventsAsync(_a)).Single(e => e.EventType == EventTypes.ArticleCreate));
        var mediaId = await AddMediaAsync(_a, null);
        await _a.EventLogger.LogMediaLinkAsync(mediaId, article.Id, _a.Clock.Tick());
        var events = await OwnEventsAsync(_a);

        await _b.ApplyFromAsync(_a, events.Single(e => e.EventType == EventTypes.MediaLink));
        await _b.ApplyFromAsync(_a, events.Single(e => e.EventType == EventTypes.MediaCreate));

        (await MediaArticleAsync(_b, mediaId)).Should().Be(article.Id.ToString());
    }

    /// <summary>A node of an earlier release applies an early link in silence and keeps both events: its log has the link first.</summary>
    [Fact]
    public async Task APullOfALogWithTheLinkFirst_AppliesThePage_AndMakesTheLink()
    {
        var article = await _a.ArticleService.CreateAsync("With a file", "/Work", [], "body");
        var mediaId = await AddMediaAsync(_a, null);
        await _a.EventLogger.LogMediaLinkAsync(mediaId, article.Id, _a.Clock.Tick());
        await _a.ArticleService.CreateAsync("Written afterwards", "/Work", [], "body");
        var events = await OwnEventsAsync(_a);
        var link = events.Single(e => e.EventType == EventTypes.MediaLink);
        var create = events.Single(e => e.EventType == EventTypes.MediaCreate);
        var page = events.Where(e => e != create && e != link).Take(1)   // the article
            .Append(link).Append(create).Concat(events.Where(e => e != create && e != link).Skip(1)).ToList();

        await PullFromAsync(_b, _a, page);

        (await MediaArticleAsync(_b, mediaId)).Should().Be(article.Id.ToString());
        (await CountAsync(_b, "SELECT COUNT(*) FROM tbl_article WHERE title = 'Written afterwards'", new { })).Should().Be(1);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(1000)]
    public async Task ACopyOfAMediaCreateSignedByAnotherNode_DoesNotMakeThatNodeTheUploader(int ahead)
    {
        // B's own upload. A, which has no right on B, announces the same attachment again under its own name, then links it.
        var mediaId = await AddMediaAsync(_b, null, uploadedBy: "u5");
        foreach (var evt in await OwnEventsAsync(_b))
            await _a.ApplyFromAsync(_b, evt);
        for (var i = 0; i < ahead; i++) _a.Clock.Tick();
        var copy = await new MediaRepository(_a.Factory, Elevated()).GetByIdAsync(mediaId);
        await _a.EventLogger.LogMediaCreateAsync(copy!, System.Text.Encoding.UTF8.GetBytes($"media {mediaId}"));
        var article = await _a.ArticleService.CreateAsync("Shows their file", "/Work", [], "body");
        await _a.EventLogger.LogMediaLinkAsync(mediaId, article.Id, _a.Clock.Tick());
        await DemoteAsync(_b, _a);
        var before = await SourceAsync(_b, mediaId);

        foreach (var evt in await OwnEventsAsync(_a))
            await _b.ApplyFromAsync(_a, evt);

        (await MediaArticleAsync(_b, mediaId)).Should().BeNull("announcing a file again does not make it one's own");
        (await SourceAsync(_b, mediaId)).Should().Be(before);
    }

    [Fact]
    public async Task ALinkWhoseAttachmentWasAlreadyRemovedHere_IsNotHeldForIt()
    {
        var article = await _a.ArticleService.CreateAsync("With a file", "/Work", [], "body");
        var mediaId = await AddMediaAsync(_a, null);
        await _a.EventLogger.LogMediaLinkAsync(mediaId, article.Id, _a.Clock.Tick());
        var events = await OwnEventsAsync(_a);
        foreach (var type in new[] { EventTypes.ArticleCreate, EventTypes.MediaCreate })
            await _b.ApplyFromAsync(_a, events.Single(e => e.EventType == type));
        // The clean-up took the row (never linked here), the log still says the attachment was here.
        using (var conn = _b.Factory.CreateConnection())
            await conn.ExecuteAsync("DELETE FROM tbl_media WHERE id = @id", new { id = mediaId });

        var late = async () => await _b.ApplyFromAsync(_a, events.Single(e => e.EventType == EventTypes.MediaLink));

        await late.Should().NotThrowAsync("what was here and is gone will not come again");
    }

    [Fact]
    public async Task TheCleanUp_CountsFromTheArrivalOnThisNode_NotFromWhenTheFileWasMade()
    {
        var mediaId = await AddMediaAsync(_a, null, createdAt: DateTime.UtcNow.AddHours(-30));
        await _b.ApplyFromAsync(_a, (await OwnEventsAsync(_a)).Single(e => e.EventType == EventTypes.MediaCreate));

        await CleanUpAsync(_b);

        (await CountAsync(_b, "SELECT COUNT(*) FROM tbl_media WHERE id = @id", new { id = mediaId }))
            .Should().Be(1, "it came a moment ago, its link may still be on the way");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ALinkFromAnotherNode_TakesAnUploadMadeHere_OnlyWhenThatNodeHasTheRight(bool sentByASuperadmin)
    {
        // B's own, not yet published upload; A knows its id (the upload is announced to the network).
        var mediaId = await AddMediaAsync(_b, null, uploadedBy: "u5");
        foreach (var evt in await OwnEventsAsync(_b))
            await _a.ApplyFromAsync(_b, evt);
        var article = await _a.ArticleService.CreateAsync("Shows their file", "/Work", [], "body");
        await _b.ApplyFromAsync(_a, (await OwnEventsAsync(_a)).Single(e => e.EventType == EventTypes.ArticleCreate));
        await _a.EventLogger.LogMediaLinkAsync(mediaId, article.Id, _a.Clock.Tick());
        if (!sentByASuperadmin) await DemoteAsync(_b, _a);

        await _b.ApplyFromAsync(_a, (await OwnEventsAsync(_a)).Single(e => e.EventType == EventTypes.MediaLink));

        if (sentByASuperadmin)
            (await MediaArticleAsync(_b, mediaId)).Should().Be(article.Id.ToString());
        else
            (await MediaArticleAsync(_b, mediaId)).Should().BeNull("a node without that right cannot publish a file somebody else has not published");

        // Refused, the file is still wanted by an article: the clean-up leaves it, however long it has waited.
        using (var conn = _b.Factory.CreateConnection())
            await conn.ExecuteAsync("UPDATE tbl_media SET created_at = @old, received_at = @old WHERE id = @id",
                new { old = DateTime.UtcNow.AddDays(-3).ToString("yyyy-MM-dd HH:mm:ss"), id = mediaId });
        await CleanUpAsync(_b);
        (await CountAsync(_b, "SELECT COUNT(*) FROM tbl_media WHERE id = @id", new { id = mediaId })).Should().Be(1);
    }

    [Fact]
    public async Task ANodeWithoutTheRight_StillLinksTheFileItUploadedItself()
    {
        var mediaId = await AddMediaAsync(_a, null);
        await _b.ApplyFromAsync(_a, (await OwnEventsAsync(_a)).Single(e => e.EventType == EventTypes.MediaCreate));
        var article = await _a.ArticleService.CreateAsync("Its own file", "/Work", [], "body");
        await _b.ApplyFromAsync(_a, (await OwnEventsAsync(_a)).Single(e => e.EventType == EventTypes.ArticleCreate));
        await _a.EventLogger.LogMediaLinkAsync(mediaId, article.Id, _a.Clock.Tick());
        await DemoteAsync(_b, _a);

        await _b.ApplyFromAsync(_a, (await OwnEventsAsync(_a)).Single(e => e.EventType == EventTypes.MediaLink));

        (await MediaArticleAsync(_b, mediaId)).Should().Be(article.Id.ToString());
    }

    // ── Two applies at once ─────────────────────────────────────────────────────

    /// <summary>The link looks for its attachment before the attachment's row is written, and acts after.</summary>
    [Fact]
    public async Task ALinkAppliedWhileItsAttachmentIsBeingWritten_IsStillMade()
    {
        var article = await _a.ArticleService.CreateAsync("With a file", "/Work", [], "body");
        await _b.ApplyFromAsync(_a, (await OwnEventsAsync(_a)).Single(e => e.EventType == EventTypes.ArticleCreate));
        var mediaId = await AddMediaAsync(_a, null);
        await _a.EventLogger.LogMediaLinkAsync(mediaId, article.Id, _a.Clock.Tick());
        var events = await OwnEventsAsync(_a);
        _b.Media.AfterReads(() => _b.ApplyFromAsync(_a, events.Single(e => e.EventType == EventTypes.MediaCreate)));

        await _b.ApplyFromAsync(_a, events.Single(e => e.EventType == EventTypes.MediaLink));

        (await MediaArticleAsync(_b, mediaId)).Should().Be(article.Id.ToString());
    }

    /// <summary>The attachment has read the links that wait for it when another one, which looked before the row was there, goes on.</summary>
    [Fact]
    public async Task ALinkAppliedWhileTheWaitingOnesAreBeingMade_IsStillMade()
    {
        var shut = await _a.ArticleService.CreateAsync("Takes no files", "/Work", [], "body");
        var open = await _a.ArticleService.CreateAsync("With a file", "/Work", [], "body");
        var mediaId = await AddMediaAsync(_a, null);
        await _a.EventLogger.LogMediaLinkAsync(mediaId, shut.Id, _a.Clock.Tick());
        await _a.EventLogger.LogMediaLinkAsync(mediaId, open.Id, _a.Clock.Tick());
        var events = await OwnEventsAsync(_a);
        foreach (var evt in events.Where(e => e.EventType == EventTypes.ArticleCreate))
            await _b.ApplyFromAsync(_a, evt);
        using (var conn = _b.Factory.CreateConnection())
            await conn.ExecuteAsync("UPDATE tbl_article SET protected = 1 WHERE id = @id", new { id = shut.Id });
        var links = events.Where(e => e.EventType == EventTypes.MediaLink).ToList();
        await _b.ApplyFromAsync(_a, links[0]);

        var waitingRead = new TaskCompletionSource();
        var goOn = new TaskCompletionSource();
        Task? create = null;
        _b.Media.AfterReads(
            async () =>
            {
                create = _b.ApplyFromAsync(_a, events.Single(e => e.EventType == EventTypes.MediaCreate));
                await waitingRead.Task;
            },
            null,
            async () =>
            {
                waitingRead.SetResult();
                await goOn.Task;
            });
        await _b.ApplyFromAsync(_a, links[1]);
        goOn.SetResult();
        await create!;

        (await MediaArticleAsync(_b, mediaId)).Should().Be(open.Id.ToString());
    }

    [Fact]
    public async Task OnlyTheWaitingLinksThatWereReadAreDropped()
    {
        var article = await _a.ArticleService.CreateAsync("With a file", "/Work", [], "body");
        await _b.ApplyFromAsync(_a, (await OwnEventsAsync(_a)).Single(e => e.EventType == EventTypes.ArticleCreate));
        var mediaId = await AddMediaAsync(_a, null);
        await _a.EventLogger.LogMediaLinkAsync(mediaId, article.Id, _a.Clock.Tick());
        var events = await OwnEventsAsync(_a);
        await _b.ApplyFromAsync(_a, events.Single(e => e.EventType == EventTypes.MediaLink));
        var later = Guid.NewGuid();
        var self = (await _a.NodeRepo.GetAsync())!.NodeId;
        // The create reads the row twice: whether it is there, then for the one link that waits.
        _b.Media.AfterReads(null, () => WaitingLinks.NoteAsync(_b.Factory,
            new WaitingLinks.Link(mediaId, later, _a.Clock.Tick(), self, ByAdmin: true), refused: false));

        await _b.ApplyFromAsync(_a, events.Single(e => e.EventType == EventTypes.MediaCreate));

        (await CountAsync(_b, "SELECT COUNT(*) FROM tbl_media_waiting_link WHERE article_id = @id", new { id = later }))
            .Should().Be(1);
    }

    /// <summary>A link left waiting beside its attachment is made by the clean-up, before it looks for orphans.</summary>
    [Fact]
    public async Task TheCleanUp_MakesALinkWhoseAttachmentIsAlreadyHere()
    {
        var article = await _a.ArticleService.CreateAsync("With a file", "/Work", [], "body");
        await _b.ApplyFromAsync(_a, (await OwnEventsAsync(_a)).Single(e => e.EventType == EventTypes.ArticleCreate));
        var mediaId = await AddMediaAsync(_a, null);
        await _b.ApplyFromAsync(_a, (await OwnEventsAsync(_a)).Single(e => e.EventType == EventTypes.MediaCreate));
        await WaitingLinks.NoteAsync(_b.Factory,
            new WaitingLinks.Link(mediaId, article.Id, _a.Clock.Tick(), (await _a.NodeRepo.GetAsync())!.NodeId, ByAdmin: true),
            refused: false);
        using (var conn = _b.Factory.CreateConnection())
            await conn.ExecuteAsync("UPDATE tbl_media SET received_at = @old, created_at = @old WHERE id = @id",
                new { old = DateTime.UtcNow.AddDays(-3).ToString("yyyy-MM-dd HH:mm:ss"), id = mediaId });

        await CleanUpAsync(_b);

        (await MediaArticleAsync(_b, mediaId)).Should().Be(article.Id.ToString());
        (await CountAsync(_b, "SELECT COUNT(*) FROM tbl_media_waiting_link", new { })).Should().Be(0);
    }

    [Fact]
    public async Task ARefusedLinkIsForgotten_OnceItKeepsNothing()
    {
        var mediaId = await AddMediaAsync(_b, null, uploadedBy: "u5");
        var article = await _a.ArticleService.CreateAsync("Shows their file", "/Work", [], "body");
        await _b.ApplyFromAsync(_a, (await OwnEventsAsync(_a)).Single(e => e.EventType == EventTypes.ArticleCreate));
        var self = (await _a.NodeRepo.GetAsync())!.NodeId;
        await WaitingLinks.NoteAsync(_b.Factory,
            new WaitingLinks.Link(mediaId, article.Id, _a.Clock.Tick(), self, ByAdmin: false), refused: true);
        Task<long> Refused() => CountAsync(_b, "SELECT COUNT(*) FROM tbl_media_waiting_link WHERE refused = 1", new { });

        await CleanUpAsync(_b);
        (await Refused()).Should().Be(1, "it keeps the file its article names");

        using (var conn = _b.Factory.CreateConnection())
            await conn.ExecuteAsync("DELETE FROM tbl_media WHERE id = @id", new { id = mediaId });
        await CleanUpAsync(_b);
        (await Refused()).Should().Be(0);
    }

    // ── Helpers ─────────────────────────────────────────────────────────────────

    private static async Task<T> NewNodeAsync<T>(T node, string name) where T : SyncTestFixture
    {
        await node.InitializeAsync();
        await node.InitService.InitializeAsync("admin", name, "pass");
        await node.Session.UnlockAsync("pass");
        return node;
    }

    private static Task TrustAsync(SyncTestFixture node, NodeIdentity peer, bool superadmin) => node.WhitelistRepo.CreateAsync(new WhitelistEntry
    {
        NodeId = peer.NodeId, DisplayName = peer.DisplayName, Ed25519PublicKey = peer.Ed25519PublicKey,
        Status = "A", CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow, IsSuperadmin = superadmin,
    });

    private static async Task DemoteAsync(SyncTestFixture here, SyncTestFixture peer)
    {
        var id = (await peer.NodeRepo.GetAsync())!.NodeId;
        using var conn = here.Factory.CreateConnection();
        await conn.ExecuteAsync("UPDATE tbl_whitelist SET is_superadmin = 0 WHERE lower(node_id) = lower(@id)", new { id = id.ToString() });
    }

    private static async Task<List<SyncEvent>> OwnEventsAsync(SyncTestFixture node)
    {
        var id = (await node.NodeRepo.GetAsync())!.NodeId;
        return (await node.EventLogRepo.GetAfterSequenceAsync(0, 10_000)).Where(e => e.NodeId == id).ToList();
    }

    /// <summary>An upload made on <paramref name="node"/>: its row, its blob and its media_create event, as MediaService writes them.</summary>
    private static async Task<Guid> AddMediaAsync(SyncTestFixture node, Guid? articleId, string? uploadedBy = null, DateTime? createdAt = null)
    {
        var id = Guid.NewGuid();
        var ciphertext = System.Text.Encoding.UTF8.GetBytes($"media {id}");
        var self = (await node.NodeRepo.GetAsync())!.NodeId;
        var media = new MediaModel
        {
            Id = id, ArticleId = articleId, FileName = "a.bin", ContentType = "application/octet-stream", FileSize = ciphertext.Length,
            EncryptedDek = new byte[32], DekIV = new byte[12], IV = new byte[12], Status = "A", Kind = "attachment",
            CreatedAt = createdAt ?? DateTime.UtcNow, UploadedBy = articleId == null ? uploadedBy : null,
            LamportTs = node.Clock.Tick(), SourceNodeId = self, CiphertextSha256 = BlobHash.Compute(ciphertext),
        };
        await new MediaRepository(node.Factory, Elevated()).CreateAsync(media);
        await node.EventLogger.LogMediaCreateAsync(media, ciphertext);
        return id;
    }

    private static CallerScopeHolder Elevated() => new();

    private static async Task<string?> SourceAsync(SyncTestFixture node, Guid mediaId)
    {
        using var conn = node.Factory.CreateConnection();
        var value = await conn.QuerySingleOrDefaultAsync<string?>("SELECT source_node_id FROM tbl_media WHERE id = @id", new { id = mediaId });
        return value?.ToLowerInvariant();
    }

    /// <summary>One sync session of <paramref name="node"/> with <paramref name="peer"/>, whose log page is exactly <paramref name="page"/>.</summary>
    private static async Task PullFromAsync(SyncTestFixture node, SyncTestFixture peer, List<SyncEvent> page)
    {
        var identity = (await peer.NodeRepo.GetAsync())!;
        var served = 0;
        for (var i = 0; i < page.Count; i++) page[i].SequenceNum = i + 1;
        using var http = new HttpClient(new PeerStub(request => request.RequestUri!.AbsolutePath switch
        {
            "/api/sync/identity" => Json(new
            {
                nodeId = identity.NodeId, displayName = identity.DisplayName,
                ed25519PublicKeyB64 = Convert.ToBase64String(identity.Ed25519PublicKey), protocolVersion = SyncProtocolVersion.Current,
            }),
            "/api/sync/challenge" => Json(new { challenge = Convert.ToBase64String(new byte[32]), serverNodeId = identity.NodeId }),
            "/api/sync/authenticate" => Json(new { token = "t" }),
            "/api/sync/events" when request.Method == HttpMethod.Get => new HttpResponseMessage(System.Net.HttpStatusCode.OK)
            {
                Content = new StringContent(System.Text.Json.JsonSerializer.Serialize(
                    served++ == 0 ? SyncWire.Strip(page) : [], SyncWire.Options), System.Text.Encoding.UTF8, "application/json"),
            },
            "/api/sync/events" => Json(new { applied = 0, skipped = 0, lastAppliedSequence = 0, dropped = 0 }),
            "/api/sync/blobs/check" => Json(new { missing = Array.Empty<string>() }),
            "/api/sync/report-position" => Json(new { }),
            _ => new HttpResponseMessage(System.Net.HttpStatusCode.NotFound),
        })) { BaseAddress = new Uri("http://peer.local") };
        foreach (var body in await BlobsOfAsync(peer)) await new BlobRepository(node.Factory).StoreAsync(body);
        var client = new SyncClient(node.NodeRepo, node.EventLogRepo, new SyncPositionRepository(node.Factory),
            new SyncPushPositionRepository(node.Factory), node.EventApplier, new SessionNodeAuthSigner(node.Session),
            NullLogger<SyncClient>.Instance, new PeerNewerProtocolState(), node.QuarantineRepo, new BlobRepository(node.Factory));
        await client.SyncWithAsync(http, "http://peer.local", identity.NodeId);
    }

    private static async Task<List<byte[]>> BlobsOfAsync(SyncTestFixture node)
    {
        using var conn = node.Factory.CreateConnection();
        var hashes = await conn.QueryAsync<string>("SELECT hash FROM tbl_blob");
        var blobs = new BlobRepository(node.Factory);
        var all = new List<byte[]>();
        foreach (var hash in hashes)
            if (await blobs.GetAsync(hash) is { } data) all.Add(data);
        return all;
    }

    private static HttpResponseMessage Json(object body) => new(System.Net.HttpStatusCode.OK)
    {
        Content = new StringContent(System.Text.Json.JsonSerializer.Serialize(body), System.Text.Encoding.UTF8, "application/json"),
    };

    private sealed class PeerStub(Func<HttpRequestMessage, HttpResponseMessage> answer) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) => Task.FromResult(answer(request));
    }

    private static async Task<string?> MediaArticleAsync(SyncTestFixture node, Guid mediaId)
    {
        using var conn = node.Factory.CreateConnection();
        var value = await conn.QuerySingleOrDefaultAsync<string?>("SELECT article_id FROM tbl_media WHERE id = @id", new { id = mediaId });
        return value?.ToLowerInvariant();
    }

    private static async Task<long> CountAsync(SyncTestFixture node, string sql, object args)
    {
        using var conn = node.Factory.CreateConnection();
        return await conn.ExecuteScalarAsync<long>(sql, args);
    }

    private static async Task CleanUpAsync(SyncTestFixture node)
    {
        await using var services = new ServiceCollection()
            .AddSingleton(node.BodyRepo).AddSingleton(node.TombstoneRepo).AddSingleton(node.ConflictRepo).AddSingleton(node.CommentRepo)
            .AddSingleton<IMediaRepository>(new MediaRepository(node.Factory, Elevated()))
            .AddSingleton<IBlobRepository>(new BlobRepository(node.Factory))
            .AddSingleton(new MediaStorageOptions(Path.Combine(Path.GetTempPath(), $"bmb_no_media_{Guid.NewGuid():N}")))
            .AddSingleton<INodeRole>(new EnvironmentNodeRole(null))
            .AddSingleton<IDbConnectionFactory>(node.Factory)
            .AddSingleton<IArticleRepository>(node.ArticleRepo)
            .BuildServiceProvider();
        await new CleanupService(services.GetRequiredService<IServiceScopeFactory>(), NullLogger<CleanupService>.Instance)
            .RunCleanupAsync(CancellationToken.None);
    }

    private sealed class ConcreteFixture : SyncTestFixture { }

    private sealed class SteppedFixture : SyncTestFixture
    {
        public SteppedMedia Media { get; private set; } = null!;

        protected override IMediaRepository ApplierMediaRepository(IMediaRepository repository)
        {
            var proxy = System.Reflection.DispatchProxy.Create<IMediaRepository, SteppedMedia>();
            Media = (SteppedMedia)(object)proxy;
            Media.Inner = repository;
            return proxy;
        }
    }

    /// <summary>The applier's media repository with steps of another apply run right after its next reads of one row, in order.</summary>
    internal class SteppedMedia : System.Reflection.DispatchProxy
    {
        public IMediaRepository Inner { get; set; } = null!;
        private readonly Queue<Func<Task>?> _afterReads = new();

        public void AfterReads(params Func<Task>?[] steps)
        {
            foreach (var step in steps) _afterReads.Enqueue(step);
        }

        protected override object? Invoke(System.Reflection.MethodInfo? method, object?[]? args) =>
            method!.Name == nameof(IMediaRepository.GetByIdAsync) && _afterReads.TryDequeue(out var step) && step != null
                ? ReadThenRunAsync(step, method, args)
                : method.Invoke(Inner, args);

        private async Task<MediaModel?> ReadThenRunAsync(Func<Task> step, System.Reflection.MethodInfo method, object?[]? args)
        {
            var row = await (Task<MediaModel?>)method.Invoke(Inner, args)!;
            await step();
            return row;
        }
    }
}
