using System.Text;
using System.Text.Json;
using BeeMemoryBank.Core.Services;
using Microsoft.Extensions.DependencyInjection;

namespace BeeMemoryBank.Integration.Tests;

/// <summary>
/// What a chat tool puts into the model's context is bounded: cut between whole items, with the total and how to see the rest, and never
/// as broken JSON. The model can narrow with limit and path.
/// </summary>
public class ChatToolAnswerLimitTests : ChatTurnTestBase
{
    private const int Notes = 420;

    private async Task<List<Guid>> FillAsync()
    {
        using var scope = Factory.Services.CreateScope();
        var articles = scope.ServiceProvider.GetRequiredService<ArticleService>();
        var ids = new List<Guid>();
        for (var i = 0; i < Notes; i++)
            ids.Add((await articles.CreateAsync($"Harvest {i:D4} " + new string('h', 120), "/Big/Flat", [], "body")).Id);
        return ids;
    }

    /// <summary>Has the model call one tool and returns what the model was given back.</summary>
    private async Task<(string Raw, JsonElement Json)> AskAsync(string tool, object args)
    {
        Model = (_, _) => Sent()[^1].GetProperty("role").GetString() == "tool" ? Text("ok") : Calls(("c1", tool, args));
        var turn = await SayAsync("look");
        turn.Done.GetProperty("content").GetString().Should().Be("ok");
        var raw = ToolAnswer(Sent(), "c1");
        return (raw, JsonDocument.Parse(raw).RootElement.Clone());
    }

    private static void Bounded(string answer) => Encoding.UTF8.GetByteCount(answer).Should().BeLessThanOrEqualTo(30 * 1024);

    [Fact]
    public async Task ALongListOfArticles_IsCutBetweenArticles_WithTheTotalAndAHint()
    {
        await FillAsync();

        var (raw, json) = await AskAsync("bee_list_articles", new { });

        Bounded(raw);
        json.GetProperty("truncated").GetBoolean().Should().BeTrue();
        json.GetProperty("total").GetInt32().Should().Be(Notes);
        var shown = json.GetProperty("articles").GetArrayLength();
        shown.Should().BeInRange(20, Notes - 1);
        json.GetProperty("notice").GetString().Should().Contain($"{Notes - shown} more").And.Contain("narrow");
    }

    [Fact]
    public async Task ALimitOfTheModel_IsHonoured()
    {
        await FillAsync();

        var (_, json) = await AskAsync("bee_list_articles", new { treePath = "/Big", limit = 5, offset = 10 });

        json.GetProperty("articles").GetArrayLength().Should().Be(5);
        json.GetProperty("total").GetInt32().Should().Be(Notes);
    }

    [Fact]
    public async Task ABigTree_IsCutInsideItsFolders()
    {
        await FillAsync();

        var (raw, json) = await AskAsync("bee_get_tree", new { path = "/Big" });

        Bounded(raw);
        json.GetProperty("truncated").GetBoolean().Should().BeTrue();
        json.GetProperty("totalArticles").GetInt32().Should().Be(Notes);
        var flat = json.GetProperty("paths").EnumerateArray().Single(p => p.GetProperty("path").GetString() == "/Big/Flat");
        var shown = flat.GetProperty("articles").GetArrayLength();
        shown.Should().BeInRange(20, Notes - 1);
        flat.GetProperty("articlesOmitted").GetInt32().Should().Be(Notes - shown);
        json.GetProperty("notice").GetString().Should().Contain("narrow");
    }

    [Theory]
    [InlineData("bee_search")]
    [InlineData("bee_search_content")]
    public async Task ASearchThatMatchesMuch_GivesTotalAndLimit(string tool)
    {
        await FillAsync();

        var (raw, json) = await AskAsync(tool, new { keywords = "Harvest" });

        Bounded(raw);
        json.GetProperty("limit").GetInt32().Should().Be(50);
        json.GetProperty("total").GetInt32().Should().BeGreaterThan(50);
        json.GetProperty("articles").GetArrayLength().Should().Be(50);
        json.GetProperty("truncated").GetBoolean().Should().BeTrue();
    }

