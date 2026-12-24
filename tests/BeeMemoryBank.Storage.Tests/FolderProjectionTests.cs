using BeeMemoryBank.Core.Models;
using BeeMemoryBank.Core.Services;
using BeeMemoryBank.Storage.Folders;
using BeeMemoryBank.Storage.Sqlite;
using Dapper;

namespace BeeMemoryBank.Storage.Tests;

/// <summary>
/// The rows as operations and writes are applied one at a time, in any order and in batches of any size, against what
/// <see cref="FolderTree"/> says of them all, and against computing them again. The applying reads only part of what was
/// recorded wherever it can; this is what says it may.
/// </summary>
public class FolderProjectionTests
{
    private static readonly Guid A = new("aaaaaaaa-0000-0000-0000-000000000000");
    private static readonly Guid B = new("bbbbbbbb-0000-0000-0000-000000000000");
    private static readonly Guid C = new("cccccccc-0000-0000-0000-000000000000");
    private static readonly Guid[] Folders = [Id(1), Id(2), Id(3), Id(4), Id(5)];
    // The last one is in the trash all along.
    private static readonly Guid[] Articles = [Id(101), Id(102), Id(103), Id(104)];

    private static Guid Id(int n) => new(n, 0, 0, new byte[8]);

    public static TheoryData<int> Seeds()
    {
        var seeds = new TheoryData<int>();
        for (var block = 0; block < 12; block++) seeds.Add(block);
        return seeds;
    }

    [Theory]
    [MemberData(nameof(Seeds))]
    public async Task AppliedOneAtATime_TheRowsAreThoseOfAllOfIt_AndComputingAgainChangesNothing(int block)
    {
        DapperConfig.Configure();
        for (var seed = block * 25; seed < (block + 1) * 25; seed++)
        {
            var random = new Random(seed);
            var operations = RandomOps(random);
            // Every other set arrives in the order it was made in, but for a few stragglers: the common case of sync.
            var order = seed % 2 == 0
                ? operations.OrderBy(_ => random.Next()).ToList()
                : operations.OrderBy(o => o.Version.LamportTs + (random.Next(5) == 0 ? 40 : 0)).ToList();

            using var factory = DbConnectionFactory.CreateInMemory($"bmb_projection_{Guid.NewGuid():N}");
            await new MigrationRunner(factory).RunMigrationsAsync();
            await InsertArticlesAsync(factory);
            var repository = new FolderRepository(factory, new CallerScopeHolder());

            var newest = new Dictionary<Guid, RowVersion>();
            IDisposable? batch = null;
            foreach (var op in order)
            {
                if (random.Next(6) == 0)
                {
                    batch?.Dispose();
                    batch = random.Next(2) == 0 ? null : repository.BeginFolderBatch();
                }
                await ApplyAsync(repository, op, newest);
            }
            batch?.Dispose();

            var applied = Rows(factory);
            await repository.RebuildFoldersAsync();
            Rows(factory).Should().Be(applied, $"seed {seed}: computing again changes nothing\n{Describe(order)}");
            Seen(factory).Should().Be(Expected(operations), $"seed {seed}\n{Describe(order)}");
        }
    }

