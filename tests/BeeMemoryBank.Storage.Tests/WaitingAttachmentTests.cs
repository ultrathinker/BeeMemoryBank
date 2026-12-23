using BeeMemoryBank.Core.Services;
using BeeMemoryBank.Storage.Sqlite;
using Dapper;
using Microsoft.Data.Sqlite;
using Media = BeeMemoryBank.Core.Models.Media;

namespace BeeMemoryBank.Storage.Tests;

/// <summary>
/// An attachment marked as waiting for its article, when the article is already here: the process died between the two
/// writes, or a snapshot carried both. It is linked by whatever looks next, and never removed as an orphan.
/// </summary>
public class WaitingAttachmentTests : IAsyncLifetime
{
    private DbConnectionFactory _factory = null!;
    private MediaRepository _media = null!;

    public async Task InitializeAsync()
    {
        DapperConfig.Configure();
        _factory = DbConnectionFactory.CreateInMemory($"bmb_waiting_{Guid.NewGuid():N}");
        await new MigrationRunner(_factory).RunMigrationsAsync();
        _media = new MediaRepository(_factory, new CallerScopeHolder());
    }

    public Task DisposeAsync()
    {
        _factory.Dispose();
        return Task.CompletedTask;
    }

    [Fact]
    public async Task AStart_LinksWhatWaitsForAnArticleThatIsHere()
    {
        var article = await ArticleAsync();
        var hidden = await ArticleAsync(isProtected: true);
        var byCreate = await RowAsync(Media.AwaitingByCreate(article));
        var byLink = await RowAsync(Media.AwaitingByLink(article));
        var createOfProtected = await RowAsync(Media.AwaitingByCreate(hidden));
        var linkOfProtected = await RowAsync(Media.AwaitingByLink(hidden));
        var deleted = await RowAsync(Media.AwaitingByCreate(article), status: "D");
        var noArticle = await RowAsync(Media.AwaitingByCreate(Guid.NewGuid()));

        await new MigrationRunner(_factory).RunMigrationsAsync();

        (await ArticleOfAsync(byCreate)).Should().Be(article);
        (await ArticleOfAsync(byLink)).Should().Be(article);
        (await ArticleOfAsync(createOfProtected)).Should().Be(hidden);
        (await ArticleOfAsync(linkOfProtected)).Should().BeNull("a link never reaches a protected article");
        (await ArticleOfAsync(deleted)).Should().BeNull();
        (await ArticleOfAsync(noArticle)).Should().BeNull();
    }

    [Fact]
    public async Task TheOrphanSelection_NeverTakesAWaitingRowWhoseArticleIsHere()
    {
        var article = await ArticleAsync();
        var hidden = await ArticleAsync(isProtected: true);
        await RowAsync(Media.AwaitingByCreate(article));
        await RowAsync(Media.AwaitingByLink(hidden));
        var noArticle = await RowAsync(Media.AwaitingByCreate(Guid.NewGuid()));
        var upload = await RowAsync("u1");

        var selected = await _media.GetOrphanedOlderThanAsync(DateTime.UtcNow.AddMinutes(1));

        selected.Select(m => m.Id).Should().BeEquivalentTo([noArticle, upload]);
    }

    [Fact]
    public async Task ARemoval_TakesOnlyWhatIsStillWhatItWasPickedAs()
    {
        var article = await ArticleAsync();
        var linked = await RowAsync(Media.AwaitingByCreate(article));
        var deleted = await RowAsync("u1", status: "D");
        var upload = await RowAsync("u1");
        var removed = 0;
        var later = DateTime.UtcNow.AddMinutes(1);

        (await _media.DeleteOrphanAsync(linked, later, () => removed++)).Should().BeFalse("its article is here");
        (await _media.DeleteOrphanAsync(deleted, later, () => removed++)).Should().BeFalse("a deleted row is not an orphan");
        (await _media.DeleteOrphanAsync(upload, DateTime.UtcNow.AddHours(-1), () => removed++)).Should().BeFalse("its wait is not over");
        (await _media.DeleteExpiredAsync(upload, later, () => removed++)).Should().BeFalse("it is not deleted");
        removed.Should().Be(0);

        (await _media.DeleteOrphanAsync(upload, later, () => removed++)).Should().BeTrue();
        removed.Should().Be(1);
        (await _media.GetByIdAsync(upload, includeDeleted: true)).Should().BeNull();
    }