    [Fact]
    public async Task ALongArticle_IsGivenInParts_AndCannotBeRewrittenFromOnePart()
    {
        using var scope = Factory.Services.CreateScope();
        var body = "start " + string.Concat(Enumerable.Range(0, 9_000).Select(i => $"line {i}\n")) + " the very end";
        var id = (await scope.ServiceProvider.GetRequiredService<ArticleService>().CreateAsync("Long", "/Big", [], body)).Id;

        var (raw, first) = await AskAsync("bee_get_article", new { id });
        Bounded(raw);
        first.GetProperty("truncated").GetBoolean().Should().BeTrue();
        first.GetProperty("contentLength").GetInt32().Should().Be(body.Length);
        var read = new StringBuilder(first.GetProperty("content").GetString());
        var next = first.GetProperty("nextOffset").GetInt32();
        read.Length.Should().Be(next);

        while (read.Length < body.Length)
        {
            var (part, json) = await AskAsync("bee_get_article", new { id, offset = read.Length });
            Bounded(part);
            read.Append(json.GetProperty("content").GetString());
        }
        read.ToString().Should().Be(body);

        // Writing back only what one answer held would cut the article off.
        Model = (_, _) => Sent()[^1].GetProperty("role").GetString() == "tool"
            ? Text("ok")
            : Calls(("c2", "bee_update_article", new { id, content = first.GetProperty("content").GetString() }));
        var paused = await SayAsync("rewrite");
        await ConfirmAsync(paused.ConversationId, paused.PendingCall);
        ToolAnswer(Sent(), "c2").Should().Contain("error").And.Contain("bee_replace_in_article");
        (await scope.ServiceProvider.GetRequiredService<ArticleService>().GetContentAsync(id)).Should().Be(body);
    }

    [Fact]
    public async Task AHugeTitle_StillAdvancesListAndSearchPages_WithinTheBudget()
    {
        using var scope = Factory.Services.CreateScope();
        var articles = scope.ServiceProvider.GetRequiredService<ArticleService>();
        var hugeTitle = new string('x', 30_000);
        await articles.CreateAsync(hugeTitle, "/HugeTitle", [], "body");

        var (listRaw, listJson) = await AskAsync("bee_list_articles", new { treePath = "/HugeTitle" });
        Bounded(listRaw);
        listJson.GetProperty("articles").GetArrayLength().Should().Be(1);
        listJson.GetProperty("truncated").GetBoolean().Should().BeFalse();

        var (searchRaw, searchJson) = await AskAsync("bee_search", new { keywords = "xxxxxxxx" });
        Bounded(searchRaw);
        searchJson.GetProperty("articles").GetArrayLength().Should().Be(1);
    }

    [Fact]
    public async Task APagedTree_ReportsTotalArticlesAcrossTheWholeTree()
    {
        using var scope = Factory.Services.CreateScope();
        var articles = scope.ServiceProvider.GetRequiredService<ArticleService>();
        for (var i = 0; i < 4; i++)
        {
            await articles.CreateAsync($"Note A{i}", $"/Paged/F{i}", [], "b");
            await articles.CreateAsync($"Note B{i}", $"/Paged/F{i}", [], "b");
        }

        var (raw, json) = await AskAsync("bee_get_tree", new { path = "/Paged", limit = 1, offset = 0 });
        Bounded(raw);
        json.GetProperty("total").GetInt32().Should().Be(5); // /Paged plus 4 children
        json.GetProperty("totalArticles").GetInt32().Should().Be(8);
        json.GetProperty("notice").GetString().Should().Contain("8 more article(s)").And.NotContain("0 more article(s)");
    }

    [Fact]
    public async Task AnArticleThatFitsInOneAnswer_CanBeShortenedWithUpdate()
    {
        using var scope = Factory.Services.CreateScope();
        var articles = scope.ServiceProvider.GetRequiredService<ArticleService>();
        // Between ItemsBytes (29,184) and MaxAnswerBytes (30,720): previously read whole but rejected on shorter update.
        var body = new string('a', 29_500);
        var id = (await articles.CreateAsync("Fits", "/Fit", [], body)).Id;

        var (raw, read) = await AskAsync("bee_get_article", new { id });
        Bounded(raw);
        read.TryGetProperty("truncated", out _).Should().BeFalse("the whole article fit in one answer");
        read.GetProperty("content").GetString().Should().Be(body);

        var shorter = new string('a', 29_300);
        Model = (_, _) => Sent()[^1].GetProperty("role").GetString() == "tool"
            ? Text("ok")
            : Calls(("c2", "bee_update_article", new { id, content = shorter }));
        var paused = await SayAsync("shorten");
        await ConfirmAsync(paused.ConversationId, paused.PendingCall);
        ToolAnswer(Sent(), "c2").Should().NotContain("error");
        (await articles.GetContentAsync(id)).Should().Be(shorter);
    }

    [Fact]
    public async Task AnArticleWhoseMetadataExceedsTheBudget_StillReturnsACompactBoundedEnvelope()
    {
        using var scope = Factory.Services.CreateScope();
        var articles = scope.ServiceProvider.GetRequiredService<ArticleService>();
        var tags = Enumerable.Range(0, 700).Select(i => $"very-long-tag-name-{i:D4}-{new string('t', 32)}").ToList();
        var id = (await articles.CreateAsync("ManyTags", "/Tags", tags, "short body")).Id;

        var (raw, json) = await AskAsync("bee_get_article", new { id });
        Bounded(raw);
        json.GetProperty("truncated").GetBoolean().Should().BeTrue();
        json.GetProperty("id").GetGuid().Should().Be(id);
    }
}
