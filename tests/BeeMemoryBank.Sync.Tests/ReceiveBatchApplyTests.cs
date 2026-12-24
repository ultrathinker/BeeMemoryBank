using System.Buffers.Binary;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using BeeMemoryBank.Core.Interfaces;
using BeeMemoryBank.Core.Models;
using BeeMemoryBank.Storage.Sqlite;
using Dapper;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;

namespace BeeMemoryBank.Sync.Tests;

/// <summary>
/// A page of another node's events is applied with its commits put on disk together. What has to stay true: after a process
/// that died or a power cut the applied events are whole, the cursor is not ahead of them, and the next sync gives what an
/// uninterrupted one gives.
/// </summary>
public sealed class ReceiveBatchApplyTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("bmb-receive-").FullName;
    private readonly StepAAuthor _author = new();

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try { Directory.Delete(_dir, recursive: true); }
        catch (IOException) { }
    }

    [Fact]
    public async Task APowerCutAnywhereInAPage_LosesOnlyTheNewestCommits_AndTheNextSyncMakesItWhole()
    {
        var (basePath, page, blobs) = await BankAndPageAsync();

        // The uninterrupted run, on a copy of the bank; its log is what a power cut would cut short.
        var run = Path.Combine(_dir, "run.db");
        File.Copy(basePath, run);
        string whole;
        byte[] log;
        long before;
        await using (var node = await OpenAsync(run))
        {
            using var keeper = node.Factory.CreateConnection(); // the log is not moved into the database while this is open
            before = new FileInfo(run + "-wal") is { Exists: true } wal ? wal.Length : 0;
            await SyncAsync(node, page, blobs);
            whole = await StateAsync(node);
            using var reader = new FileStream(run + "-wal", FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            log = new byte[reader.Length];
            reader.ReadExactly(log);
        }

        var cuts = CommitEnds(log).Where(end => end >= before).Prepend((int)before).Distinct().ToList();
        cuts.Count.Should().BeGreaterThan(page.Count, "every event makes commits of its own");

        var seen = new HashSet<long>();
        foreach (var cut in cuts)
        {
            var copy = Path.Combine(_dir, $"cut-{cut}.db");
            File.Copy(basePath, copy);
            await File.WriteAllBytesAsync(copy + "-wal", log[..cut]);
            await using var node = await OpenAsync(copy);

            seen.Add(await AssertWholeAsync(node, page));
            await SyncAsync(node, page, blobs);
            (await StateAsync(node)).Should().Be(whole, $"the sync after a cut at byte {cut} makes the bank what it would have been");
        }
        seen.Should().Contain(0).And.Contain(page.Count, "the cuts cover everything from no event to the whole page");
    }

    [Fact]
    public async Task TheCursorIsWrittenOnlyWhenWhatItCoversIsOnDisk()
    {
        var (basePath, page, blobs) = await BankAndPageAsync();
        await using var node = await OpenAsync(basePath);
        var deferredWhileApplying = new List<long>();
        node.WhileApplying = () =>
        {
            using var connection = node.Factory.CreateConnection();
            deferredWhileApplying.Add(connection.ExecuteScalar<long>("PRAGMA synchronous"));
        };
        var positions = new WatchedPositions(new SyncPositionRepository(node.Factory));

        await SyncAsync(node, page, blobs, positions);

        deferredWhileApplying.Should().NotBeEmpty().And.OnlyContain(level => level == 1, "an event's commits wait for nothing");
        positions.Unpersisted.Should().Equal([false], "the cursor is written after the full commit");
        using var after = node.Factory.CreateConnection();
        after.ExecuteScalar<long>("PRAGMA synchronous").Should().Be(2, "what is written outside a page is on disk at once, as before");
        after.ExecuteScalar<long>("PRAGMA wal_autocheckpoint").Should().Be(1000);
        after.ExecuteScalar<long>("SELECT COUNT(*) FROM tbl_migration_marker WHERE key = 'received_on_disk'").Should().Be(1);
    }

    [Fact]
    public async Task AnEventThatFails_LeavesItsNeighboursApplied_AndTheirOrder()
    {
        var (basePath, page, blobs) = await BankAndPageAsync();
        await using var node = await OpenAsync(basePath);
        await StoreBlobsAsync(node, blobs);
        var badSignature = page[1];
        badSignature.Signature = new byte[64];
        var noBlob = page[3];
        var missing = JsonSerializer.Deserialize<ArticleEventPayload>(noBlob.Payload)! with { CiphertextSha256 = new string('0', 64) };
        noBlob.Payload = JsonSerializer.Serialize(missing);
        _author.Resign(noBlob);

        var failed = new List<Guid>();
        using (var batch = node.EventApplier.BeginReceiveBatch())
        {
            foreach (var evt in page)
            {
                try { await node.EventApplier.ApplyAsync(evt); }
                catch (Exception ex) when (ex is InvalidDataException or BlobMissingException) { failed.Add(evt.EventId); }
            }
            batch.Persist();
        }

        failed.Should().Equal(badSignature.EventId, noBlob.EventId);
        using var conn = node.Factory.CreateConnection();
        var ofPage = page.Select(e => e.EventId.ToString("D")).ToHashSet();
        conn.Query<string>("SELECT lower(event_id) FROM tbl_event ORDER BY sequence_num").Where(ofPage.Contains)
            .Should().Equal(page.Where(e => !failed.Contains(e.EventId)).Select(e => e.EventId.ToString("D")));
    }

    [Fact]
    public async Task ARunOfAppliesGivesWayToALocalWriteOnce_ForNoLongerThanAsked()
    {
        var gate = new EventWriteGate();
        var none = gate.LetAuthoringGoFirstAsync(-1, TimeSpan.FromMinutes(1));
        none.IsCompleted.Should().BeTrue("nothing local is being written");

        var writing = await gate.EnterAuthoringAsync();
        var waiting = gate.LetAuthoringGoFirstAsync(await none, TimeSpan.FromMinutes(1)).AsTask();
        waiting.IsCompleted.Should().BeFalse("it waits while the write runs");
        writing.Dispose();
        var mark = await waiting.WaitAsync(TimeSpan.FromSeconds(30));

        using var longOne = await gate.EnterAuthoringAsync();
        mark = await gate.LetAuthoringGoFirstAsync(mark, TimeSpan.FromMilliseconds(20)).AsTask().WaitAsync(TimeSpan.FromSeconds(30));
        gate.LetAuthoringGoFirstAsync(mark, TimeSpan.FromMinutes(1)).IsCompleted.Should().BeTrue("a long one is given way to once");
    }

    [Fact]
    public async Task ALocalWriteThatStartedIsGivenWayToBeforeTheNextEventOfAPage()
    {
        var (basePath, page, blobs) = await BankAndPageAsync();
        await using var node = await OpenAsync(basePath);
        await StoreBlobsAsync(node, blobs);
        using var batch = node.EventApplier.BeginReceiveBatch();
        var writing = await node.EventLogger.BeginAuthoringAsync(); // what every write of a person or an agent opens with

        var applying = node.EventApplier.ApplyAsync(page[0]);
        applying.IsCompleted.Should().BeFalse();
        writing.Dispose();

        (await applying.WaitAsync(TimeSpan.FromSeconds(30))).Should().Be(EventApplyResult.Applied);
    }

    [Fact]
    public async Task ABatchThatEndsLeavesTheOneAroundItGivingWay()
    {
        var (basePath, page, blobs) = await BankAndPageAsync();
        await using var node = await OpenAsync(basePath);
        await StoreBlobsAsync(node, blobs);
        using var outer = node.EventApplier.BeginReceiveBatch();
        node.EventApplier.BeginReceiveBatch().Dispose();
        var writing = await node.EventLogger.BeginAuthoringAsync();

        var applying = node.EventApplier.ApplyAsync(page[0]);
        applying.IsCompleted.Should().BeFalse();
        writing.Dispose();

        (await applying.WaitAsync(TimeSpan.FromSeconds(30))).Should().Be(EventApplyResult.Applied);
    }

    [Fact]
    public async Task AControlEventAppliedInABatchWaitsForTheDiskLikeAnyOtherWrite()
    {
        var (basePath, _, _) = await BankAndPageAsync();
        await using var node = await OpenAsync(basePath);
        var during = new List<(long Synchronous, bool Unpersisted)>();
        node.Drain.OnRequest = () => // asked for right after the key row is written, in the apply's own flow
        {
            using var connection = node.Factory.CreateConnection();
            during.Add((connection.ExecuteScalar<long>("PRAGMA synchronous"), ReceiveBatch.AnythingUnpersisted));
        };

        using var batch = node.EventApplier.BeginReceiveBatch();
        (await node.EventApplier.ApplyAsync(_author.NewKey(RandomNumberGenerator.GetBytes(32)))).Should().Be(EventApplyResult.Applied);

        during.Should().Equal((2L, false));
    }

    [Fact]
    public async Task AnEditThatLostIsLookedUpWithoutReadingTheCopiesKept()
    {
        var (basePath, page, blobs) = await BankAndPageAsync();
        await using var node = await OpenAsync(basePath);

        await SyncAsync(node, page, blobs);

        node.CopiesRead.Should().Be(0, "a copy carries the whole text, and an article can keep very many");
        using var conn = node.Factory.CreateConnection();
        conn.ExecuteScalar<long>("SELECT COUNT(*) FROM tbl_conflict_version WHERE lamport_ts IN @lost",
            new { lost = new[] { page[2].LamportTs, page[4].LamportTs } }).Should().Be(2, "the two edits that lost are kept");
    }

    [Fact]
    public void OnlyContentThatStaysInTheDatabaseMayWaitForTheDisk()
    {
        var types = typeof(EventTypes).GetFields().Where(f => f.IsLiteral).Select(f => (string)f.GetRawConstantValue()!).ToList();

        types.Where(EventApplier.MayDefer).Should().BeEquivalentTo(
            "article_create", "article_update", "article_delete", "comment_create", "comment_delete", "folder_create",
            "folder_rename", "folder_delete", "media_create", "media_delete", "media_link", "concept_tag_rename",
            "concept_tag_merge", "concept_tag_delete");
    }

    // ── A bank, and a page another node has for it ────────────────────────────

    private async Task<(string Path, List<SyncEvent> Page, Dictionary<string, byte[]> Blobs)> BankAndPageAsync()
    {
        var path = System.IO.Path.Combine(_dir, $"bank-{Guid.NewGuid():N}.db");
        var blobs = new Dictionary<string, byte[]>();
        var page = new List<SyncEvent>();
        var articles = Enumerable.Range(0, 4).Select(_ => Guid.NewGuid()).ToList();
        await using (var node = await OpenAsync(path))
        {
            await node.InitService.InitializeAsync("admin", "Receiver", "password");
            await node.WhitelistRepo.CreateAsync(_author.Entry("Sender", superadmin: true));
            foreach (var id in articles)
            {
                var created = Write(blobs, EventTypes.ArticleCreate, id, "as created", "/Notes");
                await StoreBlobsAsync(node, blobs);
                await node.EventApplier.ApplyAsync(created);
            }
            using var conn = node.Factory.CreateConnection();
            conn.Execute("PRAGMA wal_checkpoint(TRUNCATE)");
        }
        SqliteConnection.ClearAllPools();

        // Newer edits, edits older than what is here (their text goes to the history), new articles and a deletion.
        page.Add(Write(blobs, EventTypes.ArticleUpdate, articles[0], "newer", "/Notes"));
        page.Add(Write(blobs, EventTypes.ArticleCreate, Guid.NewGuid(), "new", "/Notes/In"));
        page.Add(Older(Write(blobs, EventTypes.ArticleUpdate, articles[1], "older", "/Notes")));
        page.Add(Write(blobs, EventTypes.ArticleUpdate, articles[2], "newer too", "/Elsewhere"));
        page.Add(Older(Write(blobs, EventTypes.ArticleUpdate, articles[1], "older still", "/Notes")));
        page.Add(_author.Clear(EventTypes.ArticleDelete, articles[3], JsonSerializer.Serialize(new ArticleDeletePayload(DateTime.UtcNow))));
        page.Add(Write(blobs, EventTypes.ArticleCreate, Guid.NewGuid(), "last", "/Notes"));
        for (var i = 0; i < page.Count; i++) page[i].SequenceNum = i + 1;
        return (path, page, blobs);
    }

    private SyncEvent Write(Dictionary<string, byte[]> blobs, string type, Guid article, string title, string path)
    {
        var text = RandomNumberGenerator.GetBytes(64);
        var hash = Convert.ToHexString(SHA256.HashData(text)).ToLowerInvariant();
        blobs[hash] = text;
        return _author.Clear(type, article, JsonSerializer.Serialize(new ArticleEventPayload(title, path, ["tag"], null,
            Convert.ToBase64String(new byte[12]), Convert.ToBase64String(new byte[60]), Convert.ToBase64String(new byte[12]),
            "A", DateTime.UtcNow, DateTime.UtcNow, CiphertextSha256: hash)));
    }

    private SyncEvent Older(SyncEvent evt)
    {
        evt.LamportTs -= 900; // before the creations
        return _author.Resign(evt);
    }

    // ── A node over a file, and its pull ──────────────────────────────────────

    private sealed class Node(string path) : SyncTestFixture, IAsyncDisposable
    {
        public Action? WhileApplying;
        public int CopiesRead;
        protected override DbConnectionFactory CreateFactory() => new(path);
        protected override IConflictVersionRepository ApplierConflictRepository(IConflictVersionRepository repository)
        {
            var watched = System.Reflection.DispatchProxy.Create<IConflictVersionRepository, WatchedCopies>();
            var proxy = (WatchedCopies)(object)watched;
            (proxy.Inner, proxy.Read) = (repository, () => CopiesRead++);
            return watched;
        }
        protected override IMediaRepository ApplierMediaRepository(IMediaRepository repository)
        {
            var watched = System.Reflection.DispatchProxy.Create<IMediaRepository, Watched>();
            var proxy = (Watched)(object)watched;
            (proxy.Inner, proxy.Watch) = (repository, () => WhileApplying?.Invoke());
            return watched;
        }

        async ValueTask IAsyncDisposable.DisposeAsync()
        {
            await DisposeAsync();
            Factory.Dispose();
        }
    }

    private static async Task<Node> OpenAsync(string path)
    {
        var node = new Node(path);
        await node.InitializeAsync();
        return node;
    }

    private static async Task StoreBlobsAsync(Node node, Dictionary<string, byte[]> blobs)
    {
        var store = new BlobRepository(node.Factory);
        foreach (var data in blobs.Values) await store.StoreAsync(data);
    }

    private async Task SyncAsync(Node node, List<SyncEvent> page, Dictionary<string, byte[]> blobs, ISyncPositionRepository? positions = null)
    {
        var client = new SyncClient(node.NodeRepo, node.EventLogRepo, positions ?? new SyncPositionRepository(node.Factory),
            new SyncPushPositionRepository(node.Factory), node.EventApplier, new AnySignature(), NullLogger<SyncClient>.Instance,
            new PeerNewerProtocolState(), node.QuarantineRepo, new BlobRepository(node.Factory));
        using var http = new HttpClient(new Sender(_author, page, blobs));
        await client.SyncWithAsync(http, "http://sender.local", _author.NodeId);
    }

    /// <summary>Every event recorded is applied, and the cursor covers only recorded ones. Returns how many of the page are here.</summary>
    private async Task<long> AssertWholeAsync(Node node, List<SyncEvent> page)
    {
        using var conn = node.Factory.CreateConnection();
        var here = new List<SyncEvent>();
        foreach (var evt in page)
            if (await node.EventLogRepo.ExistsAsync(evt.EventId)) here.Add(evt);
        here.Select(e => e.SequenceNum).Should().Equal(Enumerable.Range(1, here.Count).Select(i => (long)i), "what is lost is what came last");
        var cursor = conn.ExecuteScalar<long?>("SELECT last_sequence_num FROM tbl_sync_position") ?? 0;
        cursor.Should().BeLessThanOrEqualTo(here.Count, "the cursor is not ahead of the events");
        foreach (var evt in here)
        {
            var article = await node.ArticleRepo.GetByIdAsync(evt.ArticleId!.Value, includeDeleted: true);
            article.Should().NotBeNull($"event {evt.SequenceNum} is recorded");
            article!.LamportTs.Should().BeGreaterThanOrEqualTo(evt.LamportTs);
        }
        return here.Count;
    }

    private static async Task<string> StateAsync(Node node)
    {
        using var conn = node.Factory.CreateConnection();
        var state = new StringBuilder(node.FolderRows());
        foreach (var sql in new[]
                 {
                     "SELECT id || ' ' || title || ' ' || status || ' ' || lamport_ts || ' ' || source_node_id FROM tbl_article ORDER BY id",
                     "SELECT article_id || ' ' || ciphertext_hash FROM tbl_article_body ORDER BY 1",
                     "SELECT article_id || ' ' || ciphertext_hash || ' ' || title || ' ' || replaced_kind FROM tbl_article_version ORDER BY 1",
                     "SELECT article_id || ' ' || lamport_ts FROM tbl_conflict_version ORDER BY 1",
                     "SELECT lower(event_id) FROM tbl_event ORDER BY 1",
                     "SELECT CAST(last_sequence_num AS TEXT) FROM tbl_sync_position",
                 })
            state.Append('\n').AppendJoin('\n', await conn.QueryAsync<string>(sql));
        return state.ToString();
    }

    /// <summary>Where each commit ends in a write-ahead log: a header of 32 bytes, then frames of 24 bytes and a page; a
    /// commit's last frame says the size of the database.</summary>
    private static IEnumerable<int> CommitEnds(byte[] log)
    {
        var frame = 24 + BinaryPrimitives.ReadInt32BigEndian(log.AsSpan(8));
        for (var at = 32; at + frame <= log.Length; at += frame)
            if (BinaryPrimitives.ReadInt32BigEndian(log.AsSpan(at + 4)) != 0) yield return at + frame;
    }

    private sealed class AnySignature : INodeAuthSigner
    {
        public byte[] SignChallenge(NodeIdentity identity, byte[] challengePayload) => new byte[64];
    }

    /// <summary>The other node: the events after the position asked for, and the blobs asked for.</summary>
    private sealed class Sender(StepAAuthor author, List<SyncEvent> page, Dictionary<string, byte[]> blobs) : HttpMessageHandler
    {
        private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            switch (request.RequestUri!.AbsolutePath)
            {
                case "/api/sync/identity":
                    return Ok(new { nodeId = author.NodeId, displayName = "Sender", ed25519PublicKeyB64 = Convert.ToBase64String(author.PublicKey), protocolVersion = SyncProtocolVersion.Current });
                case "/api/sync/challenge":
                    return Ok(new { challenge = Convert.ToBase64String(new byte[32]), serverNodeId = author.NodeId });
                case "/api/sync/authenticate":
                    return Ok(new { token = "t" });
                case "/api/sync/events" when request.Method == HttpMethod.Get:
                    var after = long.Parse(request.RequestUri.Query.Split("afterSequence=")[1]);
                    return Ok(page.Where(e => e.SequenceNum > after).ToList());
                case "/api/sync/blobs/get":
                    using (var asked = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct)))
                        return Ok(new
                        {
                            blobs = asked.RootElement.GetProperty("hashes").EnumerateArray()
                                .Select(h => new { hash = h.GetString()!, data = Convert.ToBase64String(blobs[h.GetString()!]) }).ToList(),
                        });
                case "/api/sync/report-position":
                    return new HttpResponseMessage(HttpStatusCode.OK);
                default:
                    return new HttpResponseMessage(HttpStatusCode.NotFound);
            }
        }

        private static HttpResponseMessage Ok(object value) =>
            new(HttpStatusCode.OK) { Content = new StringContent(JsonSerializer.Serialize(value, value.GetType(), Web), Encoding.UTF8, "application/json") };
    }

    private sealed class WatchedPositions(ISyncPositionRepository inner) : ISyncPositionRepository
    {
        public List<bool> Unpersisted { get; } = [];

        public Task UpsertAsync(SyncPosition position)
        {
            Unpersisted.Add(ReceiveBatch.AnythingUnpersisted);
            return inner.UpsertAsync(position);
        }

        public Task<SyncPosition?> GetAsync(Guid remoteNodeId) => inner.GetAsync(remoteNodeId);
        public Task<bool> TryAdoptAsync(Guid remoteNodeId, long lastSequenceNum) => inner.TryAdoptAsync(remoteNodeId, lastSequenceNum);
        public Task<List<SyncPosition>> GetAllAsync() => inner.GetAllAsync();
        public Task<List<(Guid NodeId, long LastSequenceNum, DateTime UpdatedAt)>> GetAllActivePositionsAsync() => inner.GetAllActivePositionsAsync();
    }

    public class WatchedCopies : System.Reflection.DispatchProxy
    {
        public IConflictVersionRepository Inner = null!;
        public Action Read = null!;

        protected override object? Invoke(System.Reflection.MethodInfo? method, object?[]? args)
        {
            if (method!.Name == nameof(IConflictVersionRepository.GetByArticleIdAsync)) Read();
            return method.Invoke(Inner, args);
        }
    }

    public class Watched : System.Reflection.DispatchProxy
    {
        public IMediaRepository Inner = null!;
        public Action Watch = null!;

        protected override object? Invoke(System.Reflection.MethodInfo? method, object?[]? args)
        {
            if (method!.Name == nameof(IMediaRepository.AttachAwaitingAsync)) Watch(); // called for every article event
            return method.Invoke(Inner, args);
        }
    }
}
