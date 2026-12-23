using System.Security.Cryptography;
using System.Text;
using BeeMemoryBank.Core.Interfaces;
using BeeMemoryBank.Core.Models;
using BeeMemoryBank.Storage.Sealed;
using BeeMemoryBank.Storage.Sqlite;
using BeeMemoryBank.Sync.Blind;
using Dapper;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace BeeMemoryBank.Sync.Tests;

/// <summary>
/// What the scrub after a removal does on each kind of database. An encrypted one is not rebuilt, so the proof is that the removed bytes are in
/// no page the engine holds (free pages included) and that nothing is left in the WAL. A plain one is rebuilt, but from the running node only, not
/// more than once a day and only with room for it.
/// </summary>
public sealed class StoredEventScrubTests
{
    private const string Marker = "old-key-material-that-must-not-stay-";

    [Fact]
    public async Task An_encrypted_node_keeps_nothing_of_a_removed_event_in_any_page_or_in_the_wal_and_rebuilds_nothing()
    {
        using var db = DbConnectionFactory.CreateSealedForTests("scrub");
        await new MigrationRunner(db).RunMigrationsAsync();
        await AppendBlindAuthoredAsync(db);
        PagesContain(db, Marker).Should().BeTrue("control: the search reads the decrypted pages");

        (await StoredEventRepair.RunAsync(Scopes(db), NullLogger.Instance)).Should().Be(1);

        PagesContain(db, Marker).Should().BeFalse();
        var wal = new FileInfo(db.FilePath + "-wal");
        (wal.Exists ? wal.Length : 0).Should().Be(0);
        (await ValueAsync(db, StoredEventRepair.CleanupPendingKey)).Should().BeNull("nothing else is owed");
        (await ValueAsync(db, StoredEventRepair.RebuildAttemptKey)).Should().BeNull("no rebuild was started");
        using var after = db.CreateConnection();
        (await after.ExecuteScalarAsync<long>("PRAGMA freelist_count")).Should().BeGreaterThan(0, "the file was not rebuilt: its freed pages are still there");
    }

    /// <summary>The control for the test above: it is secure_delete that removes the bytes, and the page search would see them otherwise.</summary>
    [Fact]
    public async Task A_delete_without_secure_delete_leaves_the_bytes_in_the_pages_of_an_encrypted_node()
    {
        using var db = DbConnectionFactory.CreateSealedForTests("scrubctl");
        await new MigrationRunner(db).RunMigrationsAsync();
        await AppendBlindAuthoredAsync(db);
        using (var conn = db.CreateConnection())
        {
            await conn.ExecuteAsync("PRAGMA secure_delete = OFF");
            await conn.ExecuteAsync("DELETE FROM tbl_event");
        }

        PagesContain(db, Marker).Should().BeTrue();
    }

