using BeeMemoryBank.Core.Models;
using BeeMemoryBank.Storage.Sqlite;
using Dapper;

namespace BeeMemoryBank.Storage.Tests;

public class ConflictVersionRepositoryTests : IAsyncLifetime
{
    private DbConnectionFactory _factory = null!;

    public async Task InitializeAsync()
    {
        DapperConfig.Configure();
        _factory = DbConnectionFactory.CreateInMemory($"bmb_conflict_{Guid.NewGuid():N}");
        await new MigrationRunner(_factory).RunMigrationsAsync();
    }

    public Task DisposeAsync()
    {
        _factory.Dispose();
        return Task.CompletedTask;
    }

    [Fact]
    public async Task ExistsVersion_AsksForOneWriteOfOneArticle_HoweverTheNodeIsSpelled()
    {
        var repo = new ConflictVersionRepository(_factory);
        var copy = new ConflictVersion
        {
            Id = Guid.NewGuid(), ArticleId = Guid.NewGuid(), SourceNodeId = Guid.NewGuid(), LamportTs = 7,
            Ciphertext = [1], IV = [2], EncryptedDek = [3], DekIV = [4], CreatedAt = DateTime.UtcNow,
            ExpiresAt = DateTime.UtcNow.AddDays(7),
        };
        using var conn = _factory.CreateConnection();
        await conn.ExecuteAsync(
            "INSERT INTO tbl_article (id, title, tree_path, status, created_at, updated_at) VALUES (@ArticleId, 'X', '/', 'A', @CreatedAt, @CreatedAt)",
            copy);
        await repo.CreateAsync(copy);

        (await repo.ExistsVersionAsync(copy.ArticleId, 7, copy.SourceNodeId)).Should().BeTrue();
        (await repo.ExistsVersionAsync(copy.ArticleId, 8, copy.SourceNodeId)).Should().BeFalse();
        (await repo.ExistsVersionAsync(copy.ArticleId, 7, Guid.NewGuid())).Should().BeFalse();
        (await repo.ExistsVersionAsync(Guid.NewGuid(), 7, copy.SourceNodeId)).Should().BeFalse();

        await conn.ExecuteAsync("UPDATE tbl_conflict_version SET source_node_id = upper(source_node_id)");
        (await repo.ExistsVersionAsync(copy.ArticleId, 7, copy.SourceNodeId)).Should().BeTrue("a snapshot may bring the other case");
    }
}
