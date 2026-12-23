using BeeMemoryBank.Core.Exceptions;
using BeeMemoryBank.Core.Models;
using BeeMemoryBank.Core.Services;
using Dapper;

namespace BeeMemoryBank.Core.Tests;

/// <summary>What one save writes: nothing when nothing changed, no text version for a change of metadata alone, and
/// nothing at all into an article mirrored from another node.</summary>
public class ArticleSaveSemanticsTests : TestFixture
{
    public override async Task InitializeAsync()
    {
        await base.InitializeAsync();
        await InitService.InitializeAsync("admin", "TestNode", "password");
        await Session.UnlockAsync("password");
    }

    private async Task<long> VersionRowsAsync(Guid id)
    {
        using var conn = Factory.CreateConnection();
        return await conn.ExecuteScalarAsync<long>("SELECT COUNT(*) FROM tbl_article_version WHERE article_id = @id", new { id });
    }

    [Fact]
    public async Task SavingWhatIsAlreadyThere_WritesNothing()
    {
        var article = await ArticleService.CreateAsync("Same", "/Save", ["one"], "body");
        var before = (await ArticleService.GetMetadataAsync(article.Id))!;

        await ArticleService.UpdateAsync(article.Id, "Same", "/Save", ["one"], "body");

        var after = (await ArticleService.GetMetadataAsync(article.Id))!;
        after.UpdatedAt.Should().Be(before.UpdatedAt);
        (await VersionRowsAsync(article.Id)).Should().Be(0);
    }

    [Fact]
    public async Task ChangingOnlyTheTitle_KeepsNoTextVersion()
    {
        var article = await ArticleService.CreateAsync("Old title", "/Save", [], "body");

        await ArticleService.UpdateAsync(article.Id, "New title", "/Save", null, "body");

        (await ArticleService.GetMetadataAsync(article.Id))!.Title.Should().Be("New title");
        (await VersionRowsAsync(article.Id)).Should().Be(0);
    }

    [Fact]
    public async Task ReadableTextNeverReplacesASealedBodyThroughAnOrdinaryWrite()
    {
        var article = await ArticleService.CreateAsync("Sealed", "/Save", [], "body");
        await ArticleService.ProtectAsync(article.Id, "pass-1234", null);

        Func<Task> update = () => ArticleService.UpdateAsync(article.Id, plaintext: "readable");
        Func<Task> append = () => ArticleService.AppendAsync(article.Id, "more");

        await update.Should().ThrowAsync<PassphraseRequiredException>();
        await append.Should().ThrowAsync<PassphraseRequiredException>();
        (await ArticleService.UnlockContentAsync(article.Id, "pass-1234")).Should().Be("body");
    }

    [Fact]
    public async Task AStaleVersionRefusesEveryWrite_AndTheCurrentOneIsNamed()
    {
        var article = await ArticleService.CreateAsync("Versioned", "/Save", ["a"], "body");
        var read = ArticleVersionToken.Of((await ArticleService.GetMetadataAsync(article.Id))!);
        await ArticleService.UpdateAsync(article.Id, plaintext: "written meanwhile", expectedVersion: read);

        var writes = new Func<Task>[]
        {
            () => ArticleService.UpdateAsync(article.Id, plaintext: "stale", expectedVersion: read),
            () => ArticleService.AppendAsync(article.Id, "stale", read),
            () => ArticleService.PrependAsync(article.Id, "stale", read),
            () => ArticleService.ReplaceInAsync(article.Id, "body", "stale", read),
            () => ArticleService.AddTagsAsync(article.Id, ["stale"], read),
            () => ArticleService.RemoveTagAsync(article.Id, "a", read),
            () => ArticleService.MoveAsync(article.Id, "/Elsewhere", read),
            () => ArticleService.SaveAsync(article.Id, new ArticleSave { Content = "stale", ExpectedVersion = read }),
            () => ArticleService.ProtectAsync(article.Id, "pass-1234", null, read),
        };
        foreach (var write in writes)
            (await write.Should().ThrowAsync<VersionConflictException>())
                .Which.CurrentVersion.Should().Be(ArticleVersionToken.Of((await ArticleService.GetMetadataAsync(article.Id))!));

        (await ArticleService.GetContentAsync(article.Id)).Should().Be("written meanwhile");
    }

    [Fact]
    public async Task ProtectingWithAChangeOfTextAndTitle_IsOneWrite_AndAWrongStepWritesNothing()
    {
        var article = await ArticleService.CreateAsync("One save", "/Save", [], "body");

        await ArticleService.SaveAsync(article.Id, new ArticleSave
        {
            Title = "Sealed now", Content = "new body", Protection = ProtectionChange.Enable, NewPassphrase = "pass-1234"
        });

        var saved = (await ArticleService.GetMetadataAsync(article.Id))!;
        saved.Title.Should().Be("Sealed now");
        saved.Protected.Should().BeTrue();
        (await ArticleService.UnlockContentAsync(article.Id, "pass-1234")).Should().Be("new body");
        (await VersionRowsAsync(article.Id)).Should().Be(0);

        Func<Task> wrong = () => ArticleService.SaveAsync(article.Id, new ArticleSave
        {
            Title = "Must not land", Content = "nor this", Passphrase = "wrong-pass"
        });
        await wrong.Should().ThrowAsync<System.Security.Cryptography.CryptographicException>();
        (await ArticleService.GetMetadataAsync(article.Id))!.Title.Should().Be("Sealed now");
    }

    [Theory]
    [InlineData("update")]
    [InlineData("append")]
    [InlineData("tags")]
    [InlineData("delete")]
    public async Task AnArticleMirroredFromAnotherNode_RefusesEveryWrite_EvenForTheNodeItself(string write)
    {
        var article = await ArticleService.CreateAsync("Mirror", "/Save", [], "body");
        using (var conn = Factory.CreateConnection())
            await conn.ExecuteAsync("UPDATE tbl_article SET remote_subscription_id = @sub WHERE id = @id",
                new { sub = Guid.NewGuid(), id = article.Id });
        ScopeHolder.Scope = SystemCallerScope.Instance; // a phone: no HTTP caller, everything allowed

        Func<Task> act = write switch
        {
            "update" => () => ArticleService.UpdateAsync(article.Id, plaintext: "changed"),
            "append" => () => ArticleService.AppendAsync(article.Id, "more"),
            "tags" => () => ArticleService.AddTagsAsync(article.Id, ["extra"]),
            _ => () => ArticleService.DeleteAsync(article.Id),
        };

        await act.Should().ThrowAsync<ReadOnlyAccessException>();
        (await ArticleService.GetContentAsync(article.Id)).Should().Be("body");
    }
}