    /// <summary>
    /// The same over a bank taken into the history as it stood: a deleted and a live row of one path, another live row, an
    /// article in one of them and a trashed article whose folder's row is newer than its deletion.
    /// </summary>
    [Theory]
    [MemberData(nameof(Seeds))]
    public async Task OverABankFromBeforeTheHistory_TheRowsAreThoseOfAllOfIt_AndComputingAgainChangesNothing(int block)
    {
        DapperConfig.Configure();
        var (dead, live, other) = (Id(20), Id(21), Id(22));
        for (var seed = block * 25; seed < (block + 1) * 25; seed++)
        {
            var random = new Random(seed);
            using var factory = DbConnectionFactory.CreateInMemory($"bmb_projection_{Guid.NewGuid():N}");
            await new MigrationRunner(factory).RunMigrationsAsync();
            await InsertArticlesAsync(factory);

            RowVersion At(int from, int to) => new(random.Next(from, to), C);
            var (deadAt, liveAt, otherAt, writtenAt) = (At(1, 40), At(20, 40), At(1, 40), At(1, 19));
            var (deletedAt, trashedFrom) = (At(1, 19), random.Next(2) == 0 ? live : dead);
            var trashedRow = trashedFrom == live ? liveAt : deadAt;
            // Lower than the row's: the folder was changed after the article was deleted from it.
            if (deletedAt.LamportTs >= trashedRow.LamportTs) deletedAt = new(trashedRow.LamportTs - 1, C);

            using (var conn = factory.CreateConnection())
            {
                async Task Row(Guid id, string path, RowVersion version, string status) =>
                    await conn.ExecuteAsync(
                        @"INSERT INTO tbl_folder (id, path, name, status, lamport_ts, source_node_id, created_at, updated_at)
                          VALUES (@id, @path, @name, @status, @ts, @node, @at, @at)",
                        new { id, path, name = path[1..], status, ts = version.LamportTs, node = version.SourceNodeId, at = DateTime.UtcNow });
                await Row(dead, "/a", deadAt, "D");
                await Row(live, "/a", liveAt, "A");
                await Row(other, "/b", otherAt, "A");
                await conn.ExecuteAsync("UPDATE tbl_article SET folder_id = @other, tree_path = '/b', lamport_ts = @ts, source_node_id = @C WHERE id = @id",
                    new { id = Articles[0], other, ts = writtenAt.LamportTs, C });
                await conn.ExecuteAsync("UPDATE tbl_article SET trash_folder_id = @trashedFrom, tree_path = '/a', lamport_ts = @ts, source_node_id = @C WHERE id = @id",
                    new { id = Articles[^1], trashedFrom, ts = deletedAt.LamportTs, C });
                using var tx = conn.BeginTransaction();
                await FolderRepository.AdoptAsync(conn, tx);
                tx.Commit();
            }

            var taken = new List<FolderOp>
            {
                FolderOp.Row(dead, "/a", deadAt, deleted: true), FolderOp.Row(live, "/a", liveAt), FolderOp.Row(other, "/b", otherAt),
                FolderOp.Write(Articles[0], other, "/b", writtenAt) with { Key = FolderTree.RowKey("/b") },
                FolderOp.Lookup(Articles[^1], trashedFrom, "/a", deletedAt) with { Key = FolderTree.RowKey("/a") },
            };
            // Versions of the taken rows are not used again.
            var operations = RandomOps(random).Where(o => taken.All(t => t.Version != o.Version))
                .Select(o => o.Kind is FolderOpKind.Relocate or FolderOpKind.Delete && random.Next(2) == 0
                    ? o with { FolderId = random.Next(3) switch { 0 => live, 1 => other, _ => Id(23) }, Key = FolderTree.RowKey("/a") }
                    : o).ToList();

            var repository = new FolderRepository(factory, new CallerScopeHolder());
            var newest = new Dictionary<Guid, RowVersion> { [Articles[0]] = writtenAt };
            foreach (var op in operations.OrderBy(_ => random.Next()))
                await ApplyAsync(repository, op, newest);

            var applied = Rows(factory);
            await repository.RebuildFoldersAsync();
            Rows(factory).Should().Be(applied, $"seed {seed}: computing again changes nothing\n{Describe(operations)}");
            if (operations.Count > 0)
                Seen(factory).Should().Be(Expected([.. taken, .. operations]), $"seed {seed}\n{Describe(operations)}");
        }
    }

