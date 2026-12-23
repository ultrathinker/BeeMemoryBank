using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using BeeMemoryBank.Api.McpTools;
using BeeMemoryBank.Api.Middleware;
using BeeMemoryBank.Core.Interfaces;
using BeeMemoryBank.Core.Models;
using BeeMemoryBank.Core.Services;
using BeeMemoryBank.Infrastructure.AutoUnlock;
using BeeMemoryBank.Infrastructure.OsAutoUnlock;
using BeeMemoryBank.Infrastructure.Secrets;
using BeeMemoryBank.Vault.SharedDoors;
using Dapper;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace BeeMemoryBank.Integration.Tests;

public sealed class SmallSecurityFixesTests : IAsyncLifetime
{
    private const string Password = "SmallFixesPassword123";
    private readonly BmbWebApplicationFactory _factory = new();
    private HttpClient _client = null!;
    private int _adminId;

    public async Task InitializeAsync()
    {
        _client = _factory.CreateClient();
        await _factory.InitializeNodeAsync("SmallFixesNode", Password);
        (await _client.PostAsJsonAsync("/api/session/unlock", new { password = Password })).EnsureSuccessStatusCode();
        using var scope = _factory.Services.CreateScope();
        _adminId = (await scope.ServiceProvider.GetRequiredService<IUserRepository>().GetByUsernameAsync("admin"))!.Id;
        _client.DefaultRequestHeaders.Remove("X-User-Id");
        _client.DefaultRequestHeaders.Add("X-User-Id", _adminId.ToString());
        _client.DefaultRequestHeaders.Remove("X-User-Role");
        _client.DefaultRequestHeaders.Add("X-User-Role", UserRoles.Superadmin);
    }

    public Task DisposeAsync()
    {
        _client.Dispose();
        _factory.Dispose();
        return Task.CompletedTask;
    }

    [Fact]
    public async Task RemoteTokenIssue_WritesAuditEntry_WithoutTheToken()
    {
        RateLimitMiddleware.ResetForTests();
        using var anon = _factory.Server.CreateClient();
        var resp = await anon.PostAsJsonAsync("/api/auth/remote-token", new
        {
            username = "admin",
            password = Password,
            label = "audit-check"
        });
        resp.StatusCode.Should().Be(HttpStatusCode.OK);
        var body = await resp.Content.ReadFromJsonAsync<JsonElement>();
        var token = body.GetProperty("token").GetString()!;

        using var scope = _factory.Services.CreateScope();
        using var conn = scope.ServiceProvider.GetRequiredService<IDbConnectionFactory>().CreateConnection();
        var details = await conn.QueryFirstOrDefaultAsync<string>(
            "SELECT details FROM tbl_audit_log WHERE action = 'remote_token_issued' ORDER BY id DESC LIMIT 1");
        details.Should().NotBeNull("issuing a 90-day read key must be written to the audit log");
        details!.Should().Contain("admin").And.Contain("audit-check").And.NotContain(token);
    }

