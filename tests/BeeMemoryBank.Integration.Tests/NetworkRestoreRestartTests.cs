using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.RegularExpressions;
using BeeMemoryBank.Api.Models;
using BeeMemoryBank.Api.Services;
using BeeMemoryBank.Core.Interfaces;
using BeeMemoryBank.Core.Services;
using BeeMemoryBank.Sync;
using Dapper;
using Microsoft.Extensions.DependencyInjection;

namespace BeeMemoryBank.Integration.Tests;

/// <summary>
/// A network restore started on this node that was still waiting for the node when the node restarted: it is not applied later by itself (newer
/// data may have been written since), it is recorded as failed with a sentence that says what happened, and the administrator is shown it.
/// </summary>
[Collection(HeavyOperationCollection.Name)]
public sealed class NetworkRestoreRestartTests : IAsyncLifetime
{
    private const string Password = "AdminPass123";

    private static readonly Regex Token = new("__RequestVerificationToken[^>]*value=\"([^\"]+)\"", RegexOptions.Compiled);

    private readonly SealedApiNode _node = SealedApiNode.PlainOver(Path.Combine(Path.GetTempPath(), "bmb_restore_restart_" + Guid.NewGuid().ToString("N")));
    private readonly List<BmbWebHostFactory> _webs = [];
    private string _snapshot = null!;

