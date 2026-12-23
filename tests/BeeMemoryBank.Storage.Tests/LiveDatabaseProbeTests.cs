using BeeMemoryBank.AppPaths;
using BeeMemoryBank.Storage.Sealed;
using BeeMemoryBank.Storage.Sqlite;
using Microsoft.Data.Sqlite;

namespace BeeMemoryBank.Storage.Tests;

/// <summary>
/// Looking at a database file past SQLite (its header, its pages) while a node or a command line may hold it: the answer never comes from a
/// refused open, and the look never takes away the locks SQLite holds for this process (howtocorrupt, 2.2: closing any descriptor of a file
/// drops every fcntl lock of the process on it).
/// </summary>
public sealed class LiveDatabaseProbeTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "bmb_live_" + Guid.NewGuid().ToString("N")[..10]);
    private string Database => Path.Combine(_dir, VaultStoreFiles.Database);

    public LiveDatabaseProbeTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try { Directory.Delete(_dir, true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    private static void Run(System.Data.IDbConnection connection, string sql)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }

    /// <summary>A node's database: made by the product's factory, with one row, and no connection left open.</summary>
    private void MakePlainDatabase()
    {
        using var factory = new DbConnectionFactory(Database);
        using var connection = factory.CreateConnection();
        Run(connection, "CREATE TABLE t(who TEXT)");
        Run(connection, "INSERT INTO t(who) VALUES ('node-1')");
    }

    private (List<string> Rows, List<string> Integrity) ReadBack()
    {
        using var connection = new SqliteConnection($"Data Source={Database};Pooling=False");
        connection.Open();
        List<string> Column(string sql)
        {
            using var command = connection.CreateCommand();
            command.CommandText = sql;
            using var reader = command.ExecuteReader();
            var values = new List<string>();
            while (reader.Read()) values.Add(reader.GetString(0));
            return values;
        }
        return (Column("SELECT who FROM t ORDER BY rowid"), Column("PRAGMA integrity_check"));
    }

    /// <summary>
    /// The content scan of a sealed node (the erase of plain copies, the last step of an encryption) reads every file of the data folder, the
    /// live database, its write-ahead log and its shared-memory file included, in a process that may have connections open.
    /// </summary>
    [Fact]
    public void Looking_at_a_database_this_process_has_open_loses_nothing_that_another_process_writes()
    {
        MakePlainDatabase();
        using (var factory = new DbConnectionFactory(Database))
        {
            using var node = factory.CreateConnection();   // stays open, as a node's connections do
            Run(node, "INSERT INTO t(who) VALUES ('node-2')");

            VaultStoreFiles.Diagnose(_dir).Mode.Should().Be(VaultStoreMode.Plain);
            VaultStoreFiles.InspectCompanion(Database);
            PlainVaultCopyScanner.Scan(_dir, PlainScanMode.Sealed);

            OtherProcess.Write(Database, "cli-1");
            Run(node, "INSERT INTO t(who) VALUES ('node-3')");
            OtherProcess.Write(Database, "cli-2");
        }

        var (rows, integrity) = ReadBack();
        integrity.Should().Equal("ok");
        rows.Should().Equal("node-1", "node-2", "cli-1", "node-3", "cli-2");
    }

    [Fact]
    public void A_database_another_process_holds_exclusively_is_never_taken_for_an_encrypted_one()
    {
        MakePlainDatabase();
        SqliteConnection.ClearAllPools();

        using (OtherProcess.HoldExclusively(Database))
        {
            var got = VaultStoreFiles.Diagnose(_dir);

            got.Reason.Should().NotBe("db_without_boot");
            got.Mode.Should().NotBe(VaultStoreMode.Sealed);
        }
    }

    [Fact]
    public void A_database_that_refuses_to_be_opened_is_never_taken_for_an_encrypted_one()
    {
        MakePlainDatabase();
        SqliteConnection.ClearAllPools();

        // Held without sharing: a share violation on Windows, the runtime's advisory lock elsewhere (the refusal macOS gives for SQLite's own lock).
        using var held = new FileStream(Database, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        var got = VaultStoreFiles.Diagnose(_dir);

        got.Reason.Should().NotBe("db_without_boot");
        got.Mode.Should().NotBe(VaultStoreMode.Sealed);
    }
}
