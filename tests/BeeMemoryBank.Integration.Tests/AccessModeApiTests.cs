using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using BeeMemoryBank.Core.Interfaces;
using BeeMemoryBank.Core.Services;
using Dapper;
using Microsoft.Extensions.DependencyInjection;

namespace BeeMemoryBank.Integration.Tests;

/// <summary>The access mode over HTTP: what a new account sees, the explicit choice, the rules dialog and the audit.</summary>
public class AccessModeApiTests : IAsyncLifetime
{
    private readonly BmbWebApplicationFactory _factory = new();
    private HttpClient _client = null!;
    private const string AdminPassword = "AdminPass123";

    public async Task InitializeAsync()
    {
        _client = _factory.CreateClient();
        await _factory.InitializeNodeAsync(password: AdminPassword);
        (await _client.PostAsJsonAsync("/api/session/unlock", new { password = AdminPassword })).EnsureSuccessStatusCode();
    }

    public Task DisposeAsync()
    {
        _client.Dispose();
        ((IDisposable)_factory).Dispose();
        return Task.CompletedTask;
    }

    [Fact]
    public async Task ANewAccount_SeesNothing_UnlessItsCreatorSaidTheWholeVault()
    {
        await FolderAsync("/Work");

        var silent = await UserAsync("silent");
        var open = await UserAsync("open", "all");

        (await CanSeeAsync(silent, "/Work")).Should().BeFalse();
        (await CanSeeAsync(open, "/Work")).Should().BeTrue();
        (await AccessAsync(silent)).GetProperty("seesNothing").GetBoolean().Should().BeTrue();
    }

    [Fact]
    public async Task OpeningTheWholeVault_IsAnExplicitChoice_AndIsAudited()
    {
        var work = await FolderAsync("/Work");
        var guest = await UserAsync("guest");
        (await AddRuleAsync(guest, work, "allow")).EnsureSuccessStatusCode();
        (await _client.DeleteAsync($"/api/restrictions/user/{guest}/{work}")).EnsureSuccessStatusCode();
        (await CanSeeAsync(guest, "/Work")).Should().BeFalse("removing the last rule is not opening the vault");

        (await _client.PostAsJsonAsync($"/api/restrictions/user/{guest}/access", new { accessMode = "everything" }))
            .StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await _client.PostAsJsonAsync($"/api/restrictions/user/{guest}/access", new { accessMode = "all" })).EnsureSuccessStatusCode();

