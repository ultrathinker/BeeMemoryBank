using System.Text;
using System.Text.Json.Nodes;
using BeeMemoryBank.Core.Interfaces;
using BeeMemoryBank.Core.Models;
using BeeMemoryBank.Core.Services;
using BeeMemoryBank.Crypto;
using BeeMemoryBank.Storage.Sqlite;
using Dapper;

namespace BeeMemoryBank.Sync.Tests;

/// <summary>
/// Three devices do random things with folders and articles and exchange now and then; other devices get all of it in random
/// orders. One of the three may be a release (2.12, 2.13) that writes none of the newer event fields. Whatever the order,
/// nobody is shown the title of an article whose folder is closed to them: a deleted one by the folder of the deletion, a
/// live one by the folder it was written into while nobody has deleted that. All devices end the same, and computing the
/// folders again from what was recorded changes nothing.
/// </summary>
public class RandomNameOrderTests
{
    private sealed class Node : SyncTestFixture { }

    private const string Password = "syncTestPassword";
    private static readonly string[] Names = ["P", "Q", "R"];
    private static readonly string[] Denied = ["/P", "/Q", "/R", "/P/Sub", "/Q/Sub", "/R/Sub"];

    public static TheoryData<int, bool> Scenarios
    {
        get
        {
            var data = new TheoryData<int, bool>();
            foreach (var nested in new[] { false, true })
                foreach (var seed in Enumerable.Range(1, 30))
                    data.Add(seed, nested);
            return data;
        }
    }

    [Theory]
    [MemberData(nameof(Scenarios))]
    public async Task RandomFolderWork_ShowsNoClosedTitle_AndEndsTheSame(int seed, bool nested)
    {
        var rng = new Random(seed);
        var world = await World.CreateAsync(rng, oldAuthor: seed % 3 == 0 ? 2 : -1, nested);
        try
        {
            for (var step = 0; step < 14; step++) await world.StepAsync();
            var states = new List<(string Order, string State)>();
            var breaches = new List<string>();
            for (var observer = 0; observer < 5; observer++)
            {
                // Three orders that respect what each author knew, two that keep only each author's own order.
                var order = world.Order(causal: observer < 3);
                using var node = await world.ObserveAsync(order);
                breaches.AddRange(node.Breaches(world).Select(b => $"observer {observer}: {b}"));
                states.Add((string.Join(",", order), node.State(world)));
                var (before, after) = await node.RebuildAsync();
                after.Should().Be(before, $"seed {seed}, order {string.Join(",", order)}: computing again changes nothing; events:\n{world.Describe()}");
            }

            breaches.Should().BeEmpty($"seed {seed}; events:\n{world.Describe()}");
            foreach (var (order, state) in states.Skip(1))
                state.Should().Be(states[0].State, $"seed {seed}, order {order} and order {states[0].Order}; events:\n{world.Describe()}");
        }
        finally { world.Dispose(); }
    }

    private sealed record Made(SyncEvent Event, int Author, HashSet<int> Before, string Text);

    private sealed class World(Random rng, int oldAuthor, bool nested) : IDisposable
    {
        private readonly Node[] _authors = [new(), new(), new()];
        private readonly NodeIdentity[] _identities = new NodeIdentity[3];
        private readonly HashSet<int>[] _has = [[], [], []];
        private readonly HashSet<Guid> _recorded = [];
        private int _articles;

        public List<Made> Log { get; } = [];

        /// <summary>For each article deletion event, the folder its author deleted it from; none for a release that says none.</summary>
        public Dictionary<Guid, Guid?> DeletedFrom { get; } = [];

        /// <summary>For each article write, the folder its author wrote into; none for the root.</summary>
        public Dictionary<Guid, Guid> WrittenInto { get; } = [];

