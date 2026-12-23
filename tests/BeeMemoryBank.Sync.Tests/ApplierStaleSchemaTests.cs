using BeeMemoryBank.Core.Models;
using BeeMemoryBank.Crypto;
using Dapper;
using Microsoft.Data.Sqlite;

namespace BeeMemoryBank.Sync.Tests;

/// <summary>
/// An edit from a peer that waits for the write lock while another connection changes the schema (a VACUUM, a new index) is applied, not
/// failed with "no such table".
/// </summary>
public class ApplierStaleSchemaTests : IAsyncLifetime
{
    private sealed class Node : SyncTestFixture;

    private Node _a = null!;
    private Node _b = null!;

    public async Task InitializeAsync()
    {
        _a = new Node();
        await _a.InitializeAsync();
        await _a.InitService.InitializeAsync("admin", "NodeA", "passwordA");
        await _a.Session.UnlockAsync("passwordA");
        _b = new Node();
        await _b.InitializeAsync();
        await _b.InitService.InitializeAsync("admin", "NodeB", "passwordB");
        await _b.Session.UnlockAsync("passwordB");

        var identity = (await _a.NodeRepo.GetAsync())!;
        await _b.WhitelistRepo.CreateAsync(new WhitelistEntry
        {
            NodeId = identity.NodeId, DisplayName = identity.DisplayName, Ed25519PublicKey = identity.Ed25519PublicKey,
            IsSuperadmin = true, Status = "A", CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow,
        });
    }

    public async Task DisposeAsync()
    {
        await _a.DisposeAsync();
        await _b.DisposeAsync();
    }

    [Fact]
    public async Task AMovedAndRetitledArticle_IsApplied_WhenTheSchemaChangedWhileItWaitedForTheWriteLock()
    {
        var moved = await _a.ArticleService.CreateAsync("Moved", "/Work", [], "text");
        await _a.ArticleService.CreateAsync("Neighbour", "/Other", [], "text");
        var seen = 0L;
        foreach (var evt in await _a.EventLogRepo.GetAfterSequenceAsync(seen))
        {
            await _b.ApplyFromAsync(_a, evt);
            seen = evt.SequenceNum;
        }

        await _a.ArticleService.UpdateAsync(moved.Id, title: "Renamed", treePath: "/Other");
        var update = (await _a.EventLogRepo.GetAfterSequenceAsync(seen)).Single(e => e.EventType == EventTypes.ArticleUpdate);

        await using var holder = new SqliteConnection($"Data Source={_b.Factory.FilePath};Pooling=False");
        await holder.OpenAsync();
        // Every pooled connection loads the current schema and does not use the full-text table after it: what the apply will find.
        await holder.ExecuteAsync("CREATE TABLE zz_first(a)");
        var warm = Enumerable.Range(0, 8).Select(_ => _b.Factory.CreateConnection()).ToList();
        foreach (var warmed in warm) await warmed.ExecuteScalarAsync<long>("SELECT COUNT(*) FROM tbl_article");
        foreach (var warmed in warm) warmed.Dispose();
        await holder.ExecuteAsync("BEGIN IMMEDIATE");
        var apply = Task.Run(() => _b.EventApplier.ApplyAsync(update));
        await Task.Delay(1500);
        apply.IsCompleted.Should().BeFalse("the apply waits for the write lock");
        await holder.ExecuteAsync("CREATE TABLE zz_probe(a)");
        await holder.ExecuteAsync("COMMIT");

        (await apply).Should().Be(EventApplyResult.Applied);
        using var conn = _b.Factory.CreateConnection();
        (await conn.QuerySingleAsync<(string, string)>("SELECT title, tree_path FROM tbl_article WHERE id = @id", new { id = moved.Id }))
            .Should().Be(("Renamed", "/Other"));
    }
}
