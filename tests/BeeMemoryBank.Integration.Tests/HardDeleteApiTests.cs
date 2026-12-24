using System.Net;
using System.Net.Http.Json;
using System.Text.Json;

namespace BeeMemoryBank.Integration.Tests;

/// <summary>
/// Delete Forever over the API: a folder is named by its row, the deletion takes what the preview showed or nothing, and the
/// deleted twin of a live folder is purged without the live one.
/// </summary>
public sealed class HardDeleteApiTests : IAsyncLifetime
{
    private const string Password = "hard-delete-api-Pw-1";
    private readonly BmbWebApplicationFactory _factory = new();
    private HttpClient _client = null!;

    public async Task InitializeAsync()
    {
        await _factory.InitializeNodeAsync("Purge node", Password);
        _client = _factory.CreateClient();
        (await _client.PostAsJsonAsync("/api/session/unlock", new { password = Password })).EnsureSuccessStatusCode();
    }

    public Task DisposeAsync()
    {
        _client.Dispose();
        _factory.Dispose();
        return Task.CompletedTask;
    }

    [Fact]
    public async Task TheDeletedTwinOfALiveFolder_IsPurgedByItsRow_AndTheLiveFolderStays()
    {
        var dead = await CreateFolderAsync("/Projects");
        (await _client.DeleteAsync("/api/folders?path=/Projects")).EnsureSuccessStatusCode();
        await CreateFolderAsync("/Projects");
        var article = await CreateArticleAsync("Live", "/Projects");

        var preview = await PreviewAsync(dead);
        preview.GetProperty("status").GetString().Should().Be("D");
        preview.GetProperty("liveFolderAtPath").GetBoolean().Should().BeTrue();
        preview.GetProperty("liveArticlesCount").GetInt32().Should().Be(0);

        (await DeleteAsync(dead, preview)).StatusCode.Should().Be(HttpStatusCode.OK);

        (await _client.GetAsync($"/api/articles/{article}")).StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task ALiveFolderThatChangedSinceThePreview_IsNotDeleted_UntilItIsPreviewedAgain()
    {
        var folder = await CreateFolderAsync("/Work");
        await CreateArticleAsync("Seen", "/Work");
        var preview = await PreviewAsync(folder);
        preview.GetProperty("status").GetString().Should().Be("A");
        preview.GetProperty("liveArticlesCount").GetInt32().Should().Be(1);
        var unseen = await CreateArticleAsync("Unseen", "/Work");

        var refused = await DeleteAsync(folder, preview);

        refused.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await _client.GetAsync($"/api/articles/{unseen}")).StatusCode.Should().Be(HttpStatusCode.OK);

        var again = await PreviewAsync(folder);
        again.GetProperty("liveArticlesCount").GetInt32().Should().Be(2);
        (await DeleteAsync(folder, again)).StatusCode.Should().Be(HttpStatusCode.OK);
        (await _client.GetAsync($"/api/articles/{unseen}")).StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task AFolderThatIsNotThere_AnswersNotFound()
    {
        var unknown = Guid.NewGuid();

        (await _client.PostAsJsonAsync("/api/hard-delete/folder/preview", new { folderId = unknown }))
            .StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await _client.PostAsJsonAsync("/api/hard-delete/folder", new { folderId = unknown, status = "A", token = "x" }))
            .StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task ADeletedArticleOfAGoneFolder_IsListedAsNeedingOne_AndRestoredWhereItIsSaid()
    {
        await CreateFolderAsync("/Kept");
        var inKept = await CreateArticleAsync("Stays", "/Kept");
        (await _client.DeleteAsync($"/api/articles/{inKept}")).EnsureSuccessStatusCode();
        await CreateFolderAsync("/Gone");
        var inGone = await CreateArticleAsync("Orphan", "/Gone");
        (await _client.DeleteAsync($"/api/articles/{inGone}")).EnsureSuccessStatusCode();
        (await _client.DeleteAsync("/api/folders?path=/Gone")).EnsureSuccessStatusCode();

        var list = await _client.GetFromJsonAsync<JsonElement>("/api/hard-delete/list?status=DeletedOnly");
        var places = list.GetProperty("items").EnumerateArray()
            .Where(i => i.GetProperty("type").GetString() == "article")
            .ToDictionary(i => i.GetProperty("id").GetGuid(), i => i.GetProperty("restoreFolder").GetString());
        places[inKept].Should().Be("/Kept");
        places[inGone].Should().BeNull();

        (await _client.PostAsync($"/api/hard-delete/restore/article/{inGone}", null))
            .StatusCode.Should().Be(HttpStatusCode.BadRequest);
        var restored = await _client.PostAsync($"/api/hard-delete/restore/article/{inGone}?folder=/Back", null);
        restored.StatusCode.Should().Be(HttpStatusCode.OK);
        var copy = (await restored.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("newArticleId").GetGuid();
        (await _client.GetFromJsonAsync<JsonElement>($"/api/articles/{copy}")).GetProperty("treePath").GetString().Should().Be("/Back");
    }

    private async Task<Guid> CreateFolderAsync(string path)
    {
        var created = await _client.PostAsJsonAsync("/api/folders", new { path });
        created.EnsureSuccessStatusCode();
        return (await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();
    }

    private async Task<Guid> CreateArticleAsync(string title, string path)
    {
        var created = await _client.PostAsJsonAsync("/api/articles", new { title, treePath = path, conceptTags = new[] { "t" }, content = "body" });
        created.EnsureSuccessStatusCode();
        return (await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();
    }

    private async Task<JsonElement> PreviewAsync(Guid folderId)
    {
        var response = await _client.PostAsJsonAsync("/api/hard-delete/folder/preview", new { folderId });
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<JsonElement>();
    }

    private Task<HttpResponseMessage> DeleteAsync(Guid folderId, JsonElement preview) =>
        _client.PostAsJsonAsync("/api/hard-delete/folder",
            new { folderId, status = preview.GetProperty("status").GetString(), token = preview.GetProperty("token").GetString() });
}