        (await CanSeeAsync(guest, "/Work")).Should().BeTrue();
        var actions = await AuditAsync("user", guest.ToString());
        actions.Should().Contain(["user_rule_added", "user_rule_removed", "user_access_mode_changed"]);
    }

    [Fact]
    public async Task TheRuleList_NamesADeletedFolder_AndOffersToConfirmItForTheFolderMadeAgain()
    {
        var old = await FolderAsync("/ClientX");
        var guest = await UserAsync("guest");
        (await AddRuleAsync(guest, old, "allow")).EnsureSuccessStatusCode();
        (await _client.DeleteAsync("/api/folders?path=" + Uri.EscapeDataString("/ClientX"))).EnsureSuccessStatusCode();

        var gone = (await RulesAsync(guest)).Single();
        gone.GetProperty("folderPath").GetString().Should().Be("/ClientX");
        gone.GetProperty("folderState").GetString().Should().Be("deleted");
        gone.GetProperty("confirmFolderId").ValueKind.Should().Be(JsonValueKind.Null);

        var again = await FolderAsync("/ClientX");
        (await CanSeeAsync(guest, "/ClientX")).Should().BeFalse();
        var offered = (await RulesAsync(guest)).Single(r => r.GetProperty("folderState").GetString() == "deleted");
        offered.GetProperty("confirmFolderId").GetGuid().Should().Be(again);

        (await AddRuleAsync(guest, again, "allow")).EnsureSuccessStatusCode();
        (await CanSeeAsync(guest, "/ClientX")).Should().BeTrue();
        (await RulesAsync(guest)).Should().OnlyContain(r => r.GetProperty("confirmFolderId").ValueKind == JsonValueKind.Null);
    }

    [Fact]
    public async Task ARoleIsOpenedByTheSameChoice_AndALimitedRoleWithNoAllowShowsNothing()
    {
        var work = await FolderAsync("/Work");
        (await _client.PostAsJsonAsync("/api/roles", new { name = "guests", displayName = "Guests", description = (string?)null, basePolicy = "closed" }))
            .EnsureSuccessStatusCode();
        var guest = await UserAsync("guest", "all", "guests");
        (await _client.PostAsJsonAsync("/api/restrictions/role/guests", new { folderId = work, effect = "allow" })).EnsureSuccessStatusCode();
        (await _client.DeleteAsync($"/api/restrictions/role/guests/{work}")).EnsureSuccessStatusCode();
        (await CanSeeAsync(guest, "/Work")).Should().BeFalse();
        var access = await _client.GetFromJsonAsync<JsonElement>("/api/restrictions/role/guests/access");
        access.GetProperty("seesNothing").GetBoolean().Should().BeTrue();

        (await _client.PostAsJsonAsync("/api/restrictions/role/guests/access", new { accessMode = "all" })).EnsureSuccessStatusCode();

        (await CanSeeAsync(guest, "/Work")).Should().BeTrue();
        (await AuditAsync("role", "guests")).Should().Contain("role_access_mode_changed");
    }

    [Fact]
    public async Task RemovingARule_IsAudited_AlsoWhenOnlyWhatAnEarlierFolderLeftWasThereToRemove()
    {
        var old = await FolderAsync("/ClientX");
        var guest = await UserAsync("guest");
        (await AddRuleAsync(guest, old, "allow")).EnsureSuccessStatusCode();
        await DeleteFolderAsync("/ClientX");
        var again = await FolderAsync("/ClientX");

        (await _client.DeleteAsync($"/api/restrictions/user/{guest}/{again}")).EnsureSuccessStatusCode();

        (await RulesAsync(guest)).Should().BeEmpty();
        (await AuditAsync("user", guest.ToString())).Should().Contain("user_rule_removed");
    }

    [Fact]
    public async Task SwitchingReadOnly_ThatChangesNoRuleOfARole_IsNotAudited()
    {
        (await _client.PostAsJsonAsync("/api/roles", new { name = "guests", displayName = "Guests", description = (string?)null, basePolicy = "closed" }))
            .EnsureSuccessStatusCode();
        var origin = Guid.NewGuid();
        using (var scope = _factory.Services.CreateScope())
        {
            using var conn = scope.ServiceProvider.GetRequiredService<IDbConnectionFactory>().CreateConnection();
            await conn.ExecuteAsync(
                @"INSERT INTO tbl_role_folder_acl_path (role_name, folder_id, folder_path, effect, is_read_only, created_at)
                  VALUES ('guests', @origin, '/Gone', 'allow', 1, '2026-01-01T00:00:00Z')", new { origin });
        }

        (await _client.PatchAsJsonAsync($"/api/restrictions/role/guests/{origin}", new { isReadOnly = false })).EnsureSuccessStatusCode();

        (await AuditAsync("role", "guests")).Should().NotContain("role_rule_changed");
    }

    [Fact]
    public async Task TheRuleList_SaysADenyOnce_WhenTheFolderWasMadeAgain()
    {
        var old = await FolderAsync("/HR");
        var guest = await UserAsync("guest", "all");
        (await AddRuleAsync(guest, old, "deny")).EnsureSuccessStatusCode();
        await DeleteFolderAsync("/HR");
        var again = await FolderAsync("/HR");

        var rule = (await RulesAsync(guest)).Should().ContainSingle().Subject;

        rule.GetProperty("folderId").GetGuid().Should().Be(again);
        rule.GetProperty("folderState").GetString().Should().Be("live");
    }

    private async Task DeleteFolderAsync(string path) =>
        (await _client.DeleteAsync("/api/folders?path=" + Uri.EscapeDataString(path))).EnsureSuccessStatusCode();

    private async Task<Guid> FolderAsync(string path)
    {
        var resp = await _client.PostAsJsonAsync("/api/folders", new { path });
        resp.EnsureSuccessStatusCode();
        return (await resp.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();
    }

    private async Task<int> UserAsync(string username, string? accessMode = null, string role = "user")
    {
        var resp = await _client.PostAsJsonAsync("/api/users",
            new { username, password = "UserPass123", displayName = username, role, passwordHint = "A test hint", accessMode });
        resp.EnsureSuccessStatusCode();
        return (await resp.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetInt32();
    }

    private Task<HttpResponseMessage> AddRuleAsync(int userId, Guid folderId, string effect) =>
        _client.PostAsJsonAsync($"/api/restrictions/user/{userId}", new { folderId, effect });

    private async Task<List<JsonElement>> RulesAsync(int userId) =>
        (await _client.GetFromJsonAsync<JsonElement>($"/api/restrictions/user/{userId}")).EnumerateArray().ToList();

    private Task<JsonElement> AccessAsync(int userId) => _client.GetFromJsonAsync<JsonElement>($"/api/restrictions/user/{userId}/access")!;

    private async Task<bool> CanSeeAsync(int userId, string path)
    {
        using var scope = _factory.Services.CreateScope();
        var access = scope.ServiceProvider.GetRequiredService<FolderAccessService>();
        var (deny, allow, _) = await access.GetFullAccessInfoAsync(userId);
        return !FolderAccessService.IsAccessDenied(deny, allow, path);
    }

    private async Task<List<string>> AuditAsync(string entityType, string entityId)
    {
        using var scope = _factory.Services.CreateScope();
        using var conn = scope.ServiceProvider.GetRequiredService<IDbConnectionFactory>().CreateConnection();
        return (await conn.QueryAsync<string>(
            "SELECT action FROM tbl_audit_log WHERE entity_type = @entityType AND entity_id = @entityId", new { entityType, entityId })).ToList();
    }
}