    [Fact]
    public async Task BeeGetLog_FillsPageWithVisibleEvents_WithoutLeakingHiddenCount()
    {
        using var scope = _factory.Services.CreateScope();
        var folderSvc = scope.ServiceProvider.GetRequiredService<FolderService>();
        var articleSvc = scope.ServiceProvider.GetRequiredService<ArticleService>();
        var userSvc = scope.ServiceProvider.GetRequiredService<UserService>();
        var aclRepo = scope.ServiceProvider.GetRequiredService<IFolderAclRepository>();
        var scopeHolder = scope.ServiceProvider.GetRequiredService<CallerScopeHolder>();

        var pubFolder = await folderSvc.CreateAsync("/PublicLog");
        var secFolder = await folderSvc.CreateAsync("/SecretLog");
        var user = await userSvc.CreateUserAsync("logreader", "Log Reader", "LogReaderPass1", UserRoles.User);
        await aclRepo.AddAsync(new FolderAclEntry { UserId = user.Id, FolderId = secFolder.Id, Effect = AclEffect.Deny });

        // Create 3 visible articles, then 4 hidden articles (so the newest 4 events are hidden).
        var visibleIds = new List<Guid>();
        for (var i = 1; i <= 3; i++)
            visibleIds.Add((await articleSvc.CreateAsync($"Pub {i}", pubFolder.Path, [], $"body {i}")).Id);
        for (var i = 1; i <= 4; i++)
            await articleSvc.CreateAsync($"Sec {i}", secFolder.Path, [], $"secret {i}");

        var tool = new BeeAuditTools(
            scope.ServiceProvider.GetRequiredService<IEventLogRepository>(),
            scope.ServiceProvider.GetRequiredService<IArticleRepository>(),
            scope.ServiceProvider.GetRequiredService<IWhitelistRepository>(),
            scope.ServiceProvider.GetRequiredService<INodeIdentityRepository>(),
            new HttpContextAccessor
            {
                HttpContext = new DefaultHttpContext
                {
                    Items =
                    {
                        ["AuthUserId"] = user.Id,
                        ["AuthUserRole"] = UserRoles.User
                    }
                }
            },
            scopeHolder,
            scope.ServiceProvider.GetRequiredService<McpResponseManager>());

        var previous = scopeHolder.Scope;
        try
        {
            scopeHolder.Scope = new HttpCallerScope(false, [secFolder.Path], []);
            var raw = await tool.GetLog(eventType: "article_create", limit: 3, offset: 0);
            using var doc = JsonDocument.Parse(raw);
            var entries = doc.RootElement.GetProperty("entries");
            entries.GetArrayLength().Should().Be(3, "the page must be filled with visible events rather than shortened by hidden ones");
            entries.EnumerateArray().Select(e => e.GetProperty("articleId").GetGuid()).Should().BeEquivalentTo(visibleIds);

            var page2Raw = await tool.GetLog(eventType: "article_create", limit: 2, offset: 1);
            using var page2Doc = JsonDocument.Parse(page2Raw);
            var page2Entries = page2Doc.RootElement.GetProperty("entries");
            page2Entries.GetArrayLength().Should().Be(2, "offset must skip visible events so it does not leak hidden event counts");
        }
        finally
        {
            scopeHolder.Scope = previous;
        }
    }

    [Fact]
    public async Task MoveArticle_ReportsWidenedAccess_AndClearHistoryRemovesVersionsOnlyWhenRequested()
    {
        using var scope = _factory.Services.CreateScope();
        var folderSvc = scope.ServiceProvider.GetRequiredService<FolderService>();
        var userSvc = scope.ServiceProvider.GetRequiredService<UserService>();
        var aclRepo = scope.ServiceProvider.GetRequiredService<IFolderAclRepository>();
        var articleSvc = scope.ServiceProvider.GetRequiredService<ArticleService>();
        var versionRepo = scope.ServiceProvider.GetRequiredService<IArticleVersionRepository>();

        var closed = await folderSvc.CreateAsync("/ClosedSrc");
        var shared = await folderSvc.CreateAsync("/SharedDst");
        var user = await userSvc.CreateUserAsync("viewer1", "Viewer One", "ViewerPass123", UserRoles.User, accessMode: AccessModes.All);
        await aclRepo.AddAsync(new FolderAclEntry { UserId = user.Id, FolderId = closed.Id, Effect = AclEffect.Deny });

        var article = await articleSvc.CreateAsync("Secret Draft", closed.Path, [], "v1");
        await articleSvc.UpdateAsync(article.Id, plaintext: "v2");
        (await versionRepo.GetByArticleIdAsync(article.Id)).Should().NotBeEmpty();

        // Check move-access as superadmin
        var checkAdmin = await _client.GetAsync($"/api/articles/{article.Id}/move-access?newPath={Uri.EscapeDataString(shared.Path)}");
        checkAdmin.StatusCode.Should().Be(HttpStatusCode.OK);
        var adminJson = await checkAdmin.Content.ReadFromJsonAsync<JsonElement>();
        adminJson.GetProperty("widensAccess").GetBoolean().Should().BeTrue();
        adminJson.GetProperty("hasHistory").GetBoolean().Should().BeTrue();

        // Default move (no clearHistory): history stays
        var moveKeep = await _client.PostAsJsonAsync($"/api/articles/{article.Id}/move", new { newPath = shared.Path });
        moveKeep.StatusCode.Should().Be(HttpStatusCode.OK);
        (await versionRepo.GetByArticleIdAsync(article.Id)).Should().NotBeEmpty("without clearHistory, versions must stay");

        // Move back and move with clearHistory=true: history is cleared
        await articleSvc.MoveAsync(article.Id, closed.Path);
        var moveClear = await _client.PostAsJsonAsync($"/api/articles/{article.Id}/move", new { newPath = shared.Path, clearHistory = true });
        moveClear.StatusCode.Should().Be(HttpStatusCode.OK);
        (await versionRepo.GetByArticleIdAsync(article.Id)).Should().BeEmpty("clearHistory=true must clear previous versions");
    }

