using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using BeeMemoryBank.Web.Models;
using BeeMemoryBank.Core.Models;
using BeeMemoryBank.Core.Services;

namespace BeeMemoryBank.Web.Services;

public partial class ApiClient
{
    // ─── Tree ─────────────────────────────────────────────────────────────────

    public async Task<TreeChildrenDto?> GetChildrenAsync(string path = "/")
    {
        // Raw GetAsync, not GetFromJsonAsync<T>: that throws on non-success, which would surface
        // an ACL-denied folder (404 from the API) as a 500. The caller's contract is
        // "null → 404 for the user".
        var resp = await http.GetAsync($"/api/tree/children?path={Uri.EscapeDataString(path)}");
        if (!resp.IsSuccessStatusCode) return null;
        return await resp.Content.ReadFromJsonAsync<TreeChildrenDto>(JsonOpts);
    }

    public async Task<Dictionary<string, List<string>>?> GetFullTreeAsync() =>
        await http.GetFromJsonAsync<Dictionary<string, List<string>>>("/api/tree", JsonOpts);

    public async Task<FolderPermissionsDto?> GetFolderPermissionsAsync(string path)
    {
        var resp = await http.GetAsync($"/api/access/folder-permissions?path={Uri.EscapeDataString(path)}");
        if (!resp.IsSuccessStatusCode) return null;
        return await resp.Content.ReadFromJsonAsync<FolderPermissionsDto>(JsonOpts);
    }

    public async Task<string[]> GetReadOnlyPathsAsync()
    {
        var resp = await http.GetAsync("/api/access/readonly-paths");
        if (!resp.IsSuccessStatusCode) return Array.Empty<string>();
        var doc = await resp.Content.ReadFromJsonAsync<ReadOnlyPathsDto>(JsonOpts);
        return doc?.Paths ?? Array.Empty<string>();
    }

    public async Task<(bool ok, int status, string? error)> CopyArticleAsync(Guid articleId, string targetFolderPath)
    {
        var resp = await http.PostAsync($"/api/articles/{articleId}/copy", Body(new { targetFolderPath }));
        if (resp.IsSuccessStatusCode) return (true, (int)resp.StatusCode, null);
        var err = await ReadErrorAsync(resp);
        return (false, (int)resp.StatusCode, err);
    }

    public async Task<(bool ok, int status, string? error)> CopyFolderAsync(Guid folderId, string targetParentPath)
    {
        var resp = await http.PostAsync($"/api/folders/{folderId}/copy", Body(new { targetParentPath }));
        if (resp.IsSuccessStatusCode) return (true, (int)resp.StatusCode, null);
        var err = await ReadErrorAsync(resp);
        return (false, (int)resp.StatusCode, err);
    }

    // ─── Articles ─────────────────────────────────────────────────────────────

    public async Task<List<ArticleDto>?> ListArticlesAsync(string? treePath = null)
    {
        var url = treePath != null
            ? $"/api/articles?treePath={Uri.EscapeDataString(treePath)}"
            : "/api/articles";
        return await http.GetFromJsonAsync<List<ArticleDto>>(url, JsonOpts);
    }

    public async Task<ArticleDto?> GetArticleAsync(Guid id)
    {
        var resp = await http.GetAsync($"/api/articles/{id}");
        if (!resp.IsSuccessStatusCode) return null;
        return await resp.Content.ReadFromJsonAsync<ArticleDto>(JsonOpts);
    }

    public async Task<ArticleContentDto?> GetArticleContentAsync(Guid id)
    {
        var resp = await http.GetAsync($"/api/articles/{id}/content");
        if (!resp.IsSuccessStatusCode) return null;
        return await resp.Content.ReadFromJsonAsync<ArticleContentDto>(JsonOpts);
    }

    public async Task<ArticleDto?> CreateArticleAsync(
        string title, string treePath, string content)
    {
        var (article, _, _) = await CreateArticleWithErrorAsync(title, treePath, content);
        return article;
    }

    public async Task<(ArticleDto? Article, int Status, string? Error)> CreateArticleWithErrorAsync(
        string title, string treePath, string content, string? passphrase = null, string? hint = null,
        List<Guid>? attachmentIds = null, List<string>? conceptTags = null)
    {
        // passphrase != null → create the article ALREADY protected (body wrapped server-side before
        // the first save, so the plaintext never reaches the event log / sync).
        // attachmentIds: files uploaded (unlinked) while the article was being written.
        var resp = await http.PostAsync("/api/articles",
            Body(new { title, treePath, content, passphrase, hint, attachmentIds, conceptTags }));
        if (!resp.IsSuccessStatusCode)
            return (null, (int)resp.StatusCode, await ReadErrorAsync(resp));
        var dto = await resp.Content.ReadFromJsonAsync<ArticleDto>(JsonOpts);
        return (dto, (int)resp.StatusCode, null);
    }

    // Edit-load helper: returns whether the article is protected and, if this user unlocked it
    // within ProtectedUnlockCache.Ttl (server-side cache), the decrypted body so the editor opens
    // without a re-prompt.
    public async Task<EditContentDto?> GetEditContentAsync(Guid id)
    {
        var resp = await http.GetAsync($"/api/articles/{id}/edit-content");
        if (!resp.IsSuccessStatusCode) return null;
        return await resp.Content.ReadFromJsonAsync<EditContentDto>(JsonOpts);
    }