        public static async Task<World> CreateAsync(Random rng, int oldAuthor, bool nested)
        {
            var world = new World(rng, oldAuthor, nested);
            for (var i = 0; i < 3; i++)
            {
                var node = world._authors[i];
                await node.InitializeAsync();
                if (i == 0)
                    await node.InitService.InitializeAsync("admin", "N0", Password);
                else
                    await JoinAsync(world._authors[0], node, $"N{i}");
                // Node ids decide between writes of one Lamport number: taken from the seed, so that a seed replays.
                var id = new byte[16];
                rng.NextBytes(id);
                using (var conn = node.Factory.CreateConnection())
                {
                    var identity = NewIdentity($"N{i}");
                    conn.Execute(
                        """
                        UPDATE tbl_node_identity SET node_id = @nodeId, ed25519_public_key = @pub, ed25519_private_key = @priv,
                               ed25519_private_key_iv = NULL, ed25519_private_key_v = 0
                        """,
                        new { nodeId = new Guid(id), pub = identity.Ed25519PublicKey, priv = identity.Ed25519PrivateKey });
                }
                await node.Session.UnlockAsync(Password);
                world._identities[i] = (await node.NodeRepo.GetAsync())!;
            }
            for (var i = 0; i < 3; i++)
                for (var j = 0; j < 3; j++)
                    if (i != j) await TrustAsync(world._authors[i], world._identities[j]);

            // Known to all three before they go apart.
            var first = world._authors[0];
            await first.FolderService.CreateAsync("/P");
            await first.FolderService.CreateAsync("/Q");
            if (nested) await first.FolderService.CreateAsync("/P/Sub");
            await world.RecordAsync(0, "A makes the first folders");
            foreach (var path in nested ? new[] { "/P", "/Q", "/P/Sub" } : ["/P", "/Q"])
            {
                await first.ArticleService.CreateAsync($"n{++world._articles}", path, [], "body");
                await world.RecordAsync(0, $"A writes n{world._articles} into {path}");
            }
            await world.PullAsync(1, 0);
            await world.PullAsync(2, 0);
            return world;
        }

        /// <summary>A second device of the same bank: the host's users and key slots, so the same master key, and its own identity.</summary>
        private static async Task JoinAsync(SyncTestFixture host, SyncTestFixture joiner, string name)
        {
            using (var hostConn = host.Factory.CreateConnection())
            using (var conn = joiner.Factory.CreateConnection())
            {
                conn.Execute(joiner.Factory.AttachStatement(((Microsoft.Data.Sqlite.SqliteConnection)hostConn).DataSource, "host"));
                conn.Execute("INSERT INTO tbl_user SELECT * FROM host.tbl_user");
                conn.Execute("INSERT INTO tbl_key_slot SELECT * FROM host.tbl_key_slot");
                conn.Execute("DETACH DATABASE host");
            }
            await joiner.NodeRepo.CreateAsync(NewIdentity(name));
        }

        public static NodeIdentity NewIdentity(string name)
        {
            var (pub, priv) = Ed25519Signer.GenerateKeyPair();
            return new NodeIdentity
            {
                NodeId = Guid.NewGuid(), DisplayName = name, Ed25519PublicKey = pub, Ed25519PrivateKey = priv, Ed25519PrivateKeyV = 0,
                CreatedAt = DateTime.UtcNow, InitialSyncCompleted = true, DekEpoch = 1,
            };
        }

        private static async Task TrustAsync(SyncTestFixture node, NodeIdentity other) =>
            await node.WhitelistRepo.CreateAsync(new WhitelistEntry
            {
                NodeId = other.NodeId, DisplayName = other.DisplayName, Ed25519PublicKey = other.Ed25519PublicKey,
                Status = "A", IsSuperadmin = true, CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow,
            });

        public async Task StepAsync()
        {
            var i = rng.Next(3);
            var node = _authors[i];
            var who = "ABC"[i];
            var folders = Query<(string Id, string Path)>(node,
                "SELECT id, path FROM tbl_folder WHERE status = 'A' AND path <> '/' AND path NOT LIKE '/.%' ORDER BY path");
            var live = Query<(string Id, string Title)>(node, "SELECT id, title FROM tbl_article WHERE status = 'A' ORDER BY title");
            var text = "";
            try
            {
                switch (rng.Next(9))
                {
                    case 0:
                    {
                        var path = "/" + Pick(Names) + (nested && rng.Next(3) == 0 ? "/Sub" : "");
                        text = $"{who} makes {path}";
                        await node.FolderService.CreateAsync(path);
                        break;
                    }
                    case 1 when folders.Count > 0:
                    case 2 when folders.Count > 0:
                    {
                        var folder = Pick(folders);
                        var name = Pick(Names);
                        text = $"{who} renames {folder.Path} to {name}";
                        await node.FolderService.RenameAsync(Guid.Parse(folder.Id), name);
                        break;
                    }
                    case 3 when folders.Count > 0:
                    {
                        var folder = Pick(folders);
                        var withArticles = rng.Next(2) == 0;
                        text = $"{who} deletes {folder.Path}{(withArticles ? " and its articles" : "")}";
                        if (withArticles)
                        {
                            var inside = Query<string>(node,
                                "SELECT a.id FROM tbl_article a JOIN tbl_folder f ON f.id = a.folder_id WHERE a.status = 'A' AND (f.path = @path OR f.path LIKE @path || '/%')",
                                new { path = folder.Path });
                            foreach (var id in inside) await DeleteArticleAsync(i, Guid.Parse(id), $"{who} deletes an article of {folder.Path}");
                        }
                        await node.FolderService.DeleteAsync(Guid.Parse(folder.Id));
                        break;
                    }
                    case 4 when folders.Count > 0:
                    {
                        var path = Pick(folders).Path;
                        text = $"{who} writes n{++_articles} into {path}";
                        await node.ArticleService.CreateAsync($"n{_articles}", path, [], "body");
                        break;
                    }
                    case 5 when live.Count > 0:
                    {
                        var article = Pick(live);
                        text = $"{who} edits {article.Title}";
                        await node.ArticleService.UpdateAsync(Guid.Parse(article.Id), title: article.Title, plaintext: $"body {Log.Count}");
                        break;
                    }
                    case 6 when live.Count > 0:
                    {
                        var article = Pick(live);
                        await DeleteArticleAsync(i, Guid.Parse(article.Id), $"{who} deletes {article.Title}");
                        break;
                    }
                    default:
                    {
                        var from = (i + 1 + rng.Next(2)) % 3;
                        await PullAsync(i, from);
                        break;
                    }
                }
            }
            catch (InvalidOperationException) { /* a name a neighbour has, a folder that exists: the person is told no */ }
            if (text.Length > 0) await RecordAsync(i, text);
        }

