using System.Net.Http.Json;
using System.Text.Json;
using System.Text.RegularExpressions;
using BeeMemoryBank.Core.Interfaces;
using BeeMemoryBank.Core.Models;
using BeeMemoryBank.Core.Services;
using Microsoft.Extensions.DependencyInjection;

namespace BeeMemoryBank.Integration.Tests;

/// <summary>
/// Concept-tag graph caches must be keyed by the caller's read scope (not a shared key),
/// and Api source files must go through <c>ScopedMemoryCache</c> instead of raw <c>IMemoryCache</c>.
/// </summary>
public class ConceptTagGraphCacheTests : IAsyncLifetime
{
    private const string AdminPassword = "AdminPassword1";
    private const string UserPassword = "UserPassword1";

    private BmbWebApplicationFactory _factory = null!;
    private HttpClient _adminClient = null!;
    private HttpClient _restrictedClient = null!;
    private HttpClient _otherRestrictedClient = null!;

    public async Task InitializeAsync()
    {
        _factory = new BmbWebApplicationFactory();
        await _factory.InitializeNodeAsync("GraphCacheNode", AdminPassword);

        _adminClient = _factory.CreateClient();
        (await _adminClient.PostAsJsonAsync("/api/session/unlock", new { password = AdminPassword }))
            .EnsureSuccessStatusCode();

        // Give the superadmin an explicit X-User-Id as the Web proxy does.
        int adminId;
        int aliceId;
        int bobId;
        using (var scope = _factory.Services.CreateScope())
        {
            var userService = scope.ServiceProvider.GetRequiredService<UserService>();
            var userRepo = scope.ServiceProvider.GetRequiredService<IUserRepository>();
            var folderRepo = scope.ServiceProvider.GetRequiredService<IFolderRepository>();
            var aclRepo = scope.ServiceProvider.GetRequiredService<IFolderAclRepository>();
            var articleService = scope.ServiceProvider.GetRequiredService<ArticleService>();

            var admin = (await userRepo.GetByUsernameAsync("admin"))!;
            adminId = admin.Id;

            var alice = await userService.CreateUserAsync("alice", "Alice", UserPassword, UserRoles.User);
            aliceId = alice.Id;
            var bob = await userService.CreateUserAsync("bob", "Bob", UserPassword, UserRoles.User);
            bobId = bob.Id;

            await folderRepo.EnsureExistsAsync("/Public", null);
            await folderRepo.EnsureExistsAsync("/Secret", null);
            await folderRepo.EnsureExistsAsync("/Other", null);
            var pubFolder = (await folderRepo.GetByPathAsync("/Public"))!;
            var otherFolder = (await folderRepo.GetByPathAsync("/Other"))!;

            await aclRepo.AddAsync(new FolderAclEntry { UserId = aliceId, FolderId = pubFolder.Id, Effect = AclEffect.Allow, CreatedAt = DateTime.UtcNow });
            await aclRepo.AddAsync(new FolderAclEntry { UserId = bobId, FolderId = otherFolder.Id, Effect = AclEffect.Allow, CreatedAt = DateTime.UtcNow });

            // One tag pair per article so no tag exceeds the 50% hub threshold in either view.
            await articleService.CreateAsync("Pub 1", "/Public", ["pub1", "pub2"], "public body 1");
            await articleService.CreateAsync("Pub 2", "/Public", ["pub3", "pub4"], "public body 2");
            await articleService.CreateAsync("Pub 3", "/Public", ["pub5", "pub6"], "public body 3");

            await articleService.CreateAsync("Sec 1", "/Secret", ["sec1", "sec2"], "secret body 1");
            await articleService.CreateAsync("Sec 2", "/Secret", ["sec3", "sec4"], "secret body 2");
            await articleService.CreateAsync("Sec 3", "/Secret", ["sec5", "sec6"], "secret body 3");

            await articleService.CreateAsync("Other 1", "/Other", ["oth1", "oth2"], "other body 1");
            await articleService.CreateAsync("Other 2", "/Other", ["oth3", "oth4"], "other body 2");
            await articleService.CreateAsync("Other 3", "/Other", ["oth5", "oth6"], "other body 3");
        }

        _adminClient.DefaultRequestHeaders.Remove("X-User-Role");
        _adminClient.DefaultRequestHeaders.Add("X-User-Role", UserRoles.Superadmin);
        _adminClient.DefaultRequestHeaders.Add("X-User-Id", adminId.ToString());

        _restrictedClient = _factory.CreateClient();
        _restrictedClient.DefaultRequestHeaders.Remove("X-User-Role");
        _restrictedClient.DefaultRequestHeaders.Add("X-User-Role", UserRoles.User);
        _restrictedClient.DefaultRequestHeaders.Add("X-User-Id", aliceId.ToString());

        _otherRestrictedClient = _factory.CreateClient();
        _otherRestrictedClient.DefaultRequestHeaders.Remove("X-User-Role");
        _otherRestrictedClient.DefaultRequestHeaders.Add("X-User-Role", UserRoles.User);
        _otherRestrictedClient.DefaultRequestHeaders.Add("X-User-Id", bobId.ToString());
    }

