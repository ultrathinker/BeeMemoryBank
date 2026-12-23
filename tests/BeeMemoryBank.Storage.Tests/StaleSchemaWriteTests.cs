using BeeMemoryBank.Core.Interfaces;
using BeeMemoryBank.Core.Services;
using BeeMemoryBank.Storage.Sqlite;
using Dapper;
using Microsoft.Data.Sqlite;

namespace BeeMemoryBank.Storage.Tests;

/// <summary>
/// SQLite fails a statement once with "no such table" when another connection has changed the schema (a VACUUM, a new index) and this
/// connection, with foreign keys on, updates a foreign key column of a row whose trigger writes a full-text table it has not used since.
/// A write transaction that reads the schema first is not affected (see <see cref="SqliteTransactions"/>).
/// </summary>
public class StaleSchemaWriteTests : IAsyncLifetime
{
    private DbConnectionFactory _factory = null!;
    private IArticleRepository _repo = null!;
    private readonly Guid _folderId = Guid.NewGuid();
    private readonly Guid _articleId = Guid.NewGuid();

    public async Task InitializeAsync()
    {
        DapperConfig.Configure();
        _factory = DbConnectionFactory.CreateInMemory($"bmb_stale_schema_{Guid.NewGuid():N}");
        await new MigrationRunner(_factory).RunMigrationsAsync();
        _repo = new ArticleRepository(_factory, new CallerScopeHolder());

        using var conn = _factory.CreateConnection();
        var now = DateTime.UtcNow.ToString("o");
        await conn.ExecuteAsync(
            "INSERT INTO tbl_folder (id, path, name, status, created_at, updated_at) VALUES (@id, '/Work', 'Work', 'A', @now, @now)",
            new { id = _folderId, now });
        await conn.ExecuteAsync(
            "INSERT INTO tbl_article (id, title, tree_path, folder_id, lamport_ts, source_node_id, status, created_at, updated_at) " +
            "VALUES (@id, 'T', '/Work', @folder, 1, @node, 'A', @now, @now)",
            new { id = _articleId, folder = _folderId, node = Guid.NewGuid(), now });
    }

    public Task DisposeAsync()
    {
        _factory.Dispose();
        return Task.CompletedTask;
    }

    /// <summary>
    /// Every pooled connection has loaded the current schema without using the full-text table since, then another connection changes it.
    /// </summary>
    private async Task StaleThePoolAsync()
    {
        await ChangeSchemaAsync("zz_first");
        var warm = Enumerable.Range(0, 8).Select(_ => _factory.CreateConnection()).ToList();
        foreach (var conn in warm) await conn.ExecuteScalarAsync<long>("SELECT COUNT(*) FROM tbl_article");
        foreach (var conn in warm) conn.Dispose();
        await ChangeSchemaAsync("zz_second");
    }

    private async Task ChangeSchemaAsync(string table)
    {
        await using var other = new SqliteConnection($"Data Source={_factory.FilePath};Pooling=False");
        await other.OpenAsync();
        await other.ExecuteAsync($"CREATE TABLE {table}(a)");
    }

    /// <summary>The two moves that are not in the public interface of the repository.</summary>
    private Task CallAsync(string method, object argument) =>
        (Task)typeof(IArticleRepository).GetMethod(method, System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!
            .Invoke(_repo, [argument])!;

    private async Task<(string TreePath, string? FolderId)> RowAsync()
    {
        using var conn = _factory.CreateConnection();
        return await conn.QuerySingleAsync<(string, string?)>("SELECT tree_path, folder_id FROM tbl_article WHERE id = @id", new { id = _articleId });
    }

    [Fact]
    public async Task MovingAFoldersArticlesToTheRoot_AfterASchemaChangeElsewhere_Works()
    {
        await StaleThePoolAsync();

        await CallAsync("ClearFolderIdUnscopedAsync", _folderId);

        (await RowAsync()).Should().Be(("/", (string?)null));
    }

    [Fact]
    public async Task DetachingArticlesToTheRoot_AfterASchemaChangeElsewhere_Works()
    {
        await StaleThePoolAsync();

        await CallAsync("DetachToRootUnscopedAsync", new List<Guid> { _articleId });

        (await RowAsync()).Should().Be(("/", (string?)null));
    }
}