    /// <summary>
    /// One save of the editor: title, folder, text and tags in one write, based on <paramref name="version"/>. A null
    /// member is not changed. A save based on an old version comes back with what the article is now.
    /// </summary>
    public async Task<(ArticleDto? Article, int Status, string? Error, ArticleConflictDto? Conflict)> SaveArticleAsync(
        Guid id, string? title, string? treePath, string? content, List<string>? conceptTags, string? version)
    {
        using var resp = await PutArticleAsync(id, new { title, treePath, content, conceptTags }, version);
        if (resp.IsSuccessStatusCode)
            return (await resp.Content.ReadFromJsonAsync<ArticleDto>(JsonOpts), (int)resp.StatusCode, null, null);
        if (resp.StatusCode == System.Net.HttpStatusCode.Conflict)
        {
            var body = await resp.Content.ReadFromJsonAsync<JsonNode>(JsonOpts);
            if (body?["code"]?.GetValue<string>() == "VersionMismatch")
                return (null, (int)resp.StatusCode, null, body.Deserialize<ArticleConflictDto>(JsonOpts));
            return (null, (int)resp.StatusCode, body?["error"]?.GetValue<string>(), null);
        }
        return (null, (int)resp.StatusCode, await ReadErrorAsync(resp), null);
    }

    // The JSON proxy passes the API's status and body through, so the browser can tell "passphrase required" (code
    // PassphraseRequired) and a changed article (code VersionMismatch, with its texts) from a validation error.
    public async Task<(int Status, JsonNode? Body)> PutArticleForProxyAsync(Guid id, object payload, string? version)
    {
        using var resp = await PutArticleAsync(id, payload, version);
        try
        {
            return ((int)resp.StatusCode, await resp.Content.ReadFromJsonAsync<JsonNode>(JsonOpts));
        }
        catch (JsonException)
        {
            return ((int)resp.StatusCode, null);
        }
    }

    private Task<HttpResponseMessage> PutArticleAsync(Guid id, object payload, string? version)
    {
        var request = new HttpRequestMessage(HttpMethod.Put, $"/api/articles/{id}") { Content = Body(payload) };
        if (!string.IsNullOrEmpty(version)) request.Headers.TryAddWithoutValidation("If-Match", $"\"{version}\"");
        return http.SendAsync(request);
    }

    // ─── Protected ("second-layer") articles ───────────────────────────────────

    public async Task<(bool ok, int status, string? content, int? expiresInSeconds, int? durationSeconds, string? error)> UnlockArticleAsync(Guid id, string passphrase)
    {
        var resp = await http.PostAsync($"/api/articles/{id}/unlock", Body(new { passphrase }));
        if (resp.IsSuccessStatusCode)
        {
            var dto = await resp.Content.ReadFromJsonAsync<UnlockArticleDto>(JsonOpts);
            return (true, (int)resp.StatusCode, dto?.Content, dto?.UnlockExpiresInSeconds, dto?.UnlockDurationSeconds, null);
        }
        return (false, (int)resp.StatusCode, null, null, null, await ReadErrorAsync(resp));
    }

    // The time ONE unlocked article keeps its password for (15 min .. 8 h). The refusal keeps the node's code ("NotUnlocked" when the article locked meanwhile),
    // so the page can tell "ask for the password again" from a bad number.
    public async Task<(UnlockDurationDto? Result, int Status, string? Error, string? Code)> SetUnlockDurationAsync(Guid id, int seconds)
    {
        var resp = await http.PostAsync($"/api/articles/{id}/unlock-duration", Body(new { seconds }));
        if (resp.IsSuccessStatusCode)
            return (await resp.Content.ReadFromJsonAsync<UnlockDurationDto>(JsonOpts), (int)resp.StatusCode, null, null);
        try
        {
            var err = await resp.Content.ReadFromJsonAsync<JsonNode>(JsonOpts);
            return (null, (int)resp.StatusCode, err?["error"]?.GetValue<string>(), err?["code"]?.GetValue<string>());
        }
        catch { return (null, (int)resp.StatusCode, null, null); }
    }

    public async Task<(bool ok, int status, string? error)> ProtectArticleAsync(Guid id, string passphrase, string? hint)
    {
        var resp = await http.PostAsync($"/api/articles/{id}/protect", Body(new { passphrase, hint }));
        if (resp.IsSuccessStatusCode) return (true, (int)resp.StatusCode, null);
        return (false, (int)resp.StatusCode, await ReadErrorAsync(resp));
    }

    public async Task<(bool ok, int status, string? error)> UnprotectArticleAsync(Guid id, string passphrase)
    {
        var resp = await http.PostAsync($"/api/articles/{id}/unprotect", Body(new { passphrase }));
        if (resp.IsSuccessStatusCode) return (true, (int)resp.StatusCode, null);
        return (false, (int)resp.StatusCode, await ReadErrorAsync(resp));
    }

    public async Task<bool> RelockArticleAsync(Guid id)
    {
        var resp = await http.PostAsync($"/api/articles/{id}/relock", Body(new { }));
        return resp.IsSuccessStatusCode;
    }

    public async Task<(bool ok, int status, string? error)> ChangeArticlePassphraseAsync(Guid id, string oldPassphrase, string newPassphrase, string? hint)
    {
        var resp = await http.PostAsync($"/api/articles/{id}/change-passphrase", Body(new { oldPassphrase, newPassphrase, hint }));
        if (resp.IsSuccessStatusCode) return (true, (int)resp.StatusCode, null);
        return (false, (int)resp.StatusCode, await ReadErrorAsync(resp));
    }

}