    /// <summary>Two rows that turn out to be one folder: what was deleted from the row that goes belongs to the one that stays.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ARowThatGoesAsTheTwinOfAnother_HandsItsTrashToTheRowThatStays(bool deletionRecorded)
    {
        DapperConfig.Configure();
        using var factory = DbConnectionFactory.CreateInMemory($"bmb_projection_{Guid.NewGuid():N}");
        await new MigrationRunner(factory).RunMigrationsAsync();
        await InsertArticlesAsync(factory);
        var repository = new FolderRepository(factory, new CallerScopeHolder());
        var newest = new Dictionary<Guid, RowVersion>();
        var trashed = Articles[^1];
        var written = new RowVersion(10, B);
        var made = FolderTree.ImplicitId("/a", written);

        await ApplyAsync(repository, FolderOp.Create(Id(1), "/b", new RowVersion(1, A)), newest);
        await ApplyAsync(repository, FolderOp.Write(Articles[0], made, "/a", written), newest);
        if (deletionRecorded)
            await ApplyAsync(repository, FolderOp.Lookup(trashed, made, "/a", new RowVersion(11, B)), newest);
        // As the article applier keeps it on the row; a bank may also hold one whose deletion the folders never read.
        using (var conn = factory.CreateConnection())
            await conn.ExecuteAsync("UPDATE tbl_article SET trash_folder_id = @made WHERE id = @trashed", new { made, trashed });

        // Older than the write: the folder it went into was "/b" under its new name, and the two rows are one folder.
        await ApplyAsync(repository, FolderOp.Relocate(Id(1), "/b", "/a", new RowVersion(5, A), RelocateKind.Rename), newest);

        using var read = factory.CreateConnection();
        var rows = (await read.QueryAsync<Guid>("SELECT id FROM tbl_folder WHERE status = 'A' AND path = '/a'")).ToList();
        var kept = rows.Should().ContainSingle("the two are one folder").Subject;
        (await read.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM tbl_folder WHERE id IN @ids", new { ids = new[] { Id(1), made } }))
            .Should().Be(1, "the other row went as its twin");
        (await read.ExecuteScalarAsync<Guid?>("SELECT trash_folder_id FROM tbl_article WHERE id = @trashed", new { trashed }))
            .Should().Be(kept);
    }

    private static async Task ApplyAsync(FolderRepository repository, FolderOp op, Dictionary<Guid, RowVersion> newest)
    {
        await repository.InWriteTransactionAsync(async tx =>
        {
            if (op.Kind is FolderOpKind.Write)
            {
                var article = op.ArticleId!.Value;
                var place = await repository.ApplyFolderWriteAsync(
                    new ArticleFolderWrite(article, op.Path, op.Version) { FolderId = op.FolderId, KnownUpTo = op.Base }, tx);
                // As the applier does: the newest write says where the article is.
                if (newest.TryGetValue(article, out var known) && !op.Version.IsNewerThan(known)) return;
                newest[article] = op.Version;
                await tx.Connection!.ExecuteAsync(
                    "UPDATE tbl_article SET folder_id = @folder, tree_path = @path WHERE id = @article AND status = 'A'",
                    new { article, folder = place.FolderId, path = place.Path }, tx);
                return;
            }
            if (op.Kind is FolderOpKind.Lookup)
            {
                await repository.ApplyFolderTrashAsync(
                    new ArticleFolderWrite(op.ArticleId!.Value, op.Path, op.Version) { FolderId = op.FolderId }, tx);
                return;
            }
            var change = (op.Kind switch
            {
                FolderOpKind.Create => new FolderChange(FolderChangeKind.Create, op.FolderId!.Value, op.Path, op.Version),
                FolderOpKind.Relocate => new FolderChange(FolderChangeKind.Relocate, op.FolderId!.Value, op.Path, op.Version)
                {
                    NewPath = op.NewPath,
                    Moved = op.How switch { RelocateKind.Move => true, RelocateKind.Rename => false, _ => null },
                },
                FolderOpKind.Delete => new FolderChange(FolderChangeKind.Delete, op.FolderId!.Value, op.Path, op.Version),
                _ => new FolderChange(FolderChangeKind.Purge, op.FolderId!.Value, "/", op.Version),
            }) with { Key = op.Key };
            await repository.ApplyFolderChangesAsync([change], DateTime.UtcNow, tx);
        });
    }

    private static async Task InsertArticlesAsync(DbConnectionFactory factory)
    {
        using var conn = factory.CreateConnection();
        foreach (var id in Articles)
            await conn.ExecuteAsync(
                @"INSERT INTO tbl_article (id, title, tree_path, status, lamport_ts, source_node_id, created_at, updated_at)
                  VALUES (@id, 't', '/', @status, 1000, @node, @at, @at)",
                new { id, status = id == Articles[^1] ? "D" : "A", node = A, at = DateTime.UtcNow });
    }

    private static string Rows(DbConnectionFactory factory)
    {
        using var conn = factory.CreateConnection();
        var folders = conn.Query<string>(
            "SELECT id || ' ' || path || ' ' || name || ' ' || ifnull(parent_path, '') || ' ' || status || ' ' || lamport_ts || ' ' || ifnull(source_node_id, '') FROM tbl_folder ORDER BY id");
        var articles = conn.Query<string>(
            "SELECT id || ' ' || ifnull(folder_id, '-') || ' ' || ifnull(trash_folder_id, '-') || ' ' || tree_path FROM tbl_article ORDER BY id");
        return string.Join("\n", folders.Concat(articles));
    }

    /// <summary>What a person sees: the live folders, the folder of each live article, the folder of the trashed one.</summary>
    private static string Seen(DbConnectionFactory factory)
    {
        using var conn = factory.CreateConnection();
        var folders = conn.Query<string>("SELECT path FROM tbl_folder WHERE status = 'A' ORDER BY path");
        var live = conn.Query<string>(
            "SELECT ifnull(f.path, '/') FROM tbl_article a LEFT JOIN tbl_folder f ON f.id = a.folder_id WHERE a.status = 'A' ORDER BY a.id");
        var trashed = conn.Query<string>(
            $"SELECT ifnull({ArticleRepository.TrashFolderPathSql}, '-') FROM tbl_article a WHERE a.status = 'D' ORDER BY a.id");
        return string.Join(" ", folders) + " | " + string.Join(" ", live) + " | " + string.Join(" ", trashed);
    }

    private static string Expected(List<FolderOp> operations)
    {
        var tree = FolderTree.Build(operations);
        var folders = tree.Folders.Where(f => f.IsAlive).Select(f => f.Path).Order(StringComparer.Ordinal);
        var live = Articles[..^1].Select(a => tree.FolderOf(a)?.Path ?? "/");
        var trashed = tree.TrashPlaceOf(Articles[^1]) is { IsAlive: true, Parent: not null } place ? place.Path : "-";
        return string.Join(" ", folders) + " | " + string.Join(" ", live) + " | " + trashed;
    }

    private static string Describe(IEnumerable<FolderOp> operations) => string.Join("\n", operations.Select(o =>
        $"{o.Kind} L{o.Version.LamportTs}{o.Version.SourceNodeId.ToString()[0]} {o.Path} {o.NewPath} {o.How} id={o.FolderId?.ToString()[..8]} art={o.ArticleId?.ToString()[..8]} base={o.Base?.LamportTs}"));

    private static List<FolderOp> RandomOps(Random random)
    {
        Guid[] nodes = [A, B, C];
        string[] names = ["a", "b", "c"];
        string Path() => random.Next(3) == 0 ? $"/{names[random.Next(3)]}/{names[random.Next(3)]}" : "/" + names[random.Next(3)];
        var versions = new HashSet<RowVersion>();
        RowVersion Next()
        {
            RowVersion version;
            do version = new(random.Next(1, 60), nodes[random.Next(3)]);
            while (!versions.Add(version));
            return version;
        }

        var operations = new List<FolderOp>();
        for (var i = random.Next(4, 30); i > 0; i--)
        {
            var folder = Folders[random.Next(5)];
            var path = Path();
            var version = Next();
            // A folder somebody created, the one this operation derives, one an earlier write derived, or none.
            var named = random.Next(4) switch
            {
                0 => folder,
                1 => FolderTree.ImplicitId(path, version),
                2 => operations.Where(o => o.Kind == FolderOpKind.Write && o.Version.LamportTs < version.LamportTs)
                    .Select(o => (Guid?)FolderTree.ImplicitId(o.Path, o.Version)).LastOrDefault(),
                _ => (Guid?)null,
            };
            RowVersion? knew = random.Next(4) == 0 ? new(random.Next(1, (int)version.LamportTs + 1), nodes[random.Next(3)]) : null;
            operations.Add(random.Next(12) switch
            {
                0 or 1 => FolderOp.Create(folder, path, version),
                2 or 3 => FolderOp.Relocate(folder, path, Path(), version, (RelocateKind)random.Next(3)),
                4 => FolderOp.Delete(folder, path, version),
                5 => FolderOp.Lookup(Articles[^1], named, path, version),
                6 when random.Next(4) == 0 => FolderOp.Purge(folder, version),
                // The trashed article is written too: its place is then not known.
                _ => FolderOp.Write(Articles[random.Next(4)], named, path, version, knew),
            });
        }
        return operations;
    }
}