    [Fact]
    public async Task A_plain_node_is_not_rebuilt_at_startup_and_at_most_once_a_day_after_it()
    {
        var dir = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "bmb_scrub_" + Guid.NewGuid().ToString("N"))).FullName;
        using var db = new DbConnectionFactory(Path.Combine(dir, "beememorybank.db"));
        await new MigrationRunner(db).RunMigrationsAsync();
        await AppendBlindAuthoredAsync(db);
        var scopes = Scopes(db);
        StoredEventRepair.ResourcesForTests.Value = (long.MaxValue, long.MaxValue);

        await StoredEventRepair.RunAsync(scopes, NullLogger.Instance);
        (await ValueAsync(db, StoredEventRepair.RebuildAttemptKey)).Should().BeNull("the start of the node does not wait for a rebuild");
        (await ValueAsync(db, StoredEventRepair.CleanupPendingKey)).Should().NotBeNull();

        await StoredEventRepair.RetryPendingScrubAsync(scopes, NullLogger.Instance);
        var first = await ValueAsync(db, StoredEventRepair.RebuildAttemptKey);
        first.Should().NotBeNull();
        (await ValueAsync(db, StoredEventRepair.CleanupPendingKey)).Should().BeNull();

        await OweScrubAsync(db);
        await StoredEventRepair.RetryPendingScrubAsync(scopes, NullLogger.Instance);
        (await ValueAsync(db, StoredEventRepair.RebuildAttemptKey)).Should().Be(first, "one rebuild in a day");
        (await ValueAsync(db, StoredEventRepair.CleanupPendingKey)).Should().NotBeNull("it is still owed");
    }

    [Theory]
    [InlineData(1L, long.MaxValue)]
    [InlineData(long.MaxValue, 1L)]
    public async Task A_plain_node_without_the_room_for_a_rebuild_does_not_start_one(long memory, long disk)
    {
        var dir = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "bmb_scrub_" + Guid.NewGuid().ToString("N"))).FullName;
        using var db = new DbConnectionFactory(Path.Combine(dir, "beememorybank.db"));
        await new MigrationRunner(db).RunMigrationsAsync();
        await OweScrubAsync(db);
        StoredEventRepair.ResourcesForTests.Value = (memory, disk);

        await StoredEventRepair.RetryPendingScrubAsync(Scopes(db), NullLogger.Instance);

        (await ValueAsync(db, StoredEventRepair.RebuildAttemptKey)).Should().BeNull();
        (await ValueAsync(db, StoredEventRepair.CleanupPendingKey)).Should().NotBeNull();
    }

    private static Task AppendBlindAuthoredAsync(DbConnectionFactory db) => new EventLogRepository(db).AppendAsync(new SyncEvent
    {
        EventId = Guid.NewGuid(), NodeId = BlindNodeId.NewId(), LamportTs = 1, EventType = EventTypes.FolderCreate,
        Payload = "{\"residue\":\"" + string.Concat(Enumerable.Repeat(Marker, 200)) + "\"}", Signature = [], CreatedAt = DateTime.UtcNow,
        ProtocolVersion = SyncProtocolVersion.Current,
    });

    private static async Task OweScrubAsync(DbConnectionFactory db)
    {
        using var conn = db.CreateConnection();
        await conn.ExecuteAsync(
            "INSERT OR REPLACE INTO tbl_blind_state (key, value, updated_at) VALUES (@key, 'x', 'x')",
            new { key = StoredEventRepair.CleanupPendingKey });
    }

    private static async Task<string?> ValueAsync(DbConnectionFactory db, string key)
    {
        using var conn = db.CreateConnection();
        return await conn.ExecuteScalarAsync<string?>("SELECT value FROM tbl_blind_state WHERE key = @key", new { key });
    }

    /// <summary>
    /// Every page of the database file in plain, free pages included: decrypted here, in the page format the node writes (AES-256-CBC, the
    /// initial vector at the start of each page's reserve, a salt in the first 16 bytes of the first page). The engine has no way to show a free
    /// page: it is built without the page table, and removing the encryption rewrites the file without them.
    /// </summary>
    private static bool PagesContain(DbConnectionFactory db, string text)
    {
        using (var held = db.CreateConnection()) held.Execute("PRAGMA wal_checkpoint(FULL)");
        using var bytes = new MemoryStream();
        using (var file = new FileStream(db.FilePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete)) file.CopyTo(bytes);
        var pages = bytes.ToArray();
        using var aes = Aes.Create();
        aes.Key = db.CopyPageKey()!;
        const int body = SqlCipherScheme.PageSize - SqlCipherScheme.ReservedBytes;
        var needle = Encoding.UTF8.GetBytes(text);
        for (var at = 0; at < pages.Length; at += SqlCipherScheme.PageSize)
        {
            var start = at == 0 ? 16 : 0;
            var plain = aes.DecryptCbc(pages.AsSpan(at + start, body - start), pages.AsSpan(at + body, 16), PaddingMode.None);
            if (plain.AsSpan().IndexOf(needle) >= 0) return true;
        }
        return false;
    }

    private static IServiceScopeFactory Scopes(DbConnectionFactory db) => new ServiceCollection()
        .AddSingleton<IDbConnectionFactory>(db)
        .BuildServiceProvider()
        .GetRequiredService<IServiceScopeFactory>();
}
