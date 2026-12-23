using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.RegularExpressions;
using BeeMemoryBank.Api.Models;
using BeeMemoryBank.Core.Interfaces;
using BeeMemoryBank.Core.Models;
using BeeMemoryBank.Core.Services;
using BeeMemoryBank.Storage.Sqlite;
using Dapper;
using Microsoft.Extensions.DependencyInjection;

namespace BeeMemoryBank.Integration.Tests;

/// <summary>Writing an article over the web API and the web editor: the version a write is based on, and the history a
/// protected article must not give away.</summary>
public class ArticleWriteTests : IAsyncLifetime
{
    private const string Password = "articleWritePassword";
    private readonly BmbWebApplicationFactory _api = new();
    private HttpClient _client = null!;

    public async Task InitializeAsync()
    {
        _client = _api.CreateClient();
        await _api.InitializeNodeAsync(password: Password);
        (await _client.PostAsJsonAsync("/api/session/unlock", new { password = Password })).EnsureSuccessStatusCode();
    }

    public Task DisposeAsync()
    {
        _client.Dispose();
        _api.Dispose();
        return Task.CompletedTask;
    }

    private async Task<Guid> CreateAsync(string content, params string[] tags)
    {
        var created = await _client.PostAsJsonAsync("/api/articles", new { title = "Note", treePath = "/Write", content, conceptTags = tags });
        created.StatusCode.Should().Be(HttpStatusCode.Created);
        return (await created.Content.ReadFromJsonAsync<ArticleResponse>())!.Id;
    }

    private async Task<string> EtagAsync(Guid id) =>
        (await _client.GetAsync($"/api/articles/{id}")).Headers.ETag!.Tag;

    private async Task<string> ContentAsync(Guid id) =>
        (await _client.GetFromJsonAsync<ArticleContentResponse>($"/api/articles/{id}/content"))!.Content;

    private async Task ExecuteAsync(string sql, object args)
    {
        using var conn = _api.Services.GetRequiredService<IDbConnectionFactory>().CreateConnection();
        await conn.ExecuteAsync(sql, args);
    }

    private Task<HttpResponseMessage> PutAsync(Guid id, object body, string? ifMatch = null)
    {
        var request = new HttpRequestMessage(HttpMethod.Put, $"/api/articles/{id}") { Content = JsonContent.Create(body) };
        if (ifMatch != null) request.Headers.TryAddWithoutValidation("If-Match", ifMatch);
        return _client.SendAsync(request);
    }

