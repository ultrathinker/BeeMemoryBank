using BeeMemoryBank.Core.Embeddings;
using BeeMemoryBank.Core.Services;
using BeeMemoryBank.Storage.Sqlite;
using Dapper;
using System.Runtime.InteropServices;

namespace BeeMemoryBank.Core.Tests;

/// <summary>
/// Integration coverage for <see cref="SearchService.SearchIndexedContentAsync"/>: the
/// wiring between <c>IndexBuilder.SearchRanked</c>, <c>ArticleRepository.GetByIdsAsync</c>, and
/// folder-scope ACL filtering (<c>ICallerScope.FilterArticles</c>). The BM25 ranking math itself is
/// covered exhaustively (and independently hand-checked) by
/// <c>BeeMemoryBank.Search.Tests.Indexing.IndexBuilderSearchRankedTests</c> -- these tests instead
/// prove <see cref="SearchService"/> hydrates and filters <c>IndexBuilder</c>'s results correctly.
///
/// <para>
/// This fixture does not run <c>PendingIndexProcessor</c> (the background indexer), so each
/// test feeds <see cref="TestFixture.IndexBuilder"/> directly with the same plaintext it just wrote
/// via <see cref="TestFixture.ArticleService"/> -- simulating what that background processor would
/// eventually do, without depending on it.
/// </para>
/// </summary>
public class SearchIndexedContentTests : TestFixture
{
    public override async Task InitializeAsync()
    {
        await base.InitializeAsync();
        await InitService.InitializeAsync("admin", "TestNode", "password");
        await Session.UnlockAsync("password");
    }

    [Fact]
    public async Task SearchIndexedContentAsync_ReturnsMatchingArticles_InDescendingScoreOrder()
    {
        var strongMatch = await ArticleService.CreateAsync("Strong", "/", [], "zzzneedle zzzneedle zzzneedle zzzfiller");
        var weakMatch = await ArticleService.CreateAsync("Weak", "/", [], "zzzneedle zzzfiller zzzfiller zzzfiller");
        var noMatch = await ArticleService.CreateAsync("NoMatch", "/", [], "zzzunrelated content only");

        IndexBuilder.AddOrUpdateDocument(strongMatch.Id, strongMatch.FolderId ?? Guid.Empty, "zzzneedle zzzneedle zzzneedle zzzfiller");
        IndexBuilder.AddOrUpdateDocument(weakMatch.Id, weakMatch.FolderId ?? Guid.Empty, "zzzneedle zzzfiller zzzfiller zzzfiller");
        IndexBuilder.AddOrUpdateDocument(noMatch.Id, noMatch.FolderId ?? Guid.Empty, "zzzunrelated content only");

        var results = await SearchService.SearchIndexedContentAsync("zzzneedle");

        results.Select(a => a.Id).Should().Equal(
            [strongMatch.Id, weakMatch.Id],
            "results must come back in descending BM25 score order (the higher-term-frequency article "
                + "first), and the article that does not contain the query term must be excluded entirely");
    }

    [Fact]
    public async Task SearchIndexedContentAsync_AppliesFolderScopeAclFiltering()
    {
        var workArticle = await ArticleService.CreateAsync("Work note", "/Work", [], "zzzsecretproject details");
        var personalArticle = await ArticleService.CreateAsync("Personal note", "/Personal", [], "zzzsecretproject plans");

        IndexBuilder.AddOrUpdateDocument(workArticle.Id, workArticle.FolderId ?? Guid.Empty, "zzzsecretproject details");
        IndexBuilder.AddOrUpdateDocument(personalArticle.Id, personalArticle.FolderId ?? Guid.Empty, "zzzsecretproject plans");

        // Both articles were created under the default (unrestricted) scope above. Now restrict
        // the caller -- shared by SearchService and every repository under this fixture -- to
        // /Work only, and verify the search result respects it exactly like every other read path.
        ScopeHolder.Scope = new HttpCallerScope(false,
            new HashSet<string>(StringComparer.OrdinalIgnoreCase),
            new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "/Work" });

        var results = await SearchService.SearchIndexedContentAsync("zzzsecretproject");