    public Task DisposeAsync()
    {
        _adminClient.Dispose();
        _restrictedClient.Dispose();
        _otherRestrictedClient.Dispose();
        _factory.Dispose();
        return Task.CompletedTask;
    }

    private static async Task<HashSet<string>> GetGraphTagsAsync(HttpClient client)
    {
        var resp = await client.GetAsync("/api/concept-tags/graph");
        resp.EnsureSuccessStatusCode();
        var edges = await resp.Content.ReadFromJsonAsync<JsonElement>();
        var tags = new HashSet<string>(StringComparer.Ordinal);
        foreach (var e in edges.EnumerateArray())
        {
            tags.Add(e.GetProperty("source").GetString()!);
            tags.Add(e.GetProperty("target").GetString()!);
        }
        return tags;
    }

    private static async Task<HashSet<string>> GetHomeGraphTagsAsync(HttpClient client)
    {
        var resp = await client.GetAsync("/api/concept-tags/graph/home");
        resp.EnsureSuccessStatusCode();
        var body = await resp.Content.ReadFromJsonAsync<JsonElement>();
        var tags = new HashSet<string>(StringComparer.Ordinal);
        foreach (var n in body.GetProperty("nodes").EnumerateArray())
            tags.Add(n.GetProperty("name").GetString()!);
        foreach (var e in body.GetProperty("edges").EnumerateArray())
        {
            tags.Add(e.GetProperty("source").GetString()!);
            tags.Add(e.GetProperty("target").GetString()!);
        }
        return tags;
    }