    [Fact]
    public async Task AnEditFromAnotherNodeWithTheSameNumber_IsStillAConflict()
    {
        var id = await CreateAsync("read by the editor");
        var etag = await EtagAsync(id);
        // What a peer's edit that wins the tie leaves behind: the same Lamport number, another author node.
        await ExecuteAsync("UPDATE tbl_article SET source_node_id = @other WHERE id = @id", new { other = Guid.NewGuid(), id });

        var response = await PutAsync(id, new { content = "stale edit" }, etag);

        response.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await ContentAsync(id)).Should().Be("read by the editor");
    }

    [Fact]
    public async Task TheOldNumberFormOfIfMatch_IsStillAccepted()
    {
        var id = await CreateAsync("text");
        var number = Regex.Match(await EtagAsync(id), @"v(\d+)").Groups[1].Value;

        var response = await PutAsync(id, new { content = "new text" }, $"\"v{number}\"");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task TwoWritesBasedOnOneVersion_ExactlyOneGoesThrough()
    {
        var id = await CreateAsync("base");
        var etag = await EtagAsync(id);

        var answers = await Task.WhenAll(
            Enumerable.Range(0, 6).Select(i => PutAsync(id, new { content = $"writer {i}" }, etag)));

        answers.Count(a => a.StatusCode == HttpStatusCode.OK).Should().Be(1);
        answers.Count(a => a.StatusCode == HttpStatusCode.Conflict).Should().Be(5);
    }

    [Fact]
    public async Task HistoryOfAProtectedArticle_GivesNoOldText()
    {
        var id = await CreateAsync("plain secret");
        (await PutAsync(id, new { content = "plain secret, edited" })).EnsureSuccessStatusCode();
        // A version left from before the protection, as a peer of an older release leaves it.
        await ExecuteAsync("UPDATE tbl_article SET protected = 1 WHERE id = @id", new { id });

        var response = await _client.GetAsync($"/api/articles/{id}/versions/1");

        (await response.Content.ReadAsStringAsync()).Should().NotContain("plain secret");
    }

    [Fact]
    public async Task TheSnapshotForAMirror_NamesWhoLastEdited()
    {
        var id = await CreateAsync("first", "alpha");
        (await PutAsync(id, new { content = "second" })).EnsureSuccessStatusCode();
        var issued = await _client.PostAsJsonAsync("/api/auth/remote-token", new { username = "admin", password = Password, label = "mirror" });
        issued.EnsureSuccessStatusCode();
        var token = (await issued.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("token").GetString();

        using var mirror = _api.CreateClient();
        mirror.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        var snapshot = await mirror.GetAsync("/api/folders/by-path/snapshot?path=%2FWrite");

        snapshot.EnsureSuccessStatusCode();
        var article = (await snapshot.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("articles")[0];
        article.GetProperty("updatedBy").GetString().Should().NotBeNullOrEmpty();
    }

    [Fact]
    public async Task TheSnapshotForAMirror_IsRefusedWhenTheVaultLocksWhileItIsBuilt()
    {
        var lockOnRead = false;
        using var api = new BmbWebApplicationFactory
        {
            TestServices = services => services.AddScoped<IArticleBodyRepository>(provider => new BodiesThatLock(
                ActivatorUtilities.CreateInstance<ArticleBodyRepository>(provider), () =>
                {
                    if (lockOnRead) provider.GetRequiredService<SessionService>().Lock();
                }))
        };
        using var owner = api.CreateClient();
        await api.InitializeNodeAsync(password: Password);
        (await owner.PostAsJsonAsync("/api/session/unlock", new { password = Password })).EnsureSuccessStatusCode();
        (await owner.PostAsJsonAsync("/api/articles", new { title = "Note", treePath = "/Write", content = "text" })).EnsureSuccessStatusCode();
        var issued = await owner.PostAsJsonAsync("/api/auth/remote-token", new { username = "admin", password = Password });
        var token = (await issued.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("token").GetString();
        using var mirror = api.CreateClient();
        mirror.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);

        lockOnRead = true;
        var snapshot = await mirror.GetAsync("/api/folders/by-path/snapshot?path=%2FWrite");

        snapshot.StatusCode.Should().Be(HttpStatusCode.Locked, "an answer that says nothing about the texts is not an answer");
    }

    private sealed class BodiesThatLock(IArticleBodyRepository inner, Action onRead) : IArticleBodyRepository
    {
        public Task<EncryptedArticleBody?> GetByArticleIdAsync(Guid articleId)
        {
            onRead();
            return inner.GetByArticleIdAsync(articleId);
        }

        public Task<List<EncryptedArticleBody>> GetAllActiveAsync() => inner.GetAllActiveAsync();
        public Task<List<EncryptedArticleBody>> GetByArticleIdsAsync(IReadOnlyCollection<Guid> articleIds) => inner.GetByArticleIdsAsync(articleIds);
        public Task UpsertAsync(EncryptedArticleBody body, System.Data.IDbTransaction? transaction = null) => inner.UpsertAsync(body, transaction);
        public IAsyncEnumerable<EncryptedArticleBody> StreamActiveAsync(CancellationToken cancellationToken = default) => inner.StreamActiveAsync(cancellationToken);
        public Task<int> PurgeForDeletedArticlesOlderThanAsync(DateTime cutoff) => inner.PurgeForDeletedArticlesOlderThanAsync(cutoff);
    }

    [Fact]
    public async Task OneSaveOfTheWebEditor_WritesOneEvent_AndAStaleSaveLosesNothing()
    {
        var id = await CreateAsync("text one", "alpha");
        using var web = new BmbWebHostFactory();
        web.RouteOutboundHttpThrough(_api.Server.CreateHandler());
        using var browser = await WebLogin.LoginAsync(web, "admin", Password);

        var opened = await OpenEditorAsync(browser, id);
        var eventsBefore = await EventCountAsync(id);
        var saved = await SaveEditorAsync(browser, opened, "Renamed", "text two", "alpha, beta");

        saved.StatusCode.Should().Be(HttpStatusCode.Redirect);
        (await EventCountAsync(id)).Should().Be(eventsBefore + 1, "one save is one write");

        // The page opened before that save is now stale.
        var stale = await SaveEditorAsync(browser, opened, "Note", "typed in the old page", "alpha");

        stale.StatusCode.Should().Be(HttpStatusCode.OK);
        var page = await stale.Content.ReadAsStringAsync();
        page.Should().Contain("typed in the old page").And.Contain("text two", "both texts are on the page to choose from");
        page.Should().NotMatchRegex("<sl-input name=\"title\"[^>]*autofocus", "focusing the title scrolls the warning out of sight");
        (await ContentAsync(id)).Should().Be("text two", "nothing is overwritten without an answer");
    }

    [Fact]
    public async Task RestoringAVersionOfAProtectedArticle_TakesThePassword_AndTheTextStaysSealed()
    {
        var id = await CreateAsync("first sealed text");
        (await _client.PostAsJsonAsync($"/api/articles/{id}/protect", new { passphrase = "pass-1234" })).EnsureSuccessStatusCode();
        (await PutAsync(id, new { content = "second sealed text", passphrase = "pass-1234" })).EnsureSuccessStatusCode();
        var restore = $"/api/articles/{id}/versions/1/restore";

        var without = await _client.PostAsJsonAsync(restore, new { });
        var wrong = await _client.PostAsJsonAsync(restore, new { passphrase = "not-it" });
        var right = await _client.PostAsJsonAsync(restore, new { passphrase = "pass-1234" });

        without.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        wrong.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        right.StatusCode.Should().Be(HttpStatusCode.OK);
        (await _client.GetFromJsonAsync<ArticleResponse>($"/api/articles/{id}"))!.Protected.Should().BeTrue();
        (await ContentAsync(id)).Should().NotContain("sealed text", "the stored body is the sealed blob");
        var unlocked = await _client.PostAsJsonAsync($"/api/articles/{id}/unlock", new { passphrase = "pass-1234" });
        (await unlocked.Content.ReadFromJsonAsync<UnlockArticleResponse>())!.Content.Should().Be("first sealed text");
    }

    [Fact]
    public async Task AVersionSavedUnderAnEarlierPassword_IsRestoredWithBoth()
    {
        var id = await CreateAsync("first secret");
        (await _client.PostAsJsonAsync($"/api/articles/{id}/protect", new { passphrase = "earlier-pass" })).EnsureSuccessStatusCode();
        (await PutAsync(id, new { content = "second secret", passphrase = "earlier-pass" })).EnsureSuccessStatusCode();
        // A node of an older release changes the password without saying so, and the sealed earlier text stays.
        await ExecuteAsync("CREATE TABLE kept AS SELECT * FROM tbl_article_version WHERE article_id = @id", new { id });
        (await _client.PostAsJsonAsync($"/api/articles/{id}/change-passphrase",
            new { oldPassphrase = "earlier-pass", newPassphrase = "current-pass" })).EnsureSuccessStatusCode();
        await ExecuteAsync("DELETE FROM tbl_article_version WHERE article_id = @id; INSERT INTO tbl_article_version SELECT * FROM kept", new { id });
        var version = (await _client.GetFromJsonAsync<JsonElement>($"/api/articles/{id}/versions"))[0].GetProperty("versionNumber").GetInt32();
        var restore = $"/api/articles/{id}/versions/{version}/restore";

        var earlierOnly = await _client.PostAsJsonAsync(restore, new { passphrase = "earlier-pass" });
        earlierOnly.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        (await earlierOnly.Content.ReadAsStringAsync()).Should().Contain("VersionPassphraseRequired");

        (await _client.PostAsJsonAsync(restore, new { passphrase = "current-pass", versionPassphrase = "earlier-pass" })).EnsureSuccessStatusCode();
        var opened = await _client.PostAsJsonAsync($"/api/articles/{id}/unlock", new { passphrase = "current-pass" });
        opened.EnsureSuccessStatusCode();
        (await opened.Content.ReadAsStringAsync()).Should().Contain("first secret");
    }

    [Fact]
    public async Task RestoringAVersion_PutsItsTextBack_UnlessTheArticleChangedMeanwhile()
    {
        var id = await CreateAsync("the good text");
        var stale = await EtagAsync(id);
        (await PutAsync(id, new { content = "a bad edit" })).EnsureSuccessStatusCode();
        var restore = $"/api/articles/{id}/versions/1/restore";

        var late = await _client.PostAsJsonAsync(restore, new { expectedVersion = stale.Trim('"') });
        late.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await ContentAsync(id)).Should().Be("a bad edit");

        (await _client.PostAsJsonAsync(restore, new { })).EnsureSuccessStatusCode();
        (await ContentAsync(id)).Should().Be("the good text");
    }

    [Fact]
    public async Task AnAgentWritingOnAnOldVersion_IsToldWhatToDo_AndWritesNothing()
    {
        await using var rig = await McpToolRig.CreateAsync();
        var article = await rig.ArticleService.CreateAsync("Note", "/Agents", [], "start");
        var read = ArticleVersionToken.Of((await rig.ArticleService.GetMetadataAsync(article.Id))!);
        await rig.ArticleService.AppendAsync(article.Id, "somebody else");

        var answers = new[]
        {
            await rig.WriteTools.UpdateArticle(article.Id, content: "mine", expectedVersion: read),
            await rig.WriteTools.AppendToArticle(article.Id, "mine", read),
            await rig.WriteTools.PrependToArticle(article.Id, "mine", read),
            await rig.WriteTools.ReplaceInArticle(article.Id, "start", "mine", read),
            await rig.ConceptTools.AddTags(article.Id, ["mine"], read),
            await rig.ConceptTools.RemoveTag(article.Id, "mine", read),
        };

        var now = ArticleVersionToken.Of((await rig.ArticleService.GetMetadataAsync(article.Id))!);
        answers.Should().AllSatisfy(a => a.Should().StartWith("Error: ").And.Contain("nothing was written").And.Contain(now));
        (await rig.ArticleService.GetContentAsync(article.Id)).Should().Be("start\n\nsomebody else");
        (await rig.WriteTools.AppendToArticle(article.Id, "mine", now)).Should().NotStartWith("Error:");
    }

    private async Task<long> EventCountAsync(Guid id)
    {
        using var conn = _api.Services.GetRequiredService<IDbConnectionFactory>().CreateConnection();
        return await conn.ExecuteScalarAsync<long>("SELECT COUNT(*) FROM tbl_event WHERE article_id = @id", new { id });
    }

    private sealed record Editor(string Path, Dictionary<string, string> Fields, string Cookie);

    /// <summary>The form of the edit page as the browser would send it back: its hidden fields and antiforgery pair.</summary>
    private static async Task<Editor> OpenEditorAsync(HttpClient browser, Guid id)
    {
        var path = $"/Article/Edit?id={id}";
        var response = await browser.GetAsync(path);
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var html = await response.Content.ReadAsStringAsync();
        var fields = Regex.Matches(html, "<input[^>]*type=\"hidden\"[^>]*>")
            .Select(m => (Name: Regex.Match(m.Value, "name=\"([^\"]*)\""), Value: Regex.Match(m.Value, "value=\"([^\"]*)\"")))
            .Where(f => f.Name.Success)
            .GroupBy(f => f.Name.Groups[1].Value)
            .ToDictionary(g => g.Key, g => WebUtility.HtmlDecode(g.First().Value.Groups[1].Value));
        var antiforgery = response.Headers.TryGetValues("Set-Cookie", out var set)
            ? string.Join("; ", set.Select(c => c.Split(';')[0]))
            : "";
        return new Editor(path, fields, antiforgery);
    }

    private static Task<HttpResponseMessage> SaveEditorAsync(HttpClient browser, Editor editor, string title, string content, string tags)
    {
        var form = new Dictionary<string, string>(editor.Fields)
        {
            ["title"] = title,
            ["content"] = content,
            ["conceptTags"] = tags,
        };
        var request = new HttpRequestMessage(HttpMethod.Post, editor.Path) { Content = new FormUrlEncodedContent(form) };
        var cookies = string.Join("; ", browser.DefaultRequestHeaders.GetValues("Cookie").Append(editor.Cookie).Where(c => c.Length > 0));
        request.Headers.TryAddWithoutValidation("Cookie", cookies);
        return browser.SendAsync(request);
    }
}