        results.Select(a => a.Id).Should().Equal(
            [workArticle.Id],
            "folder-scope ACL filtering must exclude the /Personal article even though it matches the query -- "
                + "IndexBuilder has no concept of folder ACLs at all, so this must come from FilterArticles");
    }

    [Fact]
    public async Task SearchIndexedContentAsync_NoDocumentMatches_ReturnsEmpty()
    {
        var article = await ArticleService.CreateAsync("Something", "/", [], "zzzhello world");
        IndexBuilder.AddOrUpdateDocument(article.Id, article.FolderId ?? Guid.Empty, "zzzhello world");

        var results = await SearchService.SearchIndexedContentAsync("zzznonexistentterm");

        results.Should().BeEmpty();
    }

    [Fact]
    public async Task SearchIndexedContentAsync_EmptyQuery_ReturnsEmpty_NotException()
    {
        var article = await ArticleService.CreateAsync("Something", "/", [], "zzzhello world");
        IndexBuilder.AddOrUpdateDocument(article.Id, article.FolderId ?? Guid.Empty, "zzzhello world");

        var act = async () => await SearchService.SearchIndexedContentAsync("   ");

        var results = await act();
        results.Should().BeEmpty();
    }

    [Fact]
    public async Task SearchIndexedContentAsync_RestrictedCaller_WidensPastHiddenResultsToReturn20Visible()
    {
        var secretFolder = Guid.NewGuid();
        var publicFolder = Guid.NewGuid();
        var now = DateTime.UtcNow.ToString("o");
        var visibleIds = new List<Guid>();

        using (var conn = Factory.CreateConnection())
        {
            await conn.ExecuteAsync(
                @"INSERT INTO tbl_folder (id, path, name, parent_path, status, created_at, updated_at)
                  VALUES (@s, '/Secret', 'Secret', '/', 'A', @now, @now),
                         (@p, '/Public', 'Public', '/', 'A', @now, @now)",
                new { s = secretFolder, p = publicFolder, now });

            // 250 hidden articles rank higher than all 20 visible ones (widens 20 -> 200 -> 2000).
            for (int i = 0; i < 250; i++)
            {
                var id = Guid.NewGuid();
                await conn.ExecuteAsync(
                    @"INSERT INTO tbl_article (id, title, tree_path, folder_id, status, created_at, updated_at)
                      VALUES (@id, @title, '/Secret', @folderId, 'A', @now, @now)",
                    new { id, title = $"Secret {i}", folderId = secretFolder, now });
                IndexBuilder.AddOrUpdateDocument(id, secretFolder, "widenneedle widenneedle widenneedle widenneedle");
            }

            for (int i = 0; i < 20; i++)
            {
                var id = Guid.NewGuid();
                visibleIds.Add(id);
                await conn.ExecuteAsync(
                    @"INSERT INTO tbl_article (id, title, tree_path, folder_id, status, created_at, updated_at)
                      VALUES (@id, @title, '/Public', @folderId, 'A', @now, @now)",
                    new { id, title = $"Public {i}", folderId = publicFolder, now });
                IndexBuilder.AddOrUpdateDocument(id, publicFolder, "widenneedle filler filler filler filler");
            }
        }

        ScopeHolder.Scope = new HttpCallerScope(false,
            new HashSet<string>(StringComparer.OrdinalIgnoreCase),
            new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "/Public" });

        var results = await SearchService.SearchIndexedContentAsync("widenneedle", topK: 20);

        results.Should().HaveCount(20);
        results.Select(a => a.Id).Should().BeEquivalentTo(visibleIds);
    }

    [Fact]
    public async Task SearchByEmbeddingAndChunk_RestrictedCaller_WidensPastHiddenResultsToReturn20Visible()
    {
        var secretFolder = Guid.NewGuid();
        var publicFolder = Guid.NewGuid();
        var now = DateTime.UtcNow.ToString("o");
        var visibleIds = new List<Guid>();
        float[] query = [1f, 0f, 0f, 0f];
        float[] highVec = [1f, 0f, 0f, 0f];
        float[] lowVec = [0.8f, 0.6f, 0f, 0f];
        var highBytes = MemoryMarshal.AsBytes(highVec.AsSpan()).ToArray();
        var lowBytes = MemoryMarshal.AsBytes(lowVec.AsSpan()).ToArray();
        var (highQ, highScale, _) = Int8Quantizer.Quantize(highVec);
        var (lowQ, lowScale, _) = Int8Quantizer.Quantize(lowVec);

        var chunkCache = new ChunkEmbeddingVectorCache(Factory);
        var chunkRepo = new ArticleChunkEmbeddingRepository(Factory, chunkCache);
        var articleRepo = new ArticleRepository(Factory, ScopeHolder, VectorCache, searchMetrics: null, chunkCache);

        using (var conn = Factory.CreateConnection())
        {
            await conn.ExecuteAsync(
                @"INSERT INTO tbl_folder (id, path, name, parent_path, status, created_at, updated_at)
                  VALUES (@s, '/Secret', 'Secret', '/', 'A', @now, @now),
                         (@p, '/Public', 'Public', '/', 'A', @now, @now)",
                new { s = secretFolder, p = publicFolder, now });

            for (int i = 0; i < 250; i++)
            {
                var id = Guid.NewGuid();
                await conn.ExecuteAsync(
                    @"INSERT INTO tbl_article (id, title, tree_path, folder_id, status, embedding_projection, created_at, updated_at)
                      VALUES (@id, @title, '/Secret', @folderId, 'A', @vec, @now, @now)",
                    new { id, title = $"Secret {i}", folderId = secretFolder, vec = highBytes, now });
                await chunkRepo.ReplaceChunksAsync(id, [(highQ, highScale)], "m1");
            }

            for (int i = 0; i < 20; i++)
            {
                var id = Guid.NewGuid();
                visibleIds.Add(id);
                await conn.ExecuteAsync(
                    @"INSERT INTO tbl_article (id, title, tree_path, folder_id, status, embedding_projection, created_at, updated_at)
                      VALUES (@id, @title, '/Public', @folderId, 'A', @vec, @now, @now)",
                    new { id, title = $"Public {i}", folderId = publicFolder, vec = lowBytes, now });
                await chunkRepo.ReplaceChunksAsync(id, [(lowQ, lowScale)], "m1");
            }
        }

        VectorCache.Invalidate();
        ScopeHolder.Scope = new HttpCallerScope(false,
            new HashSet<string>(StringComparer.OrdinalIgnoreCase),
            new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "/Public" });

        var byFull = await articleRepo.SearchByEmbeddingAsync(query, topK: 20);
        byFull.Should().HaveCount(20);
        byFull.Select(a => a.Id).Should().BeEquivalentTo(visibleIds);

        var byChunk = await articleRepo.SearchByChunkEmbeddingAsync(query, topK: 20);
        byChunk.Should().HaveCount(20);
        byChunk.Select(a => a.Id).Should().BeEquivalentTo(visibleIds);
    }

    [Fact]
    public async Task SearchByEmbeddingAndChunk_ProtectedOldVectors_DoNotTakeTopKSlots()
    {
        var now = DateTime.UtcNow.ToString("o");
        var liveIds = new List<Guid>();
        var protectedIds = new List<Guid>();
        float[] query = [1f, 0f, 0f, 0f];
        float[] highVec = [1f, 0f, 0f, 0f];
        float[] lowVec = [0.8f, 0.6f, 0f, 0f];
        var highBytes = MemoryMarshal.AsBytes(highVec.AsSpan()).ToArray();
        var lowBytes = MemoryMarshal.AsBytes(lowVec.AsSpan()).ToArray();
        var (highQ, highScale, _) = Int8Quantizer.Quantize(highVec);
        var (lowQ, lowScale, _) = Int8Quantizer.Quantize(lowVec);

        var chunkCache = new ChunkEmbeddingVectorCache(Factory);
        var chunkRepo = new ArticleChunkEmbeddingRepository(Factory, chunkCache);
        var articleRepo = new ArticleRepository(Factory, ScopeHolder, VectorCache, searchMetrics: null, chunkCache);

        using (var conn = Factory.CreateConnection())
        {
            for (int i = 0; i < 10; i++)
            {
                var id = Guid.NewGuid();
                protectedIds.Add(id);
                await conn.ExecuteAsync(
                    @"INSERT INTO tbl_article (id, title, tree_path, status, protected, embedding_projection, created_at, updated_at)
                      VALUES (@id, @title, '/', 'A', 1, @vec, @now, @now)",
                    new { id, title = $"Protected {i}", vec = highBytes, now });
                await chunkRepo.ReplaceChunksAsync(id, [(highQ, highScale)], "m1");
            }

            for (int i = 0; i < 5; i++)
            {
                var id = Guid.NewGuid();
                liveIds.Add(id);
                await conn.ExecuteAsync(
                    @"INSERT INTO tbl_article (id, title, tree_path, status, protected, embedding_projection, created_at, updated_at)
                      VALUES (@id, @title, '/', 'A', 0, @vec, @now, @now)",
                    new { id, title = $"Live {i}", vec = lowBytes, now });
                await chunkRepo.ReplaceChunksAsync(id, [(lowQ, lowScale)], "m1");
            }
        }

        VectorCache.Invalidate();

        var byFull = await articleRepo.SearchByEmbeddingAsync(query, topK: 5);
        byFull.Should().HaveCount(5);
        byFull.Select(a => a.Id).Should().BeEquivalentTo(liveIds);
        byFull.Select(a => a.Id).Should().NotContain(protectedIds);

        var byChunk = await articleRepo.SearchByChunkEmbeddingAsync(query, topK: 5);
        byChunk.Should().HaveCount(5);
        byChunk.Select(a => a.Id).Should().BeEquivalentTo(liveIds);
        byChunk.Select(a => a.Id).Should().NotContain(protectedIds);
    }
}