    public async Task InitializeAsync()
    {
        Directory.CreateDirectory(_node.Dir);
        using var api = _node.Client();
        (await api.PostAsJsonAsync("/api/init/standalone", new { adminUsername = "admin", displayName = "WebNode", password = Password, passwordHint = "A test hint" })).EnsureSuccessStatusCode();
        (await api.PostAsJsonAsync("/api/session/unlock", new { password = Password })).EnsureSuccessStatusCode();
        var created = await api.PostAsync("/api/snapshots", null);
        created.EnsureSuccessStatusCode();
        _snapshot = (await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("fileName").GetString()!;
        (await api.PostAsync("/api/keys/recovery-acknowledge", null)).EnsureSuccessStatusCode();
    }

    public Task DisposeAsync()
    {
        foreach (var web in _webs) ((IDisposable)web).Dispose();
        _node.Dispose();
        return Task.CompletedTask;
    }

    [Fact]
    public async Task A_restore_of_this_node_still_waiting_at_a_restart_is_failed_and_shown_and_never_applied_later()
    {
        Execute(@"INSERT INTO tbl_folder (id, path, name, status, lamport_ts, created_at, updated_at)
                  VALUES (@id, '/Written-after-the-snapshot', 'Written-after-the-snapshot', 'A', 1, '2026-01-01T00:00:00Z', '2026-01-01T00:00:00Z')",
            new { id = Guid.NewGuid() });
        var peerEventId = await AddPeerRestoreStillPendingAsync();
        var running = _node.Services.GetRequiredService<RestoreInitiatorService>();
        running.VaultWait = TimeSpan.FromMilliseconds(100);
        running.BusyRetry = TimeSpan.FromMinutes(10);

        var admin = await AdminAsync();
        string eventId;
        await HeavyOperationLock.Instance.WaitAsync();
        try
        {
            var started = await PostAsync(admin, "/Admin/Snapshots", "/Admin/Snapshots?handler=InitiateNetworkRestore",
                new() { ["fileName"] = _snapshot, ["masterPassword"] = Password });
            started.StatusCode.Should().Be(HttpStatusCode.OK, await started.Content.ReadAsStringAsync());
            eventId = await WaitUntilItWaitsForTheNodeAsync(running);

            _node.Restart();
        }
        finally
        {
            HeavyOperationLock.Instance.Release();
        }

        // The restarted node's database is closed until somebody signs in; what a start does with a row left behind runs then.
        using var api = _node.Client();
        (await api.PostAsJsonAsync("/api/session/unlock", new { password = Password })).EnsureSuccessStatusCode();

        var row = await RowAsync(eventId);
        row.State.Should().Be(RestoreEventState.Failed, "it is not applied by itself after a restart, and it must not stay waiting for ever");
        row.ErrorMessage.Should().Contain("restarted").And.Contain("Start the restore again")
            .And.NotContain("backup", "it is not the kind of failure that is continued without a backup");
        (await RowAsync(peerEventId)).State.Should().Be(RestoreEventState.Pending, "a restore that came from a peer is taken up as before");

        var service = _node.Services.GetRequiredService<RestoreInitiatorService>();
        var progress = service.GetProgress();
        progress.CurrentStep.Should().Be(RestoreFlowStep.Failed);
        progress.ErrorMessage.Should().Be(row.ErrorMessage);
        progress.RequiresMasterPassword.Should().BeFalse();

        await service.RetryPendingRestoresAsync();
        (await RowAsync(eventId)).State.Should().Be(RestoreEventState.Failed);
        Scalar("SELECT COUNT(*) FROM tbl_folder WHERE path = '/Written-after-the-snapshot'").Should().Be(1, "nothing was replaced");

        var page = await (await (await AdminAsync()).GetAsync("/Admin/Snapshots")).Content.ReadAsStringAsync();
        page.Should().Contain("restarted while the restore was waiting");
    }

    /// <summary>A restore announced by another node, arrived and not yet taken up.</summary>
    private async Task<string> AddPeerRestoreStillPendingAsync()
    {
        var eventId = Guid.NewGuid();
        var payload = JsonSerializer.Serialize(new RestoreNetworkEventPayload(
            "00", DateTimeOffset.UtcNow.ToString("O"), 123, DateTimeOffset.UtcNow.AddDays(1).ToString("O"),
            "http://127.0.0.1:1", false), new JsonSerializerOptions(JsonSerializerDefaults.Web));
        var now = DateTimeOffset.UtcNow.ToString("O");
        Execute(@"INSERT INTO tbl_event (event_id, node_id, lamport_ts, event_type, entity_id, payload, signature, protocol_version, created_at)
                  VALUES (@id, @nodeId, 99, 'restore_network', @id, @payload, X'00', 1, @now)",
            new { id = eventId.ToString(), nodeId = Guid.NewGuid().ToString(), payload, now });
        using var scope = _node.Services.CreateScope();
        await scope.ServiceProvider.GetRequiredService<IRestoreEventStateRepository>()
            .UpsertAsync(new RestoreEventStateRow(eventId.ToString(), RestoreEventState.Pending, null, false, null, null, now, now));
        return eventId.ToString();
    }

    private async Task<HttpClient> AdminAsync()
    {
        var web = new BmbWebHostFactory();
        _webs.Add(web);
        web.RouteOutboundHttpThrough(_node.Factory.Server.CreateHandler());
        return await WebLogin.LoginAsync(web, "admin", Password);
    }

    private async Task<string> WaitUntilItWaitsForTheNodeAsync(RestoreInitiatorService service)
    {
        for (var i = 0; i < 300; i++)
        {
            var progress = service.GetProgress();
            if (progress.StatusMessage?.StartsWith("Waiting for another operation", StringComparison.Ordinal) == true)
                return progress.EventId!.Value.ToString();
            progress.CurrentStep.Should().NotBe(RestoreFlowStep.Failed, progress.ErrorMessage);
            await Task.Delay(100);
        }
        throw new TimeoutException("The restore never said it is waiting for the node.");
    }

    private async Task<RestoreEventStateRow> RowAsync(string eventId)
    {
        using var scope = _node.Services.CreateScope();
        return (await scope.ServiceProvider.GetRequiredService<IRestoreEventStateRepository>().GetAsync(eventId))!;
    }

    private void Execute(string sql, object args)
    {
        using var scope = _node.Services.CreateScope();
        using var c = scope.ServiceProvider.GetRequiredService<IDbConnectionFactory>().CreateConnection();
        c.Execute(sql, args);
    }

    private long Scalar(string sql)
    {
        using var scope = _node.Services.CreateScope();
        using var c = scope.ServiceProvider.GetRequiredService<IDbConnectionFactory>().CreateConnection();
        return c.ExecuteScalar<long>(sql);
    }

    /// <summary>Posts a form of a page the way a browser does: the page's antiforgery token and cookie, then the session the client has.</summary>
    private static async Task<HttpResponseMessage> PostAsync(HttpClient client, string formPage, string target, Dictionary<string, string> fields)
    {
        var page = await client.GetAsync(formPage);
        var html = await page.Content.ReadAsStringAsync();
        var cookies = new List<string>();
        if (client.DefaultRequestHeaders.TryGetValues("Cookie", out var session)) cookies.AddRange(session);
        if (page.Headers.TryGetValues("Set-Cookie", out var set)) cookies.AddRange(set.Select(c => c.Split(';')[0]));
        var body = new Dictionary<string, string>(fields) { ["__RequestVerificationToken"] = Token.Match(html).Groups[1].Value };
        using var post = new HttpRequestMessage(HttpMethod.Post, target) { Content = new FormUrlEncodedContent(body) };
        if (cookies.Count > 0) post.Headers.TryAddWithoutValidation("Cookie", string.Join("; ", cookies));
        return await client.SendAsync(post);
    }
}