    [Fact]
    public async Task WhitelistMutatingRoutes_RefuseSuperadminAgentKeys()
    {
        var peerId = Guid.NewGuid();
        using (var scope = _factory.Services.CreateScope())
        {
            var whitelistRepo = scope.ServiceProvider.GetRequiredService<IWhitelistRepository>();
            await whitelistRepo.CreateAsync(new WhitelistEntry
            {
                NodeId = peerId,
                DisplayName = "Peer One",
                ApiAddress = "https://peer1.example:5300",
                Ed25519PublicKey = new byte[32],
                IsSuperadmin = true,
                Status = "A"
            });
        }

        // Create a real agent owned by the superadmin, then present its bearer key together with X-Internal-Key.
        var created = await _client.PostAsJsonAsync("/api/agents", new { name = "wl-agent", description = "test" });
        created.StatusCode.Should().Be(HttpStatusCode.OK);
        var apiKey = (await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("apiKey").GetString()!;

        using var agentClient = _factory.Server.CreateClient();
        agentClient.DefaultRequestHeaders.Add("X-Internal-Key", BmbWebApplicationFactory.InternalKeyForTests);
        agentClient.DefaultRequestHeaders.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", apiKey);

        foreach (var resp in new[]
        {
            await agentClient.PutAsJsonAsync($"/api/whitelist/{peerId}", new { displayName = "Hacked" }),
            await agentClient.PutAsJsonAsync($"/api/whitelist/{peerId}/auto-accept-restore", new { autoAccept = true }),
            await agentClient.PutAsJsonAsync($"/api/whitelist/{peerId}/auto-accept-dek-rotation", new { autoAccept = true }),
            await agentClient.DeleteAsync($"/api/whitelist/{peerId}")
        })
        {
            resp.StatusCode.Should().Be(HttpStatusCode.Forbidden);
            (await resp.Content.ReadAsStringAsync()).Should().Contain("Agents cannot");
        }
    }

    [Fact]
    public async Task ChangePasswordOnAccountsNode_ExplainsThatSharedServersFollowAutomatically()
    {
        using (var scope = _factory.Services.CreateScope())
        {
            var nodeRepo = scope.ServiceProvider.GetRequiredService<INodeIdentityRepository>();
            var self = (await nodeRepo.GetAsync())!;
            var accountsHome = scope.ServiceProvider.GetRequiredService<AccountsHomeService>();
            await accountsHome.SetAsync(self.NodeId, CancellationToken.None, "admin", "user");

            var whitelistRepo = scope.ServiceProvider.GetRequiredService<IWhitelistRepository>();
            var sharedPeerId = Guid.NewGuid();
            await whitelistRepo.CreateAsync(new WhitelistEntry
            {
                NodeId = sharedPeerId,
                DisplayName = "SharedServer",
                ApiAddress = "https://shared.example:5300",
                Ed25519PublicKey = new byte[32],
                Ownership = OwnershipKinds.Shared,
                Status = "A"
            });
            await whitelistRepo.RecordCapabilitiesAsync(
                sharedPeerId, [BeeMemoryBank.Sync.Metadata.MetadataCapabilities.SharedDoorsV1], "2.12.0", DateTime.UtcNow);
            // A blind copy also defaults to Ownership = Shared, but is never counted as a shared full server.
            await whitelistRepo.CreateAsync(new WhitelistEntry
            {
                NodeId = BlindNodeId.NewId(),
                DisplayName = "BlindBackup",
                ApiAddress = "https://blind.example:5300",
                Ed25519PublicKey = new byte[32],
                Ownership = OwnershipKinds.Shared,
                Status = "A"
            });
        }

        const string newPassword = "SmallFixesNewPassword456";
        var resp = await _client.PostAsJsonAsync("/api/keys/change-password", new
        {
            oldPassword = Password,
            newPassword,
            passwordHint = "new hint for small test"
        });
        resp.StatusCode.Should().Be(HttpStatusCode.OK);
        var body = await resp.Content.ReadFromJsonAsync<JsonElement>();
        var msg = body.GetProperty("message").GetString()!;
        msg.Should().Contain("1 shared server(s) follow automatically",
            "blind copies must not be counted as shared full servers that follow automatically");
        msg.Should().NotContain("2 shared server");
    }

    [Fact]
    public void FormatPasswordChangeMessage_MatchesPublisherPredicate_ForLaggingAndBlindPeers()
    {
        var self = Guid.NewGuid();
        var capable = new WhitelistEntry
        {
            NodeId = Guid.NewGuid(),
            DisplayName = "ModernShared",
            Ownership = OwnershipKinds.Shared,
            LastCapabilities = BeeMemoryBank.Sync.Metadata.MetadataCapabilities.SharedDoorsV1,
            Status = "A"
        };
        var lagging = new WhitelistEntry
        {
            NodeId = Guid.NewGuid(),
            DisplayName = "LegacyShared",
            Ownership = OwnershipKinds.Shared,
            LastCapabilities = null,
            Status = "A"
        };
        var blind = new WhitelistEntry
        {
            NodeId = BlindNodeId.NewId(),
            DisplayName = "BlindCopy",
            Ownership = OwnershipKinds.Shared,
            Status = "A"
        };
        var personal = new WhitelistEntry
        {
            NodeId = Guid.NewGuid(),
            DisplayName = "Laptop",
            Ownership = OwnershipKinds.Personal,
            Status = "A"
        };

        var paused = AccountsHomeService.FormatPasswordChangeMessage([capable, lagging, blind], true, self);
        paused.Should().Contain("paused").And.Contain("LegacyShared").And.Contain("need an update first");
        paused.Should().NotContain("follow automatically");

        var mixed = AccountsHomeService.FormatPasswordChangeMessage([capable, blind, personal], true, self);
        mixed.Should().Contain("1 shared server(s) follow automatically").And.Contain("1 other node(s) still accept the OLD password");

        var blindOnly = AccountsHomeService.FormatPasswordChangeMessage([blind], true, self);
        blindOnly.Should().Be("Master password changed.");

        var nonHome = AccountsHomeService.FormatPasswordChangeMessage([capable, blind], false, self);
        nonHome.Should().Contain("1 other node(s) still accept the OLD password").And.NotContain("follow automatically");

        var cliPaused = AccountsHomeService.FormatPasswordChangeMessage([capable, blind], true, self, includeEvictionNote: false, publisherCanRunNow: false);
        cliPaused.Should().Contain("does not publish").And.Contain("1 shared server(s) still accept the OLD password");
        cliPaused.Should().NotContain("follow automatically");
    }

    [Fact]
    public async Task MoveAccess_RegularUserSeesOnlyBooleans_AndEmptyRoleCausesNoFalsePositive()
    {
        using var scope = _factory.Services.CreateScope();
        var folderSvc = scope.ServiceProvider.GetRequiredService<FolderService>();
        var roleRepo = scope.ServiceProvider.GetRequiredService<IRoleRepository>();
        var roleAclRepo = scope.ServiceProvider.GetRequiredService<IRoleAclRepository>();
        var userSvc = scope.ServiceProvider.GetRequiredService<UserService>();
        var userAclRepo = scope.ServiceProvider.GetRequiredService<IFolderAclRepository>();
        var articleSvc = scope.ServiceProvider.GetRequiredService<ArticleService>();

        var src = await folderSvc.CreateAsync("/RoleSrc");
        var dst = await folderSvc.CreateAsync("/RoleDst");
        var hidden = await folderSvc.CreateAsync("/HiddenForAlice");

        // A closed role with allow on /RoleDst and NO active users must not trigger a false positive.
        await roleRepo.CreateAsync(new Role { Name = "unused-role", DisplayName = "Unused Role", BasePolicy = RoleBasePolicy.Closed, AccessMode = AccessModes.Listed });
        await roleAclRepo.AddAsync(new RoleAclEntry { RoleName = "unused-role", FolderId = dst.Id, Effect = AclEffect.Allow });

        var alice = await userSvc.CreateUserAsync("alice_ma", "Alice Secret Name", "AlicePass123", UserRoles.User, accessMode: AccessModes.All);
        await userAclRepo.AddAsync(new FolderAclEntry { UserId = alice.Id, FolderId = hidden.Id, Effect = AclEffect.Deny });

        var article = await articleSvc.CreateAsync("Note", src.Path, [], "v1");
        await articleSvc.UpdateAsync(article.Id, plaintext: "v2");
        var hiddenArticle = await articleSvc.CreateAsync("HiddenNote", hidden.Path, [], "secret");

        using var aliceClient = _factory.CreateClient();
        aliceClient.DefaultRequestHeaders.Remove("X-User-Id");
        aliceClient.DefaultRequestHeaders.Add("X-User-Id", alice.Id.ToString());
        aliceClient.DefaultRequestHeaders.Remove("X-User-Role");
        aliceClient.DefaultRequestHeaders.Add("X-User-Role", UserRoles.User);

        var okResp = await aliceClient.GetAsync($"/api/articles/{article.Id}/move-access?newPath={Uri.EscapeDataString(dst.Path)}");
        okResp.StatusCode.Should().Be(HttpStatusCode.OK);
        var raw = await okResp.Content.ReadAsStringAsync();
        using var doc = JsonDocument.Parse(raw);
        doc.RootElement.EnumerateObject().Select(p => p.Name).Should().BeEquivalentTo(["widensAccess", "hasHistory"]);
        doc.RootElement.GetProperty("widensAccess").GetBoolean().Should().BeFalse("an unused role grants access to nobody");
        raw.Should().NotContain("Unused Role").And.NotContain("Alice Secret Name").And.NotContain("/HiddenForAlice");

        // Denied source article -> 404 (does not confirm existence).
        (await aliceClient.GetAsync($"/api/articles/{hiddenArticle.Id}/move-access?newPath={Uri.EscapeDataString(dst.Path)}"))
            .StatusCode.Should().Be(HttpStatusCode.NotFound);

        // Denied target folder -> 403.
        (await aliceClient.GetAsync($"/api/articles/{article.Id}/move-access?newPath={Uri.EscapeDataString(hidden.Path)}"))
            .StatusCode.Should().Be(HttpStatusCode.Forbidden);

        // Non-canonical path with '..' -> 400 (must not silently fall back to '/').
        (await aliceClient.GetAsync($"/api/articles/{article.Id}/move-access?newPath={Uri.EscapeDataString("/RoleSrc/../HiddenForAlice")}"))
            .StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task BeeGetLog_KeysetCursor_HandlesLiveInsertAndCapsScanWithoutLeakingHiddenCount()
    {
        using var scope = _factory.Services.CreateScope();
        var folderSvc = scope.ServiceProvider.GetRequiredService<FolderService>();
        var articleSvc = scope.ServiceProvider.GetRequiredService<ArticleService>();
        var userSvc = scope.ServiceProvider.GetRequiredService<UserService>();
        var aclRepo = scope.ServiceProvider.GetRequiredService<IFolderAclRepository>();
        var scopeHolder = scope.ServiceProvider.GetRequiredService<CallerScopeHolder>();
        var db = scope.ServiceProvider.GetRequiredService<IDbConnectionFactory>();

        var pub = await folderSvc.CreateAsync("/CursorPub");
        var sec = await folderSvc.CreateAsync("/CursorSec");
        var user = await userSvc.CreateUserAsync("cursor_user", "Cursor User", "CursorPass123", UserRoles.User);
        var otherUser = await userSvc.CreateUserAsync("cursor_other", "Other User", "OtherPass123", UserRoles.User);
        await aclRepo.AddAsync(new FolderAclEntry { UserId = user.Id, FolderId = sec.Id, Effect = AclEffect.Deny });

        var oldVisible = (await articleSvc.CreateAsync("Old Visible", pub.Path, [], "v1")).Id;
        var midVisible = (await articleSvc.CreateAsync("Mid Visible", pub.Path, [], "v2")).Id;
        var topVisible = (await articleSvc.CreateAsync("Top Visible", pub.Path, [], "v3")).Id;

        // Also create an article with 6 events (1 create + 5 updates) to verify articleId + cursor pagination.
        var multiArticle = await articleSvc.CreateAsync("Multi Events", pub.Path, [], "e0");
        for (var i = 1; i <= 5; i++)
            await articleSvc.UpdateAsync(multiArticle.Id, plaintext: $"e{i}");

        var accessor = scope.ServiceProvider.GetRequiredService<IHttpContextAccessor>();
        var prevHttpContext = accessor.HttpContext;
        void AsUser(int uid)
        {
            accessor.HttpContext = new DefaultHttpContext
            {
                RequestServices = scope.ServiceProvider,
                Items = { [BeeMemoryBank.Api.Helpers.CallerIdentity.ItemKey] = new BeeMemoryBank.Api.Helpers.CallerIdentity(uid, null, null, false) }
            };
            scopeHolder.Scope = new HttpCallerScope(false, [sec.Path], []);
        }

        var tool = new BeeAuditTools(
            scope.ServiceProvider.GetRequiredService<IEventLogRepository>(),
            scope.ServiceProvider.GetRequiredService<IArticleRepository>(),
            scope.ServiceProvider.GetRequiredService<IWhitelistRepository>(),
            scope.ServiceProvider.GetRequiredService<INodeIdentityRepository>(),
            accessor,
            scopeHolder,
            scope.ServiceProvider.GetRequiredService<McpResponseManager>());

        var previous = scopeHolder.Scope;
        try
        {
            AsUser(user.Id);

            // Article with 6 events, limit 2 -> 3 full pages, all 6 events seen exactly once, no sequenceNum.
            var seenMulti = new List<string>();
            string? aCursor = null;
            for (var page = 0; page < 3; page++)
            {
                var rawPage = await tool.GetLog(articleId: multiArticle.Id, limit: 2, cursor: aCursor);
                rawPage.Should().NotContain("sequenceNum");
                using var doc = JsonDocument.Parse(rawPage);
                var arr = doc.RootElement.GetProperty("entries").EnumerateArray().ToList();
                arr.Should().HaveCount(2, $"page {page + 1} of 3 for 6 article events");
                seenMulti.AddRange(arr.Select(e => e.GetProperty("timestamp").GetString() + ":" + e.GetProperty("eventType").GetString()));
                var hasMore = doc.RootElement.GetProperty("hasMore").GetBoolean();
                hasMore.Should().Be(page < 2);
                aCursor = hasMore ? doc.RootElement.GetProperty("nextCursor").GetString() : null;
                if (hasMore)
                    long.TryParse(aCursor, out _).Should().BeFalse("cursor must be opaque, not a numeric sequence");
            }
            seenMulti.Count(x => x.EndsWith(":article_create", StringComparison.Ordinal)).Should().Be(1);
            seenMulti.Count(x => x.EndsWith(":article_update", StringComparison.Ordinal)).Should().Be(5);

            // Same article with eventType=article_update (5 events), limit 2 -> pages of 2, 2, 1.
            var updateCounts = new List<int>();
            string? uCursor = null;
            while (true)
            {
                using var doc = JsonDocument.Parse(await tool.GetLog(articleId: multiArticle.Id, eventType: "article_update", limit: 2, cursor: uCursor));
                updateCounts.Add(doc.RootElement.GetProperty("entries").GetArrayLength());
                if (!doc.RootElement.GetProperty("hasMore").GetBoolean()) break;
                uCursor = doc.RootElement.GetProperty("nextCursor").GetString();
                updateCounts.Count.Should().BeLessThan(5, "must terminate cleanly");
            }
            updateCounts.Should().Equal(2, 2, 1);

            // Page 1 (limit 2) on general log with eventType filter: gets multiArticle + topVisible.
            var p1Raw = await tool.GetLog(eventType: "article_create", limit: 2);
            p1Raw.Should().NotContain("sequenceNum");
            using var p1 = JsonDocument.Parse(p1Raw);
            var p1Ids = p1.RootElement.GetProperty("entries").EnumerateArray().Select(e => e.GetProperty("articleId").GetGuid()).ToList();
            p1Ids.Should().Equal(multiArticle.Id, topVisible);
            p1.RootElement.GetProperty("hasMore").GetBoolean().Should().BeTrue();
            var cursor1 = p1.RootElement.GetProperty("nextCursor").GetString()!;
            long.TryParse(cursor1, out _).Should().BeFalse("cursor must be opaque");

            // Foreign caller, tampered cursor, or changed filter -> uniform refusal.
            AsUser(otherUser.Id);
            (await tool.GetLog(eventType: "article_create", limit: 2, cursor: cursor1)).Should().Contain("Invalid or expired cursor");
            AsUser(user.Id);
            (await tool.GetLog(eventType: "article_update", limit: 2, cursor: cursor1)).Should().Contain("Invalid or expired cursor");
            (await tool.GetLog(articleId: multiArticle.Id, eventType: "article_create", limit: 2, cursor: cursor1)).Should().Contain("Invalid or expired cursor");
            (await tool.GetLog(eventType: "article_create", limit: 2, cursor: cursor1 + "x")).Should().Contain("Invalid or expired cursor");

            // Cursor length must not leak decimal digit count of the underlying row number.
            var respMgr = scope.ServiceProvider.GetRequiredService<McpResponseManager>();
            var lengths = new List<int>();
            foreach (var seq in new[] { 1L, 9L, 10L, 99L, 100L, 999L, 1000L, 99_999L, 1_000_000L, long.MaxValue })
            {
                respMgr.TrySealCursor(seq, "a=|t=|adm=0", out var c).Should().BeTrue();
                lengths.Add(c!.Length);
                var opened = respMgr.TryOpenCursor(c, "a=|t=|adm=0");
                opened.Ok.Should().BeTrue();
                opened.SequenceNum.Should().Be(seq);
            }
            lengths.Distinct().Should().ContainSingle("all sealed cursors must have identical length");

            // A lock race while fetching the DEK returns the locked refusal instead of throwing.
            respMgr.TrySealCursor(42L, "a=|t=|adm=0", () => throw new BeeMemoryBank.Core.Exceptions.SessionLockedException("locked"), out var lockedCursor)
                .Should().BeFalse();
            lockedCursor.Should().BeNull();
            var lockedOpen = respMgr.TryOpenCursor(cursor1, "a=|t=|adm=0", () => throw new BeeMemoryBank.Core.Exceptions.SessionLockedException("locked"));
            lockedOpen.Ok.Should().BeFalse();
            lockedOpen.Error.Should().Contain("Vault is locked");

            // Insert a brand-new visible event BETWEEN page 1 and page 2.
            await articleSvc.CreateAsync("Live Inserted", pub.Path, [], "live");

            // Page 2 using the opaque cursor: gets midVisible + oldVisible with NO duplicate of topVisible!
            using var p2 = JsonDocument.Parse(await tool.GetLog(eventType: "article_create", limit: 2, cursor: cursor1));
            var p2Ids = p2.RootElement.GetProperty("entries").EnumerateArray().Select(e => e.GetProperty("articleId").GetGuid()).ToList();
            p2Ids.Should().Equal(midVisible, oldVisible);
            p2.RootElement.GetProperty("hasMore").GetBoolean().Should().BeFalse();

            // Bulk-insert > MaxScannedRowsPerCall newer hidden events; scan must stop at the cap with hasMore=true + opaque cursor.
            using (var conn = db.CreateConnection())
            {
                var nodeId = (await scope.ServiceProvider.GetRequiredService<INodeIdentityRepository>().GetAsync())!.NodeId.ToString("D");
                var now = DateTime.UtcNow.ToString("O");
                var sql = """
                    INSERT INTO tbl_event (event_id, node_id, lamport_ts, event_type, entity_id, payload, signature, protocol_version, created_at)
                    VALUES (@Id, @NodeId, @Lamport, 'whitelist_update', 'hidden', '{}', X'00', 1, @Now)
                    """;
                using var tx = conn.BeginTransaction();
                for (var i = 0; i < BeeAuditTools.MaxScannedRowsPerCall + 50; i++)
                    await conn.ExecuteAsync(sql, new { Id = Guid.NewGuid().ToString("D"), NodeId = nodeId, Lamport = 10000L + i, Now = now }, tx);
                tx.Commit();
            }

            var cappedRaw = await tool.GetLog(limit: 5);
            cappedRaw.Should().NotContain("sequenceNum");
            using var capped = JsonDocument.Parse(cappedRaw);
            capped.RootElement.GetProperty("entries").GetArrayLength().Should().Be(0);
            capped.RootElement.GetProperty("hasMore").GetBoolean().Should().BeTrue("scan cap reached before end of log");
            var cappedCursor = capped.RootElement.GetProperty("nextCursor").GetString()!;
            long.TryParse(cappedCursor, out _).Should().BeFalse("capped cursor must be opaque");

            // Continuing from the opaque cursor reaches the older visible articles.
            using var resumed = JsonDocument.Parse(await tool.GetLog(limit: 5, cursor: cappedCursor));
            resumed.RootElement.GetProperty("entries").EnumerateArray()
                .Where(e => e.TryGetProperty("articleId", out var idProp) && idProp.ValueKind == JsonValueKind.String)
                .Select(e => e.GetProperty("articleId").GetGuid())
                .Should().Contain(multiArticle.Id);
        }
        finally
        {
            scopeHolder.Scope = previous;
            accessor.HttpContext = prevHttpContext;
        }
    }

    [Fact]
    public async Task RestoreSources_DoNotWriteWorkingFilesToOsTempFolder()
    {
        var root = FindRepoRoot();
        string[] files =
        [
            "server/BeeMemoryBank.Api/Services/Recovery/BlindRestoreClient.cs",
            "server/BeeMemoryBank.Api/Services/Recovery/RecoveryRestoreService.Baseline.cs",
            "server/BeeMemoryBank.Api/Services/BlindPhone/AndroidBackupRestoreSource.cs",
        ];
        foreach (var rel in files)
        {
            var text = await File.ReadAllTextAsync(Path.Combine(root, rel));
            text.Should().NotContain("Path.GetTempPath()", $"{rel} must use SnapshotStaging (owner-only data/tmp swept at start)");
        }
    }

    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !File.Exists(Path.Combine(dir.FullName, "BeeMemoryBank.slnx")))
            dir = dir.Parent;
        return dir?.FullName ?? throw new InvalidOperationException("Could not find repo root");
    }
}