        private async Task DeleteArticleAsync(int author, Guid article, string text)
        {
            var node = _authors[author];
            var folder = Query<string?>(node, "SELECT folder_id FROM tbl_article WHERE id = @article", new { article }).Single();
            await node.ArticleService.DeleteAsync(article);
            var before = Log.Count;
            await RecordAsync(author, text);
            foreach (var made in Log.Skip(before).Where(m => m.Event.EventType == EventTypes.ArticleDelete))
                DeletedFrom[made.Event.EventId] = author == oldAuthor || folder == null ? null : Guid.Parse(folder);
        }

        /// <summary>Takes what the node has authored since the last call into the common log.</summary>
        private async Task RecordAsync(int author, string text)
        {
            var node = _authors[author];
            foreach (var evt in await node.EventLogRepo.GetAfterSequenceAsync(0, 1000))
            {
                if (evt.NodeId != _identities[author].NodeId || !_recorded.Add(evt.EventId)) continue;
                if (author == oldAuthor) await AsAnOlderReleaseAsync(author, evt);
                if (evt.EventType is EventTypes.ArticleCreate or EventTypes.ArticleUpdate
                    && Query<string?>(node, "SELECT folder_id FROM tbl_article WHERE id = @article", new { article = evt.ArticleId }).Single() is { } into)
                    WrittenInto[evt.EventId] = Guid.Parse(into);
                Log.Add(new Made(evt, author, [.. _has[author]], $"{text} [{evt.EventType} L{evt.LamportTs}]"));
                _has[author].Add(Log.Count - 1);
            }
        }

        private async Task AsAnOlderReleaseAsync(int author, SyncEvent evt)
        {
            var payload = JsonNode.Parse(evt.Payload)!.AsObject();
            var newer = evt.EventType switch
            {
                EventTypes.ArticleCreate or EventTypes.ArticleUpdate => new[] { "folder_base", "folder_id", "folder_key" },
                EventTypes.ArticleDelete => ["tree_path", "folder_id", "folder_key"],
                EventTypes.FolderRename => ["kind", "folder_key"],
                EventTypes.FolderDelete => ["folder_key"],
                _ => [],
            };
            if (newer.Count(payload.Remove) == 0) return;
            evt.Payload = payload.ToJsonString();
            var node = _authors[author];
            evt.Signature = await NodeIdentityVault.SignWithIdentityOrGetDekRetryAsync(
                _identities[author], node.NodeRepo, node.Session.GetMasterDek, EventSignature.BuildPayload(evt));
        }

        /// <summary>Everything <paramref name="from"/> has goes to <paramref name="to"/>, in an order that respects who knew what.</summary>
        private async Task PullAsync(int to, int from)
        {
            foreach (var index in _has[from].Except(_has[to]).Order().ToList())
            {
                await _authors[to].ApplyFromAsync(_authors[Log[index].Author], Log[index].Event);
                _has[to].Add(index);
            }
        }

