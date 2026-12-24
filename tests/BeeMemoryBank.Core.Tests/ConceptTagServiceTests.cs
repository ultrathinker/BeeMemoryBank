using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using BeeMemoryBank.Embeddings;
using BeeMemoryBank.Core.Embeddings;
using BeeMemoryBank.Core.Interfaces;
using BeeMemoryBank.Core.Models;
using BeeMemoryBank.Core.Services;
using BeeMemoryBank.Storage.Sqlite;
using Dapper;
using FluentAssertions;
using Xunit;

namespace BeeMemoryBank.Core.Tests;

internal sealed class ThrowingEmbeddingGenerator : IEmbeddingGenerator
{
    public int Dimension => 384;
    public string Version => "fake-v1";
    public float[] Generate(string text) => throw new ModelUnavailableException("Model is missing");
}

public class ConceptTagServiceTests : TestFixture
{
    private ConceptTagRepository _conceptTagRepo = null!;
    private ConceptTagService _degradedService = null!;

    public override async Task InitializeAsync()
    {
        await base.InitializeAsync();
        await InitService.InitializeAsync("admin", "TestNode", "password");
        await Session.UnlockAsync("password");

        _conceptTagRepo = new ConceptTagRepository(Factory, ScopeHolder);
        _degradedService = new ConceptTagService(_conceptTagRepo, new ThrowingEmbeddingGenerator(), new NullEventLogger());
    }

    [Fact]
    public async Task SemanticSearch_WhenModelUnavailable_FallsBackToSimpleList()
    {
        // Arrange
        var article = await ArticleService.CreateAsync("Apple Article", "/Path", [], "Content");
        await _conceptTagRepo.SetForArticleAsync(article.Id, new List<string> { "Apple", "Banana" });

        // Act
        var results = await _degradedService.ListAsync("~Apple");

        // Assert
        results.Should().ContainSingle(c => c.Name == "Apple");
    }

    /// <summary>
    /// Asked for every article another node sends: which of its tags still lack a vector is answered from names, not by
    /// reading the vector of every tag in the bank.
    /// </summary>
    [Fact]
    public async Task PrecomputeNewTagEmbeddings_FindsTheTagsWithoutAVector_AndReadsNoStoredOne()
    {
        var article = await ArticleService.CreateAsync("Tagged", "/Path", [], "Content");
        await _conceptTagRepo.SetForArticleAsync(article.Id, ["alpha", "\u0411\u0435\u0442\u0430", "bare"]);
        await _conceptTagRepo.UpdateEmbeddingAsync("alpha", new byte[4], "fake-v1");
        await _conceptTagRepo.UpdateEmbeddingAsync("\u0411\u0435\u0442\u0430", new byte[4], "fake-v1");

        var repo = System.Reflection.DispatchProxy.Create<IConceptTagRepository, NoVectorReads>();
        ((NoVectorReads)(object)repo).Inner = _conceptTagRepo;
        var service = new ConceptTagService(repo, new FlatEmbeddingGenerator(), new NullEventLogger());

        var computed = await service.PrecomputeNewTagEmbeddingsAsync(["ALPHA", "\u0431\u0435\u0442\u0430", "bare", "new"]);

        computed.Keys.Should().BeEquivalentTo(["bare", "new"]);
        (await service.PrecomputeNewTagEmbeddingsAsync([])).Should().BeEmpty();
    }

    private sealed class FlatEmbeddingGenerator : IEmbeddingGenerator
    {
        public int Dimension => 1;
        public string Version => "fake-v1";
        public float[] Generate(string text) => [1f];
    }

    public class NoVectorReads : System.Reflection.DispatchProxy
    {
        public IConceptTagRepository Inner = null!;

        protected override object? Invoke(System.Reflection.MethodInfo? method, object?[]? args) =>
            method!.Name == nameof(IConceptTagRepository.GetWithEmbeddingsAsync)
                ? throw new InvalidOperationException("The stored vectors were read.")
                : method.Invoke(Inner, args);
    }

    /// <summary>
    /// A tag is its name whatever the case of the letters: one row, spelled the same however the writes came, and as the
    /// latest rename said once there was one.
    /// </summary>
    [Fact]
    public async Task ATagWrittenInAnotherCase_IsTheSameTag()
    {
        var one = await ArticleService.CreateAsync("One", "/Path", ["todo"], "Content");
        var two = await ArticleService.CreateAsync("Two", "/Path", ["Todo"], "Content");

        (await _conceptTagRepo.ListAsync(null, 100)).Select(t => t.Name).Should().Equal("Todo");
        foreach (var article in new[] { one, two })
            (await _conceptTagRepo.GetByArticleIdAsync(article.Id)).Should().Equal("Todo");
    }

    [Fact]
    public async Task SetForArticle_WhenModelUnavailable_StillAssociatesTags()
    {
        // Arrange
        var article = await ArticleService.CreateAsync("Cherry Article", "/Path", [], "Content");

        // Act
        await _degradedService.SetForArticleAsync(article.Id, new List<string> { "Cherry", "Date" });

        // Assert
        var tags = await _conceptTagRepo.GetByArticleIdAsync(article.Id);
        tags.Should().BeEquivalentTo("Cherry", "Date");

        var withEmbeddings = await _conceptTagRepo.GetWithEmbeddingsAsync();
        withEmbeddings.Should().BeEmpty();
    }

