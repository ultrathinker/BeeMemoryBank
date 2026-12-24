using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using BeeMemoryBank.Api.McpTools;
using BeeMemoryBank.Core.Interfaces;
using BeeMemoryBank.Core.Models;
using BeeMemoryBank.Core.Services;
using BeeMemoryBank.Storage.Sqlite;
using Dapper;
using Microsoft.Extensions.DependencyInjection;

namespace BeeMemoryBank.Integration.Tests;

/// <summary>What a request to move a folder is answered, over REST and over MCP.</summary>
public class FolderMoveRequestTests : IAsyncLifetime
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
    public async Task AFolderShownWithANumber_MovedUnderTheParentItHas_StaysAsItIs()
    {
        await TwoFoldersCalledReportsAsync();
        var sent = Count("SELECT COUNT(*) FROM tbl_event");

        var response = await MoveAsync(_client, "/Reports (2)", "/");

        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("newPath").GetString().Should().Be("/Reports (2)");
        (await ToolAsync(tools => tools.MoveFolder("/Reports (2)", "/"))).Should().Be("Moved folder '/Reports (2)' → '/Reports (2)'");
        Count("SELECT COUNT(*) FROM tbl_event").Should().Be(sent);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("  ")]
    [InlineData("Archive")]
    [InlineData("/Archive/..")]
    public async Task AParentThatIsNoPath_IsRefusedInWords(string? parent)
    {
        await FolderAsync("/Docs");
        await FolderAsync("/Work/Docs");

        foreach (var path in new[] { "/Work/Docs", "/Nowhere" })
        {
            var response = await MoveAsync(_client, path, parent);
            response.StatusCode.Should().Be(HttpStatusCode.BadRequest, path);
            (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("error").GetString()
                .Should().Be(FolderService.BadMoveParent);
        }

        (await ToolAsync(tools => tools.MoveFolder("/Work/Docs", parent!))).Should().Be("Error: " + FolderService.BadMoveParent);
        Count("SELECT COUNT(*) FROM tbl_folder WHERE status = 'A' AND path = '/Work/Docs'").Should().Be(1);
    }

    [Theory]
    [InlineData("/")]
    [InlineData("Archive")]
    public async Task ACallerWithoutAccess_IsAnsweredAlike_WhetherTheFolderIsThereOrNot(string parent)
    {
        await FolderAsync("/Secret/Plans");
        var created = await _client.PostAsJsonAsync("/api/users",
            new { username = "guest", password = "UserPass123", displayName = "guest", role = "user", passwordHint = "A test hint" });
        created.EnsureSuccessStatusCode();
        using var guest = _factory.CreateClient();
        guest.DefaultRequestHeaders.Remove("X-User-Role");
        guest.DefaultRequestHeaders.Add("X-User-Role", "user");
        guest.DefaultRequestHeaders.Add("X-User-Id",
            (await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetInt32().ToString());

        var there = await MoveAsync(guest, "/Secret/Plans", parent);
        var absent = await MoveAsync(guest, "/Secret/Nowhere", parent);

        there.StatusCode.Should().Be(absent.StatusCode).And.NotBe(HttpStatusCode.OK);
        (await there.Content.ReadAsStringAsync()).Should().Be(await absent.Content.ReadAsStringAsync());
    }

    private static Task<HttpResponseMessage> MoveAsync(HttpClient client, string path, string? parent) =>
        client.PostAsJsonAsync("/api/folders/move?path=" + Uri.EscapeDataString(path), new { newParentPath = parent });

    private async Task FolderAsync(string path) =>
        (await _client.PostAsJsonAsync("/api/folders", new { path })).EnsureSuccessStatusCode();

    /// <summary>One folder made here, one renamed to the same name on another node: the second is shown with a number.</summary>
    private async Task TwoFoldersCalledReportsAsync()
    {
        await FolderAsync("/Reports");
        using var scope = _factory.Services.CreateScope();
        var folders = new FolderRepository((DbConnectionFactory)Db(scope), new CallerScopeHolder());
        var (id, by) = (Guid.NewGuid(), Guid.NewGuid());
        foreach (var change in new[]
                 {
                     new FolderChange(FolderChangeKind.Create, id, "/Old", new RowVersion(1, by)),
                     new FolderChange(FolderChangeKind.Relocate, id, "/Old", new RowVersion(1_000_000, by)) { NewPath = "/Reports", Moved = false },
                 })
            await folders.InWriteTransactionAsync(tx => folders.ApplyFolderChangesAsync([change], DateTime.UtcNow, tx));
        Count("SELECT COUNT(*) FROM tbl_folder WHERE status = 'A' AND path = '/Reports (2)'").Should().Be(1);
    }

    private async Task<string> ToolAsync(Func<BeeWriteTools, Task<string>> call)
    {
        using var scope = _factory.Services.CreateScope();
        scope.ServiceProvider.GetRequiredService<CallerScopeHolder>().Scope = SystemCallerScope.Instance;
        return await call(ActivatorUtilities.CreateInstance<BeeWriteTools>(scope.ServiceProvider));
    }

    private static IDbConnectionFactory Db(IServiceScope scope) => scope.ServiceProvider.GetRequiredService<IDbConnectionFactory>();

    private long Count(string sql)
    {
        using var scope = _factory.Services.CreateScope();
        using var conn = Db(scope).CreateConnection();
        return conn.ExecuteScalar<long>(sql);
    }
}
