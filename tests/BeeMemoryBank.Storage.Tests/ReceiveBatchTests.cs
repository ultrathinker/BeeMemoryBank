using BeeMemoryBank.Core.Interfaces;
using BeeMemoryBank.Storage.Sealed;
using BeeMemoryBank.Storage.Sqlite;
using Dapper;
using Microsoft.Data.Sqlite;

namespace BeeMemoryBank.Storage.Tests;

/// <summary>
/// The connections of a receive batch: kept between uses, never with anything left on them, never past the moment the database
/// is taken away, and with no setting that outlives the batch.
/// </summary>
public class ReceiveBatchTests : IAsyncLifetime
{
    private DbConnectionFactory _factory = null!;

    public Task InitializeAsync()
    {
        _factory = DbConnectionFactory.CreateInMemory($"bmb_batch_{Guid.NewGuid():N}");
        using var conn = _factory.CreateConnection();
        conn.Execute("CREATE TABLE t (id INTEGER PRIMARY KEY, name TEXT NOT NULL); CREATE TABLE tbl_migration_marker (key TEXT PRIMARY KEY, value TEXT NOT NULL, set_at TEXT NOT NULL)");
        return Task.CompletedTask;
    }

    public Task DisposeAsync()
    {
        _factory.Dispose();
        return Task.CompletedTask;
    }

    private SqliteConnection Open() => (SqliteConnection)_factory.CreateConnection();

    private static long Read(SqliteConnection conn, string sql) => conn.ExecuteScalar<long>(sql);

    [Fact]
    public void AConnectionIsKeptForTheNextOne_OnlyInsideTheBatch()
    {
        SqliteConnection first, second, nested;
        using (_factory.BeginReceiveBatch())
        {
            using (first = Open()) { }
            using (second = Open())
            using (nested = Open()) { }
            _factory.OpenConnections.Should().Be(0, "what is kept is not in use");
        }
        using var after = Open();

        second.Should().BeSameAs(first);
        nested.Should().NotBeSameAs(first, "two at once are two connections");
        after.Should().NotBeSameAs(first).And.NotBeSameAs(nested);
        first.State.Should().Be(System.Data.ConnectionState.Closed);
        nested.State.Should().Be(System.Data.ConnectionState.Closed);
    }

    [Fact]
    public void OnlyDeferredWorkRunsWithoutWaitingForTheDisk_AndNoSettingOutlivesTheBatch()
    {
        long usual, deferred, between, pages;
        using (_factory.BeginReceiveBatch())
        {
            using (var conn = Open()) usual = Read(conn, "PRAGMA synchronous");
            using (ReceiveBatch.Defer())
            using (var conn = Open())
            {
                deferred = Read(conn, "PRAGMA synchronous");
                pages = Read(conn, "PRAGMA wal_autocheckpoint");
            }
            using (var conn = Open()) between = Read(conn, "PRAGMA synchronous");
        }

        (usual, deferred, between, pages).Should().Be((2L, 1L, 2L, 4000L));
        for (var i = 0; i < 4; i++)
        {
            using var conn = Open(); // the provider's pool gives the handles the batch used
            (Read(conn, "PRAGMA synchronous"), Read(conn, "PRAGMA wal_autocheckpoint")).Should().Be((2L, 1000L));
        }
    }

    [Fact]
    public void AStatementRunAgainAnswersForItsOwnValues_AndSeesWhatOthersWroteSince()
    {
        const string insert = "INSERT INTO t (id, name) VALUES (@id, @name)";
        const string select = "SELECT name FROM t WHERE id = @id";
        using var batch = _factory.BeginReceiveBatch();
        using (var conn = Open()) conn.Execute(insert, new { id = 1, name = "one" });
        using (var conn = Open()) conn.QuerySingle<string>(select, new { id = 1 }).Should().Be("one");

        using (ExecutionContext.SuppressFlow())
            Task.Run(() =>
            {
                using var other = Open(); // not of the batch: the flow is suppressed
                other.Execute(insert, new { id = 2, name = "two" });
                other.Execute("UPDATE t SET name = 'changed' WHERE id = 1");
            }).GetAwaiter().GetResult();

        using (var conn = Open())
        {
            conn.QuerySingle<string>(select, new { id = 1 }).Should().Be("changed");
            conn.QuerySingle<string>(select, new { id = 2 }).Should().Be("two");
            conn.QuerySingleOrDefault<string>(select, new { id = 3 }).Should().BeNull();
        }
    }