        /// <summary>A random order of all events: each after what its author knew, or only after the author's earlier ones.</summary>
        public List<int> Order(bool causal)
        {
            var order = new List<int>();
            var done = new HashSet<int>();
            while (order.Count < Log.Count)
            {
                var ready = Enumerable.Range(0, Log.Count).Where(k => !done.Contains(k)
                    && (causal ? Log[k].Before.IsSubsetOf(done) : Log.Take(k).Select((m, n) => (m, n)).All(p => p.m.Author != Log[k].Author || done.Contains(p.n))))
                    .ToList();
                var next = Pick(ready);
                order.Add(next);
                done.Add(next);
            }
            return order;
        }

        private IEnumerable<Made> Newest(Guid article, params string[] types) => Log
            .Where(m => m.Event.ArticleId == article && types.Contains(m.Event.EventType))
            .OrderByDescending(m => m.Event.LamportTs).ThenByDescending(m => m.Event.NodeId.ToString(), StringComparer.OrdinalIgnoreCase);

        /// <summary>The newest deletion of an article: the one every node goes by.</summary>
        public Made? DeletionOf(Guid article) => Newest(article, EventTypes.ArticleDelete).FirstOrDefault();

        /// <summary>The newest write of an article: the one that says where a live one is.</summary>
        public Made? WriteOf(Guid article) => Newest(article, EventTypes.ArticleCreate, EventTypes.ArticleUpdate).FirstOrDefault();

        /// <summary>
        /// The folder a deleted article was deleted from, as far as anyone can know: the newest deletion says, or, when that one
        /// names none, the newest before it that does with nothing written in between.
        /// </summary>
        public Guid? FolderDeletedFrom(Guid article)
        {
            var deletions = Newest(article, EventTypes.ArticleDelete).ToList();
            var placed = deletions.FirstOrDefault(d => DeletedFrom.GetValueOrDefault(d.Event.EventId) != null);
            if (placed == null) return null;
            var writtenSince = Newest(article, EventTypes.ArticleCreate, EventTypes.ArticleUpdate).Any(w =>
                new RowVersion(w.Event.LamportTs, w.Event.NodeId).IsNewerThan(new RowVersion(placed.Event.LamportTs, placed.Event.NodeId))
                && new RowVersion(deletions[0].Event.LamportTs, deletions[0].Event.NodeId).IsNewerThan(new RowVersion(w.Event.LamportTs, w.Event.NodeId)));
            return writtenSince ? null : DeletedFrom[placed.Event.EventId];
        }

        /// <summary>A release that writes no new field names no folder and no path in a deletion.</summary>
        public bool SaysNoPlace(Made? deletion) => deletion?.Author == oldAuthor;

        /// <summary>The folder was made by somebody by name, so every device knows it by this id.</summary>
        public bool WasMade(Guid folder) => FolderEvents(EventTypes.FolderCreate).Any(f => f.Folder == folder);

        /// <summary>A deletion named one of these folders, or a folder above a path one of them was given.</summary>
        public bool SomebodyDeleted(HashSet<Guid> folders)
        {
            var paths = FolderEvents(EventTypes.FolderCreate).Concat(FolderEvents(EventTypes.FolderRename))
                .Where(f => folders.Contains(f.Folder)).Select(f => f.Path).ToList();
            return FolderEvents(EventTypes.FolderDelete).Any(d =>
                folders.Contains(d.Folder) || paths.Any(p => p.StartsWith(d.Path + "/", StringComparison.Ordinal)));
        }

        private IEnumerable<(Guid Folder, string Path)> FolderEvents(string type) => Log.Where(m => m.Event.EventType == type).Select(m =>
        {
            var payload = JsonNode.Parse(m.Event.Payload)!;
            return (Guid.Parse((string)payload["folder_id"]!), (string)(payload["new_path"] ?? payload["path"])!);
        });

        public async Task<Observer> ObserveAsync(List<int> order)
        {
            var node = new Node();
            await node.InitializeAsync();
            await node.NodeRepo.CreateAsync(NewIdentity("observer"));
            foreach (var identity in _identities) await TrustAsync(node, identity);
            foreach (var index in order)
                await node.ApplyFromAsync(_authors[Log[index].Author], Log[index].Event);
            return new Observer(node);
        }

        public string Describe()
        {
            var text = new StringBuilder();
            for (var k = 0; k < Log.Count; k++)
                text.AppendLine($"  {k}: {Log[k].Text} after {string.Join(" ", Log[k].Before.Order())}");
            return text.ToString();
        }

        private T Pick<T>(IReadOnlyList<T> from) => from[rng.Next(from.Count)];

        public void Dispose()
        {
            foreach (var node in _authors) node.DisposeAsync().GetAwaiter().GetResult();
        }
    }

    private static List<T> Query<T>(SyncTestFixture node, string sql, object? args = null)
    {
        using var conn = node.Factory.CreateConnection();
        return conn.Query<T>(sql, args).ToList();
    }