    // The file goes while the row's removal still holds the write lock: nothing can bring the name back in between.
    [Fact]
    public async Task TheFileIsRemoved_UnderTheWriteLockOfItsRowsRemoval()
    {
        var path = Path.Combine(Path.GetTempPath(), $"bmb_removal_{Guid.NewGuid():N}.db");
        using var factory = new DbConnectionFactory(path);
        await new MigrationRunner(factory).RunMigrationsAsync();
        var media = new MediaRepository(factory, new CallerScopeHolder());
        var row = new Media
        {
            Id = Guid.NewGuid(), FileName = "a.png", ContentType = "image/png", FileSize = 3, EncryptedDek = [1], DekIV = [2], IV = [3],
            Status = "A", LamportTs = 1, UploadedBy = "u1", CreatedAt = DateTime.UtcNow,
        };
        await media.CreateAsync(row);
        var secondWriter = 0;

        (await media.DeleteOrphanAsync(row.Id, DateTime.UtcNow.AddMinutes(1), () =>
        {
            using var other = new SqliteConnection($"Data Source={path};Pooling=False");
            other.Open();
            other.Execute("PRAGMA busy_timeout = 0");
            try { other.Execute("BEGIN IMMEDIATE"); }
            catch (SqliteException ex) { secondWriter = ex.SqliteErrorCode; }
        })).Should().BeTrue();

        secondWriter.Should().Be(5, "SQLITE_BUSY: no other writer gets in while the file is removed");
    }

    [Fact]
    public async Task DeletedAtComparison_WorksForBothIsoAndLegacyFormatsAcrossSameDayCutoff()
    {
        var isoBefore = await RowAsync("u1", status: "D");
        var spaceBefore = await RowAsync("u1", status: "D");
        var isoAfter = await RowAsync("u1", status: "D");
        using (var conn = _factory.CreateConnection())
        {
            await conn.ExecuteAsync("UPDATE tbl_media SET deleted_at = '2026-12-22T10:00:00.0000000Z' WHERE id = @id", new { id = isoBefore });
            await conn.ExecuteAsync("UPDATE tbl_media SET deleted_at = '2026-12-22 10:00:00.0000000' WHERE id = @id", new { id = spaceBefore });
            await conn.ExecuteAsync("UPDATE tbl_media SET deleted_at = '2026-12-22T12:00:00.0000000Z' WHERE id = @id", new { id = isoAfter });
        }

        var cutoff = new DateTime(2026, 12, 22, 11, 0, 0, DateTimeKind.Utc);
        var expired = await _media.GetDeletedOlderThanAsync(cutoff);
        expired.Select(m => m.Id).Should().BeEquivalentTo([isoBefore, spaceBefore]);

        var removed = 0;
        (await _media.DeleteExpiredAsync(isoBefore, cutoff, () => removed++)).Should().BeTrue();
        (await _media.DeleteExpiredAsync(spaceBefore, cutoff, () => removed++)).Should().BeTrue();
        (await _media.DeleteExpiredAsync(isoAfter, cutoff, () => removed++)).Should().BeFalse();
        removed.Should().Be(2);
    }

    private async Task<Guid> ArticleAsync(bool isProtected = false)
    {
        var id = Guid.NewGuid();
        using var conn = _factory.CreateConnection();
        await conn.ExecuteAsync(
            "INSERT INTO tbl_article (id, title, tree_path, status, protected, created_at, updated_at) VALUES (@id, 't', '/', 'A', @isProtected, @now, @now)",
            new { id, isProtected, now = DateTime.UtcNow });
        return id;
    }

    private async Task<Guid> RowAsync(string uploadedBy, string status = "A")
    {
        var media = new Media
        {
            Id = Guid.NewGuid(), FileName = "a.png", ContentType = "image/png", FileSize = 3, EncryptedDek = [1], DekIV = [2], IV = [3],
            Status = status, LamportTs = 1, UploadedBy = uploadedBy, CreatedAt = DateTime.UtcNow,
        };
        await _media.CreateAsync(media);
        return media.Id;
    }

    private async Task<Guid?> ArticleOfAsync(Guid mediaId)
    {
        using var conn = _factory.CreateConnection();
        var id = await conn.ExecuteScalarAsync<string?>("SELECT article_id FROM tbl_media WHERE id = @mediaId", new { mediaId });
        return id == null ? null : Guid.Parse(id);
    }
}
