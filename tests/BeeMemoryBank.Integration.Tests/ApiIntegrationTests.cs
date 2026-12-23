using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using BeeMemoryBank.Api.Models;
using BeeMemoryBank.Core.Interfaces;
using BeeMemoryBank.Core.Models;
using Microsoft.Extensions.DependencyInjection;

namespace BeeMemoryBank.Integration.Tests;

public class ApiIntegrationTests : IAsyncLifetime
{
    private readonly BmbWebApplicationFactory _factory = new();
    private HttpClient _client = null!;
    private const string Password = "integrationPassword";

    public async Task InitializeAsync()
    {
        _client = _factory.CreateClient();
        await _factory.InitializeNodeAsync(password: Password);
    }

    public Task DisposeAsync()
    {
        _client.Dispose();
        _factory.Dispose();
        return Task.CompletedTask;
    }

    // ───────────────────── /health ─────────────────────

    [Fact]
    public async Task Health_ReturnsOk()
    {
        var resp = await _client.GetAsync("/health");
        resp.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    // ───────────────────── Session ─────────────────────

    [Fact]
    public async Task Session_Status_InitiallyLocked()
    {
        var resp = await _client.GetAsync("/api/session/status");
        resp.EnsureSuccessStatusCode();
        var body = await resp.Content.ReadFromJsonAsync<JsonElement>();
        body.GetProperty("isUnlocked").GetBoolean().Should().BeFalse();
    }

    [Fact]
    public async Task Session_Unlock_WrongPassword_Returns401()
    {
        var resp = await _client.PostAsJsonAsync("/api/session/unlock", new { password = "wrong" });
        resp.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    // ───────────────────── Full cycle ─────────────────────

    [Fact]
    public async Task FullCycle_Init_Unlock_Create_List_GetContent_Update_Delete()
    {
        // Unlock
        var unlock = await _client.PostAsJsonAsync("/api/session/unlock", new { password = Password });
        unlock.EnsureSuccessStatusCode();

        // Create
        var create = await _client.PostAsJsonAsync("/api/articles", new
        {
            title = "Integration Test",
            treePath = "/Tests",
            conceptTags = new[] { "test", "integration" },
            content = "Content for integration test"
        });
        create.StatusCode.Should().Be(HttpStatusCode.Created);
        var article = await create.Content.ReadFromJsonAsync<ArticleResponse>();
        article.Should().NotBeNull();
        article!.Title.Should().Be("Integration Test");
        article.ConceptTags.Should().Contain("test");

        // List
        var list = await _client.GetAsync("/api/articles");
        list.EnsureSuccessStatusCode();
        var articles = await list.Content.ReadFromJsonAsync<List<ArticleResponse>>();
        articles.Should().ContainSingle(a => a.Id == article.Id);

        // Get metadata
        var meta = await _client.GetAsync($"/api/articles/{article.Id}");
        meta.EnsureSuccessStatusCode();

        // Get content
        var content = await _client.GetAsync($"/api/articles/{article.Id}/content");
        content.EnsureSuccessStatusCode();
        var contentBody = await content.Content.ReadFromJsonAsync<ArticleContentResponse>();
        contentBody!.Content.Should().Be("Content for integration test");

        // Update
        var update = await _client.PutAsJsonAsync($"/api/articles/{article.Id}", new
        {
            title = "Updated Title",
            content = "New Content"
        });
        update.EnsureSuccessStatusCode();
        var updated = await update.Content.ReadFromJsonAsync<ArticleResponse>();
        updated!.Title.Should().Be("Updated Title");

        // Verify updated content
        var newContent = await _client.GetAsync($"/api/articles/{article.Id}/content");
        var newContentBody = await newContent.Content.ReadFromJsonAsync<ArticleContentResponse>();
        newContentBody!.Content.Should().Be("New Content");

        // Delete
        var delete = await _client.DeleteAsync($"/api/articles/{article.Id}");
        delete.StatusCode.Should().Be(HttpStatusCode.NoContent);

        // Verify deleted
        var afterDelete = await _client.GetAsync($"/api/articles/{article.Id}");
        afterDelete.StatusCode.Should().Be(HttpStatusCode.NotFound);

        // Lock
        await LockSessionAsync();
    }

    // Update used to accept a whitespace-only title (`{"title":"   "}` → 200, spaces saved) while
    // create always rejected blank ones. UpdateAsync now throws the same ArgumentException create
    // does, mapped to 400 — and the stored title stays untouched.
    [Fact]
    public async Task Update_WhitespaceOnlyTitle_Returns400_AndKeepsCurrentTitle()
    {
        (await _client.PostAsJsonAsync("/api/session/unlock", new { password = Password })).EnsureSuccessStatusCode();

        var create = await _client.PostAsJsonAsync("/api/articles", new
        {
            title = "Real Title",
            treePath = "/Tests",
            content = "Body"
        });
        create.StatusCode.Should().Be(HttpStatusCode.Created);
        var article = await create.Content.ReadFromJsonAsync<ArticleResponse>();

        var update = await _client.PutAsJsonAsync($"/api/articles/{article!.Id}", new { title = "   " });
        update.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        var error = await update.Content.ReadFromJsonAsync<JsonElement>();
        error.GetProperty("error").GetString().Should().Be("Title cannot be empty.");

        var after = await _client.GetAsync($"/api/articles/{article.Id}");
        after.EnsureSuccessStatusCode();
        var meta = await after.Content.ReadFromJsonAsync<ArticleResponse>();
        meta!.Title.Should().Be("Real Title");

        await LockSessionAsync();
    }

    // Exercises the actual HTTP multipart binding for POST /api/media, not just the service layer:
    // articleId and attachment are plain (unattributed) string/bool parameters on a handler that
    // also takes an IFormFile. Minimal APIs bind un-attributed simple parameters from the query
    // string by default even when a sibling IFormFile is present - they need an explicit
    // [FromForm] to read them from the multipart body the way the client actually sends them.
    // A service-level test bypasses ASP.NET's model binding entirely and can't catch this class of
    // bug; this one goes through the real endpoint.
    [Fact]
    public async Task UploadMedia_MultipartFormFields_BindAndLinkToArticle()
    {
        var unlock = await _client.PostAsJsonAsync("/api/session/unlock", new { password = Password });
        unlock.EnsureSuccessStatusCode();

        var create = await _client.PostAsJsonAsync("/api/articles", new
        {
            title = "Article With Attachment",
            treePath = "/Tests",
            content = "Body text"
        });
        create.StatusCode.Should().Be(HttpStatusCode.Created);
        var article = await create.Content.ReadFromJsonAsync<ArticleResponse>();

        using var form = new MultipartFormDataContent();
        var fileContent = new ByteArrayContent(System.Text.Encoding.UTF8.GetBytes("hello attachment"));
        fileContent.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("text/plain");
        form.Add(fileContent, "file", "notes.txt");
        form.Add(new StringContent(article!.Id.ToString()), "articleId");
        form.Add(new StringContent("true"), "attachment");

        var upload = await _client.PostAsync("/api/media", form);
        upload.StatusCode.Should().Be(HttpStatusCode.Created);
        var uploaded = await upload.Content.ReadFromJsonAsync<JsonElement>();
        uploaded.GetProperty("kind").GetString().Should().Be("attachment");

        var media = await _client.GetAsync($"/api/articles/{article.Id}/media");
        media.EnsureSuccessStatusCode();
        var mediaList = await media.Content.ReadFromJsonAsync<JsonElement>();
        mediaList.GetArrayLength().Should().Be(1);
        mediaList[0].GetProperty("id").GetString().Should().Be(uploaded.GetProperty("id").GetString());
        mediaList[0].GetProperty("fileName").GetString().Should().Be("notes.txt");

        await LockSessionAsync();
    }

    private Task<Guid> UploadUnlinkedAttachmentAsync(string fileName) => UploadUnlinkedAsync(_client, fileName);

    private static async Task<Guid> UploadUnlinkedAsync(HttpClient client, string fileName, bool attachment = true)
    {
        using var form = new MultipartFormDataContent();
        ByteArrayContent fileContent;
        if (attachment)
        {
            fileContent = new ByteArrayContent(System.Text.Encoding.UTF8.GetBytes("content of " + fileName));
            fileContent.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("text/plain");
        }
        else
        {
            // 1x1 PNG, so the inline-image path (which decodes and re-encodes) accepts it.
            fileContent = new ByteArrayContent(Convert.FromBase64String(
                "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mNkYPhfDwAChwGA60e6kgAAAABJRU5ErkJggg=="));
            fileContent.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("image/png");
        }
        form.Add(fileContent, "file", fileName);
        if (attachment) form.Add(new StringContent("true"), "attachment");
        var upload = await client.PostAsync("/api/media", form);
        upload.StatusCode.Should().Be(HttpStatusCode.Created);
        var uploaded = await upload.Content.ReadFromJsonAsync<JsonElement>();
        return Guid.Parse(uploaded.GetProperty("id").GetString()!);
    }

    // The "new article" page uploads files before the article exists (no articleId), then passes
    // their ids on create. Attachments are never referenced in the body, so without explicit
    // linking they'd stay orphans and be swept by the media GC.
    [Fact]
    public async Task CreateArticle_WithPreUploadedAttachments_LinksThem()
    {
        (await _client.PostAsJsonAsync("/api/session/unlock", new { password = Password })).EnsureSuccessStatusCode();

        var first = await UploadUnlinkedAttachmentAsync("a.txt");
        var second = await UploadUnlinkedAttachmentAsync("b.txt");

        // An attachment that already belongs to another article must not be moved.
        var taken = await UploadUnlinkedAttachmentAsync("taken.txt");
        var linkOther = await (await _client.PostAsJsonAsync("/api/articles", new
        {
            title = "Other Owner", treePath = "/Tests", content = "x", attachmentIds = new[] { taken }
        })).Content.ReadFromJsonAsync<ArticleResponse>();

        var create = await _client.PostAsJsonAsync("/api/articles", new
        {
            title = "Created With Files",
            treePath = "/Tests",
            content = "Body without any media reference",
            attachmentIds = new[] { first, second, taken }
        });
        create.StatusCode.Should().Be(HttpStatusCode.Created);
        var article = await create.Content.ReadFromJsonAsync<ArticleResponse>();

        var list = await (await _client.GetAsync($"/api/articles/{article!.Id}/media"))
            .Content.ReadFromJsonAsync<JsonElement>();
        list.EnumerateArray().Select(m => m.GetProperty("fileName").GetString())
            .Should().BeEquivalentTo(["a.txt", "b.txt"]);
        list.EnumerateArray().Should().OnlyContain(m => m.GetProperty("kind").GetString() == "attachment");

        var stillThere = await (await _client.GetAsync($"/api/articles/{linkOther!.Id}/media"))
            .Content.ReadFromJsonAsync<JsonElement>();
        stillThere.EnumerateArray().Select(m => m.GetProperty("fileName").GetString())
            .Should().BeEquivalentTo(["taken.txt"]);

        await LockSessionAsync();
    }

    // A plain (non-superadmin) user client, as the Web proxy would send it.
    private async Task<HttpClient> RegularUserClientAsync(string username)
    {
        var resp = await _client.PostAsJsonAsync("/api/users", new
        {
            passwordHint = "A test hint",
            username, password = "UserPass123", displayName = username, role = "user", accessMode = "all"
        });
        resp.EnsureSuccessStatusCode();
        var id = (await resp.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetInt32();
        var client = _factory.CreateClient();
        client.DefaultRequestHeaders.Remove("X-User-Role");
        client.DefaultRequestHeaders.Add("X-User-Role", "user");
        client.DefaultRequestHeaders.Add("X-User-Id", id.ToString());
        return client;
    }

    private static async Task<List<string?>> AttachmentNamesAsync(HttpClient client, Guid articleId)
    {
        var list = await (await client.GetAsync($"/api/articles/{articleId}/media"))
            .Content.ReadFromJsonAsync<JsonElement>();
        return list.EnumerateArray().Select(m => m.GetProperty("fileName").GetString()).ToList();
    }

    // A review found: attachmentIds used to link ANY unlinked row by id, so an id learned from
    // someone else would pull their file into an article the caller can read.
    [Fact]
    public async Task CreateArticle_CannotLinkAnotherUsersUnlinkedUpload()
    {
        (await _client.PostAsJsonAsync("/api/session/unlock", new { password = Password })).EnsureSuccessStatusCode();
        using var alice = await RegularUserClientAsync("alice");
        using var mallory = await RegularUserClientAsync("mallory");

        var alicesFile = await UploadUnlinkedAsync(alice, "alice-private.txt");

        var stolen = await (await mallory.PostAsJsonAsync("/api/articles", new
        {
            title = "Mallory", treePath = "/Tests", content = "x", attachmentIds = new[] { alicesFile }
        })).Content.ReadFromJsonAsync<ArticleResponse>();
        (await AttachmentNamesAsync(_client, stolen!.Id)).Should().BeEmpty("the file was uploaded by alice, not mallory");
        (await mallory.GetAsync($"/api/media/{alicesFile}")).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await mallory.DeleteAsync($"/api/media/{alicesFile}")).StatusCode.Should().Be(HttpStatusCode.NotFound);

        // Alice can still use her own upload.
        var hers = await (await alice.PostAsJsonAsync("/api/articles", new
        {
            title = "Alice", treePath = "/Tests", content = "x", attachmentIds = new[] { alicesFile }
        })).Content.ReadFromJsonAsync<ArticleResponse>();
        (await AttachmentNamesAsync(alice, hers!.Id)).Should().BeEquivalentTo(["alice-private.txt"]);

        await LockSessionAsync();
    }

    // Same takeover through the other door: a Markdown reference in the body links unlinked media
    // too.
    [Fact]
    public async Task ArticleBody_CannotLinkAnotherUsersUnlinkedImage()
    {
        (await _client.PostAsJsonAsync("/api/session/unlock", new { password = Password })).EnsureSuccessStatusCode();
        using var alice = await RegularUserClientAsync("alice-img");
        using var mallory = await RegularUserClientAsync("mallory-img");

        var alicesImage = await UploadUnlinkedAsync(alice, "alice.png", attachment: false);
        var body = $"![stolen](/api/media/{alicesImage})";

        var mine = await (await mallory.PostAsJsonAsync("/api/articles", new
        {
            title = "Mallory body", treePath = "/Tests", content = body
        })).Content.ReadFromJsonAsync<ArticleResponse>();
        var list = await (await _client.GetAsync($"/api/articles/{mine!.Id}/media")).Content.ReadFromJsonAsync<JsonElement>();
        list.GetArrayLength().Should().Be(0, "the image was uploaded by alice, not mallory");
        (await mallory.GetAsync($"/api/media/{alicesImage}")).StatusCode.Should().Be(HttpStatusCode.NotFound);

        // The uploader's own reference still links as before.
        var hers = await (await alice.PostAsJsonAsync("/api/articles", new
        {
            title = "Alice body", treePath = "/Tests", content = body
        })).Content.ReadFromJsonAsync<ArticleResponse>();
        var herList = await (await alice.GetAsync($"/api/articles/{hers!.Id}/media")).Content.ReadFromJsonAsync<JsonElement>();
        herList.GetArrayLength().Should().Be(1);
        (await alice.GetAsync($"/api/media/{alicesImage}")).StatusCode.Should().Be(HttpStatusCode.OK);

        await LockSessionAsync();
    }

    // The ACL hides unlinked rows from a non-superadmin, so before the uploader check a regular
    // user could neither preview nor remove a file they had just added to a not-yet-saved article.
    [Fact]
    public async Task RegularUser_CanReadAndDeleteTheirOwnUnlinkedUpload()
    {
        (await _client.PostAsJsonAsync("/api/session/unlock", new { password = Password })).EnsureSuccessStatusCode();
        using var bob = await RegularUserClientAsync("bob");

        var file = await UploadUnlinkedAsync(bob, "draft-notes.txt");
        var get = await bob.GetAsync($"/api/media/{file}");
        get.StatusCode.Should().Be(HttpStatusCode.OK);
        (await get.Content.ReadAsStringAsync()).Should().Be("content of draft-notes.txt");

        (await bob.DeleteAsync($"/api/media/{file}")).StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await bob.GetAsync($"/api/media/{file}")).StatusCode.Should().Be(HttpStatusCode.NotFound);

        await LockSessionAsync();
    }

    // attachmentIds is for attachments only; an unlinked inline image passed there must not
    // become an invisible media row on the article (attachment lists show kind=attachment only).
    [Fact]
    public async Task CreateArticle_AttachmentIds_IgnoresInlineImages()
    {
        (await _client.PostAsJsonAsync("/api/session/unlock", new { password = Password })).EnsureSuccessStatusCode();
        var image = await UploadUnlinkedAsync(_client, "pic.png", attachment: false);
        var file = await UploadUnlinkedAttachmentAsync("doc.txt");

        var article = await (await _client.PostAsJsonAsync("/api/articles", new
        {
            title = "Kinds", treePath = "/Tests", content = "no image reference", attachmentIds = new[] { image, file }
        })).Content.ReadFromJsonAsync<ArticleResponse>();

        (await AttachmentNamesAsync(_client, article!.Id)).Should().BeEquivalentTo(["doc.txt"]);

        await LockSessionAsync();
    }

    [Fact]
    public async Task CreateProtectedArticle_WithAttachments_IsRejected()
    {
        (await _client.PostAsJsonAsync("/api/session/unlock", new { password = Password })).EnsureSuccessStatusCode();
        var file = await UploadUnlinkedAttachmentAsync("secret.txt");

        var create = await _client.PostAsJsonAsync("/api/articles", new
        {
            title = "Protected With Files",
            treePath = "/Tests",
            content = "secret body",
            passphrase = "correct-horse",
            attachmentIds = new[] { file }
        });
        create.StatusCode.Should().Be(HttpStatusCode.BadRequest);

        await LockSessionAsync();
    }

    [Fact]
    public async Task GetContent_WhenLocked_Returns403()
    {
        // Unlock, create article, lock, then try to get content
        await _client.PostAsJsonAsync("/api/session/unlock", new { password = Password });

        var create = await _client.PostAsJsonAsync("/api/articles", new
        {
            title = "Secret Article",
            treePath = "/Secret",
            content = "Secret Text"
        });
        var article = await create.Content.ReadFromJsonAsync<ArticleResponse>();

        await LockSessionAsync();

        var content = await _client.GetAsync($"/api/articles/{article!.Id}/content");
        content.StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    private async Task LockSessionAsync()
    {
        using var req = new HttpRequestMessage(HttpMethod.Post, "/api/session/lock");
        req.Headers.Add("X-User-Role", "superadmin");
        var resp = await _client.SendAsync(req);
        resp.EnsureSuccessStatusCode();
    }

    [Fact]
    public async Task CreateArticle_WhenLocked_Returns403()
    {
        // Ensure locked
        await LockSessionAsync();

        var create = await _client.PostAsJsonAsync("/api/articles", new
        {
            title = "X",
            treePath = "/",
            content = "y"
        });
        create.StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task ChangePassword_ThenUnlockWithNewPassword()
    {
        await _client.PostAsJsonAsync("/api/session/unlock", new { password = Password });

        var change = await _client.PostAsJsonAsync("/api/keys/change-password", new
        {
            oldPassword = Password,
            newPassword = "newPassword123",
            passwordHint = "the sign-in note"
        });
        change.EnsureSuccessStatusCode();

        // Lock
        await LockSessionAsync();

        // Old password fails
        var oldUnlock = await _client.PostAsJsonAsync("/api/session/unlock", new { password = Password });
        oldUnlock.StatusCode.Should().Be(HttpStatusCode.Unauthorized);

        // New password works
        var newUnlock = await _client.PostAsJsonAsync("/api/session/unlock", new { password = "newPassword123", passwordHint = "A test hint" });
        newUnlock.EnsureSuccessStatusCode();
    }

    [Fact]
    public async Task Search_ByTitle_FindsArticle()
    {
        await _client.PostAsJsonAsync("/api/session/unlock", new { password = Password });

        await _client.PostAsJsonAsync("/api/articles", new
        {
            title = "Unique_Title_Search_Test",
            treePath = "/",
            content = "content"
        });

        await LockSessionAsync();

        var search = await _client.GetAsync("/api/search?q=Unique_Title_Search");
        search.EnsureSuccessStatusCode();
        var results = await search.Content.ReadFromJsonAsync<SearchResponse>();
        results.Articles.Should().ContainSingle(a => a.Title.Contains("Unique_Title_Search_Test"));
    }

    [Fact]
    public async Task Search_Paginates_ArticlesAcrossPages_WithTotalAndHasMore()
    {
        await _client.PostAsJsonAsync("/api/session/unlock", new { password = Password });

        const int count = 25;
        for (int i = 0; i < count; i++)
        {
            var create = await _client.PostAsJsonAsync("/api/articles", new
            {
                title = $"Zpagx_{i:D2}_pagination_item",
                treePath = "/",
                content = "x"
            });
            create.EnsureSuccessStatusCode();
        }

        // Metadata (title) search — matches all 25 by the shared "Zpagx" token.
        var p1 = await GetSearchPageAsync("Zpagx", page: 1, pageSize: 10);
        p1.Page.Should().Be(1);
        p1.PageSize.Should().Be(10);
        p1.Total.Should().Be(count);
        p1.Articles.Should().HaveCount(10);
        p1.HasMore.Should().BeTrue();

        var p2 = await GetSearchPageAsync("Zpagx", page: 2, pageSize: 10);
        p2.Articles.Should().HaveCount(10);
        p2.HasMore.Should().BeTrue();
        p2.Folders.Should().BeEmpty("folders accompany the first page only");

        var p3 = await GetSearchPageAsync("Zpagx", page: 3, pageSize: 10);
        p3.Articles.Should().HaveCount(5);
        p3.HasMore.Should().BeFalse("page 3 is the last: 25 = 10 + 10 + 5");

        // No overlap across pages: every one of the 25 appears exactly once.
        var allIds = p1.Articles.Concat(p2.Articles).Concat(p3.Articles).Select(a => a.Id).ToList();
        allIds.Should().OnlyHaveUniqueItems();
        allIds.Should().HaveCount(count);

        // pageSize is clamped to [1,100]; page floors to 1.
        var clamped = await GetSearchPageAsync("Zpagx", page: 0, pageSize: 999);
        clamped.Page.Should().Be(1);
        clamped.PageSize.Should().Be(100);
    }

    [Fact]
    public async Task FoldersSearch_OverMaxQueryLength_ReturnsBadRequest()
    {
        var tooLong = new string('a', BeeMemoryBank.Core.Services.SearchService.MaxQueryLength + 1);
        var resp = await _client.GetAsync($"/api/folders/search?q={tooLong}");

        resp.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    private async Task<SearchResponse> GetSearchPageAsync(string q, int page, int pageSize)
    {
        var resp = await _client.GetAsync($"/api/search?q={q}&page={page}&pageSize={pageSize}");
        resp.EnsureSuccessStatusCode();
        return (await resp.Content.ReadFromJsonAsync<SearchResponse>())!;
    }

    [Fact]
    public async Task Whitelist_BackfillRevokes_HealsOrphanedRevoke_AndIsIdempotent()
    {
        await _client.PostAsJsonAsync("/api/session/unlock", new { password = Password });

        // Reproduce the pre-migration-021 legacy state: a revoked whitelist row (status='R',
        // version 0) that never got a matching whitelist_revoke event — exactly what the old
        // JoinEndpoints bug left behind, and what a stale whitelist_add could resurrect.
        var ghostId = Guid.NewGuid();
        using (var scope = _factory.Services.CreateScope())
        {
            var repo = scope.ServiceProvider.GetRequiredService<IWhitelistRepository>();
            await repo.CreateAsync(new WhitelistEntry
            {
                NodeId = ghostId,
                DisplayName = "GhostNode",
                Ed25519PublicKey = new byte[32],
                Status = "R",
                CreatedAt = DateTime.UtcNow,
                UpdatedAt = DateTime.UtcNow,
                DeletedAt = DateTime.UtcNow,
                LamportTs = 0,
                SourceNodeId = null,
            });
        }

        // First run emits the missing signed revoke event and stamps the row version.
        var first = await _client.PostAsync("/api/whitelist/backfill-revokes", null);
        first.EnsureSuccessStatusCode();
        var firstBody = await first.Content.ReadFromJsonAsync<JsonElement>();
        firstBody.GetProperty("healed").GetInt32().Should().Be(1);

        // Idempotent: the revoke event now exists, so a second run heals nothing.
        var second = await _client.PostAsync("/api/whitelist/backfill-revokes", null);
        second.EnsureSuccessStatusCode();
        var secondBody = await second.Content.ReadFromJsonAsync<JsonElement>();
        secondBody.GetProperty("healed").GetInt32().Should().Be(0);
    }

    [Fact]
    public async Task Whitelist_BackfillRevokes_RequiresUnlockedSession()
    {
        // Locked: the revoke events are signed with the node identity key, so this must refuse.
        var resp = await _client.PostAsync("/api/whitelist/backfill-revokes", null);
        resp.StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task Whitelist_BackfillRevokes_NeverEmitsRevokeForTheSelfNode()
    {
        await _client.PostAsJsonAsync("/api/session/unlock", new { password = Password });

        // A revoked whitelist row for THIS node's own id (a historical artifact) must never be
        // healed: emitting a whitelist_revoke for ourselves would tell every peer to stop trusting
        // our events — network-wide sync death. The backfill's self-node guard must exclude it.
        Guid selfId;
        using (var scope = _factory.Services.CreateScope())
        {
            var nodeRepo = scope.ServiceProvider.GetRequiredService<INodeIdentityRepository>();
            selfId = (await nodeRepo.GetAsync())!.NodeId;
            var repo = scope.ServiceProvider.GetRequiredService<IWhitelistRepository>();
            await repo.CreateAsync(new WhitelistEntry
            {
                NodeId = selfId,
                DisplayName = "SelfArtifact",
                Ed25519PublicKey = new byte[32],
                Status = "R",
                CreatedAt = DateTime.UtcNow,
                UpdatedAt = DateTime.UtcNow,
                DeletedAt = DateTime.UtcNow,
                LamportTs = 0,
                SourceNodeId = null,
            });
        }

        var resp = await _client.PostAsync("/api/whitelist/backfill-revokes", null);
        resp.EnsureSuccessStatusCode();
        var body = await resp.Content.ReadFromJsonAsync<JsonElement>();
        body.GetProperty("healed").GetInt32().Should().Be(0,
            "the self-node revoked row must be excluded — never emit a self-revoke");
    }

    [Fact]
    public async Task Tree_ReturnsKnownPaths()
    {
        await _client.PostAsJsonAsync("/api/session/unlock", new { password = Password });

        await _client.PostAsJsonAsync("/api/articles", new
        {
            title = "Tree test article",
            treePath = "/Work/Dev",
            content = "x"
        });

        var tree = await _client.GetAsync("/api/tree");
        tree.EnsureSuccessStatusCode();
        var treeBody = await tree.Content.ReadAsStringAsync();
        treeBody.Should().Contain("/Work/Dev");
    }
}