    [Fact]
    public async Task AddTags_WhenModelUnavailable_StillAssociatesTags()
    {
        // Arrange: an ArticleService whose tag service has no embedding model (the production
        // tag-adding path is ArticleService.AddTagsAsync, which writes the event with the tags).
        var degradedArticles = new ArticleService(
            ArticleRepo, new ArticleBodyRepository(Factory), Session, new NodeIdentityRepository(Factory), new NullLamportClock(),
            new NullEventLogger(), new MediaRepository(Factory, ScopeHolder), FolderRepo, new ArticleVersionRepository(Factory, ScopeHolder),
            new NullActorProvider(), _degradedService, Factory);
        var article = await ArticleService.CreateAsync("Fig Article", "/Path", [], "Content");

        // Act
        var added = await degradedArticles.AddTagsAsync(article.Id, new List<string> { "Fig", "Grape" });

        // Assert
        added.Should().Be(2);
        var tags = await _conceptTagRepo.GetByArticleIdAsync(article.Id);
        tags.Should().BeEquivalentTo("Fig", "Grape");
        var withEmbeddings = await _conceptTagRepo.GetWithEmbeddingsAsync();
        withEmbeddings.Should().BeEmpty("no model, so no embeddings; the tags are still stored");
    }

    [Fact]
    public async Task BackfillEmbeddings_CaseOnlyDuplicateTagNames_DoesNotThrow()
    {
        // tbl_concept_tag.name is UNIQUE but not COLLATE NOCASE at the DB level -- every current
        // write path (SetForArticleAsync etc.) enforces case-insensitive uniqueness before insert,
        // but rows from before that enforcement existed (or any other path that bypasses it) can
        // still collide under OrdinalIgnoreCase. This broke in production: BackfillEmbeddingsAsync
        // built its "already embedded" lookup with ToDictionary(..., OrdinalIgnoreCase), which
        // throws ArgumentException on the first such collision instead of the intended
        // last-one-wins behavior, wedging the whole embedding pending-processor.
        using (var conn = Factory.CreateConnection())
        {
            await conn.ExecuteAsync(
                "INSERT INTO tbl_concept_tag (name, embedding, embedding_model_version) VALUES (@name, @embedding, @version)",
                new[]
                {
                    new { name = "БД", embedding = new byte[4], version = "stale-model-v0" },
                    new { name = "бд", embedding = new byte[4], version = "stale-model-v0" },
                });
        }

        var service = new ConceptTagService(_conceptTagRepo, new FakeEmbeddingGenerator(), new NullEventLogger());
        var act = () => service.BackfillEmbeddingsAsync();

        await act.Should().NotThrowAsync();
    }

    [Fact]
    public async Task BackfillEmbeddings_WhenModelUnavailable_AbortsLoopByPropagating()
    {
        // Arrange
        var article = await ArticleService.CreateAsync("Lemon Article", "/Path", [], "Content");
        await _conceptTagRepo.SetForArticleAsync(article.Id, new List<string> { "Lemon", "Mango" });

        // Act
        var act = () => _degradedService.BackfillEmbeddingsAsync();

        // Assert
        await act.Should().ThrowAsync<ModelUnavailableException>();
    }

    [Fact]
    public async Task Rename_WhenModelUnavailable_StillRenamesTag()
    {
        // Arrange
        var article = await ArticleService.CreateAsync("Nectarine Article", "/Path", [], "Content");
        await _conceptTagRepo.SetForArticleAsync(article.Id, new List<string> { "Nectarine" });

        // Act
        await _degradedService.RenameAsync("Nectarine", "Orange");

        // Assert
        var tags = await _conceptTagRepo.GetByArticleIdAsync(article.Id);
        tags.Should().BeEquivalentTo("Orange");
    }

    /// <summary>
    /// The batch lookup behind every article LIST response must agree with the single-article
    /// lookup right next to it. It did not: the batch query rendered its Guids with
    /// <c>.ToString()</c> (lowercase) while the rows had been written by binding the Guid itself
    /// (uppercase), and SQLite compares TEXT case-sensitively — so `IN` matched nothing and every
    /// listed article came back with an empty tag set while <c>GET /api/articles/{id}</c> returned
    /// the tags correctly. Found on a live two-node test mesh, not by this suite, which had no
    /// coverage of the batch path at all.
    /// </summary>
    [Fact]
    public async Task GetByArticleIds_ReturnsTheSameTagsAsTheSingleArticleLookup()
    {
        var a = await ArticleService.CreateAsync("Plum Article", "/Path", [], "Content");
        var b = await ArticleService.CreateAsync("Quince Article", "/Path", [], "Content");
        await _conceptTagRepo.SetForArticleAsync(a.Id, new List<string> { "Plum", "Fruit" });
        await _conceptTagRepo.SetForArticleAsync(b.Id, new List<string> { "Quince" });

        var batch = await _conceptTagRepo.GetByArticleIdsAsync(new[] { a.Id, b.Id });

        batch.Should().ContainKey(a.Id).WhoseValue.Should().BeEquivalentTo("Plum", "Fruit");
        batch.Should().ContainKey(b.Id).WhoseValue.Should().BeEquivalentTo("Quince");

        // The two lookups are the same question asked two ways; they must never disagree.
        foreach (var id in new[] { a.Id, b.Id })
            batch[id].Should().BeEquivalentTo(await _conceptTagRepo.GetByArticleIdAsync(id));
    }
}