    private sealed class Observer(Node node) : IDisposable
    {
        private Dictionary<Guid, (string? Path, Guid[] Ids)>? _folders;

        /// <summary>The folder somebody knows by this id, as this device has it.</summary>
        private (string? Path, Guid[] Ids) Folder(Guid id)
        {
            if (_folders == null)
            {
                using var conn = node.Factory.CreateConnection();
                _folders = FolderRepository.FolderIdentitiesAsync(conn).GetAwaiter().GetResult();
            }
            return _folders.GetValueOrDefault(id, (null, [id]));
        }

        private bool Sees(Guid article, string denied)
        {
            var holder = new CallerScopeHolder
            {
                Scope = new HttpCallerScope(isSuperadmin: false, denyPaths: new HashSet<string> { denied }, allowPaths: []),
            };
            return new ArticleRepository(node.Factory, holder).GetByIdAsync(article, includeDeleted: true).GetAwaiter().GetResult() != null;
        }

        /// <summary>
        /// A live article shown to someone the folder it was written into is closed to, though nobody deleted that folder
        /// (a deleted folder's articles go to the root, where they are for whoever sees the root).
        /// </summary>
        private IEnumerable<string> OutOfItsFolder(World world)
        {
            foreach (var (id, title) in Query<(string, string)>(node, "SELECT id, title FROM tbl_article WHERE status = 'A'"))
            {
                if (world.WriteOf(Guid.Parse(id)) is not { } write || !world.WrittenInto.TryGetValue(write.Event.EventId, out var folder)
                    || !world.WasMade(folder)) continue;
                var (now, shownAs) = Folder(folder);
                if (world.SomebodyDeleted([.. shownAs, folder])) continue;
                if (now == null)
                    yield return $"{title}: the folder it was written into is gone, though nobody deleted it";
                else if (Sees(Guid.Parse(id), now))
                    yield return $"{title} is shown to someone denied {now}, the folder it was written into";
            }
        }

        /// <summary>An article shown to someone its folder is closed to: a deleted one by the folder of the deletion.</summary>
        public IEnumerable<string> Breaches(World world)
        {
            foreach (var breach in OutOfItsFolder(world)) yield return breach;
            foreach (var (id, title) in Query<(string, string)>(node, "SELECT id, title FROM tbl_article WHERE status = 'D'"))
            {
                var from = world.FolderDeletedFrom(Guid.Parse(id));
                var now = from is { } folder ? Folder(folder).Path : null;
                foreach (var denied in Denied)
                {
                    var closed = now == null || now == denied || now.StartsWith(denied + "/", StringComparison.Ordinal);
                    if (closed && Sees(Guid.Parse(id), denied))
                        yield return $"{title} is shown to someone denied {denied}; its folder of the deletion is at {now ?? "(gone or unknown)"}";
                }
            }
        }

        public Task<(string Before, string After)> RebuildAsync() => node.RebuildFoldersAsync();

        /// <summary>What two devices that got the same events must agree on.</summary>
        public string State(World world)
        {
            var text = new StringBuilder();
            text.AppendLine("folders");
            foreach (var path in Query<string>(node, "SELECT path FROM tbl_folder WHERE status = 'A' AND path <> '/' AND path NOT LIKE '/.%' ORDER BY path"))
                text.AppendLine("  " + path);
            text.AppendLine("articles");
            foreach (var row in Query<(string Id, string Title, string Status, string Place, string Trash)>(node,
                         $"""
                         SELECT a.id, a.title, a.status,
                                CASE WHEN a.status = 'A' THEN COALESCE(f.path, '/') ELSE a.tree_path END,
                                CASE WHEN a.status = 'A' THEN '' ELSE COALESCE({ArticleRepository.TrashFolderPathSql}, '-') END
                         FROM tbl_article a LEFT JOIN tbl_folder f ON f.id = a.folder_id ORDER BY a.title, a.id
                         """))
            {
                // The path such a deletion leaves in the trash is whatever stood there: docs/sync.md, mixed versions.
                var place = row.Status == "D" && world.SaysNoPlace(world.DeletionOf(Guid.Parse(row.Id))) ? "(as kept)" : row.Place;
                text.Append($"  {row.Title} {row.Status} {place} {row.Trash} hidden from:");
                foreach (var denied in Denied)
                    if (!Sees(Guid.Parse(row.Id), denied)) text.Append(' ').Append(denied);
                text.AppendLine();
            }
            return text.ToString();
        }

        public void Dispose() => node.DisposeAsync().GetAwaiter().GetResult();
    }
}