    [Fact]
    public async Task Graph_RestrictedUserAfterSuperadmin_SeesOnlyOwnTags()
    {
        var adminTags = await GetGraphTagsAsync(_adminClient);
        adminTags.Should().Contain(["pub1", "sec1", "oth1"]);

        var aliceTags = await GetGraphTagsAsync(_restrictedClient);
        aliceTags.Should().Contain(["pub1", "pub2", "pub3", "pub4", "pub5", "pub6"]);
        aliceTags.Should().NotContain(t => t.StartsWith("sec", StringComparison.Ordinal));
        aliceTags.Should().NotContain(t => t.StartsWith("oth", StringComparison.Ordinal));

        var bobTags = await GetGraphTagsAsync(_otherRestrictedClient);
        bobTags.Should().Contain(["oth1", "oth2", "oth3", "oth4", "oth5", "oth6"]);
        bobTags.Should().NotContain(t => t.StartsWith("pub", StringComparison.Ordinal));
        bobTags.Should().NotContain(t => t.StartsWith("sec", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Graph_SuperadminAfterRestrictedUser_SeesFullGraph()
    {
        var aliceTags = await GetGraphTagsAsync(_restrictedClient);
        aliceTags.Should().NotContain(t => t.StartsWith("sec", StringComparison.Ordinal));

        var adminTags = await GetGraphTagsAsync(_adminClient);
        adminTags.Should().Contain(["pub1", "sec1", "oth1"]);
    }

    [Fact]
    public async Task HomeGraph_RestrictedUserAfterSuperadmin_SeesOnlyOwnTags()
    {
        var adminTags = await GetHomeGraphTagsAsync(_adminClient);
        adminTags.Should().Contain(["pub1", "sec1", "oth1"]);

        var aliceTags = await GetHomeGraphTagsAsync(_restrictedClient);
        aliceTags.Should().Contain(["pub1", "pub2"]);
        aliceTags.Should().NotContain(t => t.StartsWith("sec", StringComparison.Ordinal));
        aliceTags.Should().NotContain(t => t.StartsWith("oth", StringComparison.Ordinal));

        var bobTags = await GetHomeGraphTagsAsync(_otherRestrictedClient);
        bobTags.Should().Contain(["oth1", "oth2"]);
        bobTags.Should().NotContain(t => t.StartsWith("pub", StringComparison.Ordinal));
        bobTags.Should().NotContain(t => t.StartsWith("sec", StringComparison.Ordinal));
    }

    [Fact]
    public async Task HomeGraph_SuperadminAfterRestrictedUser_SeesFullGraph()
    {
        var aliceTags = await GetHomeGraphTagsAsync(_restrictedClient);
        aliceTags.Should().NotContain(t => t.StartsWith("sec", StringComparison.Ordinal));

        var adminTags = await GetHomeGraphTagsAsync(_adminClient);
        adminTags.Should().Contain(["pub1", "sec1", "oth1"]);
    }

    [Fact]
    public void ApiSources_MustNotUseIMemoryCacheDirectlyOutsideAllowlist()
    {
        var repoRoot = DiSnapshot.RepoRoot();
        var apiRoot = Path.Combine(repoRoot, "server", "BeeMemoryBank.Api");

        // Explicit allowlist: files permitted to reference IMemoryCache directly, with reason.
        var allowedFiles = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["Services/ScopedMemoryCache.cs"] = "The scope-keyed wrapper over IMemoryCache itself."
        };
        // Narrow line-level allowlist for files that only register IMemoryCache.
        var allowedLines = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase)
        {
            ["Startup/ApiServices.cs"] = new(StringComparer.Ordinal)
            {
                "builder.Services.AddMemoryCache();"
            }
        };
        var matchedAllowedLines = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        var directUse = new Regex(@"\bIMemoryCache\b|\bAddMemoryCache\b|\bMemoryCache\b", RegexOptions.Compiled);
        var offenders = new List<string>();

        foreach (var file in Directory.EnumerateFiles(apiRoot, "*.cs", SearchOption.AllDirectories))
        {
            var relative = Path.GetRelativePath(apiRoot, file).Replace('\\', '/');
            if (relative.StartsWith("bin/", StringComparison.OrdinalIgnoreCase) ||
                relative.StartsWith("obj/", StringComparison.OrdinalIgnoreCase))
                continue;

            if (allowedFiles.ContainsKey(relative))
                continue;

            var lines = File.ReadAllLines(file);
            allowedLines.TryGetValue(relative, out var fileAllowedLines);

            for (var i = 0; i < lines.Length; i++)
            {
                var line = lines[i];
                // Ignore references to our own wrapper class name (ScopedMemoryCache).
                var scrubbed = line.Replace("ScopedMemoryCache", "", StringComparison.Ordinal);
                if (!directUse.IsMatch(scrubbed))
                    continue;

                var trimmed = line.Trim();
                if (fileAllowedLines is not null && fileAllowedLines.Contains(trimmed))
                {
                    matchedAllowedLines.Add($"{relative}|{trimmed}");
                    continue;
                }

                offenders.Add($"{relative}:{i + 1}: {trimmed}");
            }
        }

        offenders.Should().BeEmpty(
            "caller-dependent caches in BeeMemoryBank.Api must use ScopedMemoryCache so ReadScopeFingerprint is always part of the key; " +
            "only explicitly justified files or lines may touch IMemoryCache directly");

        var staleLines = allowedLines
            .SelectMany(kv => kv.Value.Select(line => $"{kv.Key}|{line}"))
            .Except(matchedAllowedLines, StringComparer.OrdinalIgnoreCase)
            .ToList();
        staleLines.Should().BeEmpty("remove allowlisted lines that no longer appear in the source");
    }
}