    [Fact]
    public void AConnectionWithSomethingLeftOnIt_IsClosedAndNotKept()
    {
        using var batch = _factory.BeginReceiveBatch();

        SqliteConnection inTransaction;
        using (inTransaction = Open())
        {
            var tx = inTransaction.BeginTransaction(); // and never committed nor disposed
            inTransaction.Execute("INSERT INTO t (id, name) VALUES (9, 'left')", transaction: tx);
        }
        SqliteConnection reading;
        using (reading = Open())
        {
            reading.Execute("INSERT INTO t (id, name) VALUES (1, 'a'), (2, 'b')");
            var command = reading.CreateCommand();
            command.CommandText = "SELECT name FROM t";
            command.ExecuteReader().Read().Should().BeTrue(); // left open: it holds a view of the database
        }

        using var next = Open();
        inTransaction.State.Should().Be(System.Data.ConnectionState.Closed);
        reading.State.Should().Be(System.Data.ConnectionState.Closed);
        Read(next, "SELECT COUNT(*) FROM t WHERE id = 9").Should().Be(0);
    }

    [Fact]
    public async Task ASwitchOfTheFileClosesWhatTheBatchKeeps_AndWaitsOnlyForWhatIsInUse()
    {
        using var batch = _factory.BeginReceiveBatch();
        SqliteConnection kept;
        using (kept = Open()) { }

        var switching = Task.CompletedTask;
        using (ExecutionContext.SuppressFlow())
            switching = Task.Run(async () =>
            {
                using var quiesced = _factory.BeginQuiesce();
                await _factory.WaitDrainedAsync(TimeSpan.FromSeconds(5));
                kept.State.Should().Be(System.Data.ConnectionState.Closed);
            });
        await switching;

        using var next = Open();
        next.Should().NotBeSameAs(kept);
        next.State.Should().Be(System.Data.ConnectionState.Open);
    }

    [Fact]
    public async Task ClosingASealedFileClosesWhatTheBatchKeeps()
    {
        using var sealedFactory = DbConnectionFactory.CreateSealedForTests($"bmb_batch_{Guid.NewGuid():N}");
        using var batch = sealedFactory.BeginReceiveBatch();
        SqliteConnection kept, again;
        using (kept = (SqliteConnection)sealedFactory.CreateConnection()) kept.Execute("CREATE TABLE t (id INTEGER)");
        using (again = (SqliteConnection)sealedFactory.CreateConnection()) Read(again, "SELECT COUNT(*) FROM t").Should().Be(0);
        again.Should().BeSameAs(kept);

        (await sealedFactory.CloseForSealAsync(TimeSpan.FromSeconds(5))).Should().BeTrue();

        kept.State.Should().Be(System.Data.ConnectionState.Closed);
        var open = () => sealedFactory.CreateConnection();
        open.Should().Throw<VaultSealedException>();
    }

    [Fact]
    public void AConnectionKeyedBeforeTheNodeWentPlain_IsNeitherTakenBackNorHandedOut()
    {
        var keys = new ResettableKeys();
        using var sealedFactory = DbConnectionFactory.CreateSealedForTests($"bmb_batch_{Guid.NewGuid():N}", keys);
        using var batch = sealedFactory.BeginReceiveBatch();
        SqliteConnection keptBefore, inUse;
        using (inUse = (SqliteConnection)sealedFactory.CreateConnection())
        {
            using (keptBefore = (SqliteConnection)sealedFactory.CreateConnection()) keptBefore.Execute("CREATE TABLE t (id INTEGER)");
            keys.Plain = true; // the node was reset to a plain one while this connection was out
        }

        inUse.State.Should().Be(System.Data.ConnectionState.Closed, "it is not taken back");
        // The file of this test is still the sealed one, so a plain connection cannot open it: what matters is which was not reused.
        Record.Exception(() => sealedFactory.CreateConnection().Dispose());
        keptBefore.State.Should().Be(System.Data.ConnectionState.Closed, "the one kept earlier is closed, not handed out");
    }