public sealed class OsAutoUnlockPasswordAndAuditTests : IAsyncLifetime
{
    private const string Password = "DesktopAutoUnlockPass123";
    private readonly DesktopStoreFactory _factory = new();
    private HttpClient _admin = null!;

    private sealed class DesktopStoreFactory : BmbWebApplicationFactory
    {
        public InMemoryUserSecretStore Store { get; } = new();

        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            base.ConfigureWebHost(builder);
            builder.ConfigureTestServices(services =>
            {
                services.Replace(ServiceDescriptor.Singleton(typeof(HostRole?), (HostRole?)HostRole.Desktop));
                services.Replace(ServiceDescriptor.Singleton<IUserSecretStore>(Store));
                services.Replace(ServiceDescriptor.Singleton(sp => new OsAutoUnlockService(
                    sp.GetRequiredService<IKeySlotRepository>(), sp.GetRequiredService<SessionService>(), DataPath, Store)));
            });
        }
    }

    public async Task InitializeAsync()
    {
        using var client = _factory.CreateClient();
        await _factory.InitializeNodeAsync("DesktopNode", Password);
        (await client.PostAsJsonAsync("/api/session/unlock", new { password = Password })).EnsureSuccessStatusCode();
        using var scope = _factory.Services.CreateScope();
        var adminId = (await scope.ServiceProvider.GetRequiredService<IUserRepository>().GetByUsernameAsync("admin"))!.Id;
        _admin = _factory.CreateClient();
        _admin.DefaultRequestHeaders.Remove("X-User-Role");
        _admin.DefaultRequestHeaders.Add("X-User-Role", UserRoles.Superadmin);
        _admin.DefaultRequestHeaders.Add("X-User-Id", adminId.ToString());
    }

    public Task DisposeAsync()
    {
        _admin.Dispose();
        ((IDisposable)_factory).Dispose();
        return Task.CompletedTask;
    }

    [Fact]
    public async Task EnableAndDisable_RequirePassword_AndWriteAuditEntries()
    {
        // Missing password -> 401
        (await _admin.PostAsync("/api/keys/auto-unlock/enable", null)).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        // Wrong password -> 401
        (await _admin.PostAsJsonAsync("/api/keys/auto-unlock/enable", new { password = "wrong" })).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        // Right password -> 200
        (await _admin.PostAsJsonAsync("/api/keys/auto-unlock/enable", new { password = Password })).StatusCode.Should().Be(HttpStatusCode.OK);

        // Disable missing / wrong password -> 401
        (await _admin.PostAsync("/api/keys/auto-unlock/disable", null)).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        (await _admin.PostAsJsonAsync("/api/keys/auto-unlock/disable", new { password = "wrong" })).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        // Disable right password -> 200
        (await _admin.PostAsJsonAsync("/api/keys/auto-unlock/disable", new { password = Password })).StatusCode.Should().Be(HttpStatusCode.OK);

        using var scope = _factory.Services.CreateScope();
        using var conn = scope.ServiceProvider.GetRequiredService<IDbConnectionFactory>().CreateConnection();
        var actions = (await conn.QueryAsync<string>("SELECT action FROM tbl_audit_log ORDER BY id")).ToList();
        actions.Should().Contain("os_auto_unlock_enabled").And.Contain("os_auto_unlock_disabled");
    }
}