    /// <summary>What a phone sets on a pooled handle: the mark still waits for the disk, and the handle stays as it came.</summary>
    [Fact]
    public void OnAHandleThatCameWithoutTheFullWait_PersistStillCommitsInFull()
    {
        using (var conn = Open())
        {
            conn.Execute("CREATE TABLE seen (level INTEGER)");
            foreach (var on in new[] { "INSERT", "UPDATE" })
                conn.Execute($"CREATE TRIGGER mark_{on} AFTER {on} ON tbl_migration_marker BEGIN INSERT INTO seen SELECT synchronous FROM pragma_synchronous; END");
            conn.Execute("PRAGMA synchronous=NORMAL");
        }

        using var batch = _factory.BeginReceiveBatch();
        using (ReceiveBatch.Defer())
        using (var conn = Open())
            conn.Execute("INSERT INTO t (id, name) VALUES (1, 'a')");
        batch.Persist();
        batch.Persist(); // nothing new was deferred
        using (ReceiveBatch.Defer())
        using (var conn = Open())
            conn.Execute("INSERT INTO t (id, name) VALUES (2, 'b')");
        batch.Persist(); // the mark is there already: an update

        using var after = Open();
        after.Query<long>("SELECT level FROM seen").Should().Equal(2, 2);
        Read(after, "PRAGMA synchronous").Should().Be(1, "as the handle came");
    }

    /// <summary>A handle whose settings cannot be put back must not serve anyone else.</summary>
    [Fact]
    public void AHandleThatCannotBePutBack_IsNotHandedToAnyoneElse()
    {
        using var batch = _factory.BeginReceiveBatch();
        SqliteConnection kept;
        using (ReceiveBatch.Defer())
        using (kept = Open()) kept.Execute("INSERT INTO t (id, name) VALUES (1, 'a')");
        // From here on the handle refuses every PRAGMA, so putting its settings back fails.
        var handle = kept.Handle!;
        SQLitePCL.raw.sqlite3_set_authorizer(handle,
            (object? _, int action, SQLitePCL.utf8z _, SQLitePCL.utf8z _, SQLitePCL.utf8z _, SQLitePCL.utf8z _) =>
                action == SQLitePCL.raw.SQLITE_PRAGMA ? SQLitePCL.raw.SQLITE_DENY : SQLitePCL.raw.SQLITE_OK, null);

        batch.Dispose();

        for (var i = 0; i < 3; i++)
        {
            using var next = Open();
            next.Handle.Should().NotBeSameAs(handle);
            (Read(next, "PRAGMA synchronous"), Read(next, "PRAGMA wal_autocheckpoint")).Should().Be((2L, 1000L));
        }
    }

    [Fact]
    public void ABatchThatHasEndedDefersNothing()
    {
        var batch = _factory.BeginReceiveBatch();
        batch.Dispose();

        using (ReceiveBatch.Defer())
            batch.TakeDeferred().Should().BeFalse("nothing would ever put it on disk");
    }

    private sealed class ResettableKeys : IVaultKeySource
    {
        private readonly InMemoryVaultKeySource _keys = new();
        public bool Plain;
        public VaultStoreMode Mode => Plain ? VaultStoreMode.Plain : VaultStoreMode.Sealed;
        public bool IsOpen => !Plain && _keys.IsOpen;
        public long OpenGeneration => _keys.OpenGeneration;
        public byte[] GetPageKey(string purpose) => _keys.GetPageKey(purpose);
    }

    [Fact]
    public void PersistCommitsOnlyWhenSomethingWasDeferred()
    {
        using var batch = _factory.BeginReceiveBatch();
        long Marks()
        {
            using var conn = Open();
            return Read(conn, "SELECT COUNT(*) FROM tbl_migration_marker WHERE key = 'received_on_disk'");
        }

        using (var conn = Open()) conn.Execute("INSERT INTO t (id, name) VALUES (1, 'a')");
        batch.Persist();
        Marks().Should().Be(0, "nothing was deferred");

        using (ReceiveBatch.Defer())
        using (var conn = Open())
            conn.Execute("INSERT INTO t (id, name) VALUES (2, 'b')");
        batch.Persist();
        Marks().Should().Be(1);
    }
}
