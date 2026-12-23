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
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;

namespace BeeMemoryBank.Integration.Tests;

/// <summary>
/// "Continue without backup" from its start to its end, on the node that started the network restore, through the real Web host in front of a real
/// Api: the safety backup finds no room, the page asks, the superadmin answers with the master password, and the restore is applied.
/// </summary>
[Collection(HeavyOperationCollection.Name)]
public sealed class NetworkRestoreContinueWithoutBackupTests : IAsyncLifetime
{
    private const string Password = "AdminPass123";

    private static readonly Regex Token = new("__RequestVerificationToken[^>]*value=\"([^\"]+)\"", RegexOptions.Compiled);
    private static readonly Regex EventId = new("name=\"eventId\" value=\"([^\"]+)\"", RegexOptions.Compiled);

    private readonly SealedApiNode _node = SealedApiNode.PlainOver(Path.Combine(Path.GetTempPath(), "bmb_continue_restore_" + Guid.NewGuid().ToString("N")));
    private readonly BmbWebHostFactory _web = new();
    private HttpClient _api = null!;
    private HttpClient _admin = null!;
    private string _snapshot = null!;

    public async Task InitializeAsync()
    {
        Directory.CreateDirectory(_node.Dir);
        _api = _node.Client();
        (await _api.PostAsJsonAsync("/api/init/standalone", new { adminUsername = "admin", displayName = "WebNode", password = Password, passwordHint = "A test hint" })).EnsureSuccessStatusCode();
        (await _api.PostAsJsonAsync("/api/session/unlock", new { password = Password })).EnsureSuccessStatusCode();
        var created = await _api.PostAsync("/api/snapshots", null);
        created.EnsureSuccessStatusCode();
        _snapshot = (await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("fileName").GetString()!;

        _web.RouteOutboundHttpThrough(_node.Factory.Server.CreateHandler());
        _admin = await WebLogin.LoginAsync(_web, "admin", Password);
        (await _api.PostAsync("/api/keys/recovery-acknowledge", null)).EnsureSuccessStatusCode();
    }

    public Task DisposeAsync()
    {
        _api.Dispose();
        _admin.Dispose();
        _node.Dispose();
        ((IDisposable)_web).Dispose();
        return Task.CompletedTask;
    }

    [Fact]
    public async Task A_restore_whose_backup_found_no_room_is_continued_from_the_sign_in_page_by_a_superadmin()
    {
        Execute(@"INSERT INTO tbl_folder (id, path, name, status, lamport_ts, created_at, updated_at)
                  VALUES (@id, '/Written-after-the-snapshot', 'Written-after-the-snapshot', 'A', 1, '2026-01-01T00:00:00Z', '2026-01-01T00:00:00Z')",
            new { id = Guid.NewGuid() });
        _node.Services.GetRequiredService<SnapshotService>().FreeDiskOverride = 0;
        var started = await PostAsync(_admin, "/Admin/Snapshots", "/Admin/Snapshots?handler=InitiateNetworkRestore",
            new() { ["fileName"] = _snapshot, ["masterPassword"] = Password });
        started.StatusCode.Should().Be(HttpStatusCode.OK, await started.Content.ReadAsStringAsync());
        await WaitForStepAsync("NeedsAdminDecision");

        // A visitor who is not signed in gets no button that could not work, and can still sign in.
        using var visitor = _web.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        var waiting = await (await visitor.GetAsync("/Login?restore=true")).Content.ReadAsStringAsync();
        waiting.Should().NotContain("Continue without backup");
        waiting.Should().Contain("id=\"restore-waits-for-superadmin\"").And.Contain("id=\"login-form-active\"");
        var signedIn = await PostAsync(visitor, "/Login?restore=true", "/Login?restore=true",
            new() { ["Username"] = "admin", ["Password"] = Password, ["ReturnUrl"] = "/Tree" });
        signedIn.StatusCode.Should().Be(HttpStatusCode.Redirect);
        signedIn.Headers.Location!.OriginalString.Should().Be("/Login?restore=true", "the superadmin lands on the decision");

        // The superadmin sees the question, on a page that does not reload itself away under the password being typed.
        var page = await (await _admin.GetAsync("/Login?restore=true")).Content.ReadAsStringAsync();
        page.Should().Contain("Continue without backup").And.NotContain("id=\"page-data\"");

        var continued = await PostAsync(_admin, "/Login?restore=true", "/Login?handler=ContinueWithoutBackup",
            new() { ["eventId"] = EventId.Match(page).Groups[1].Value, ["masterPassword"] = Password });

        continued.StatusCode.Should().Be(HttpStatusCode.Redirect, await continued.Content.ReadAsStringAsync());
        await WaitForStepAsync("Completed");
        (await _node.Services.GetRequiredService<SessionService>().UnlockAsync(Password)).Should().BeTrue();
        Scalar("SELECT COUNT(*) FROM tbl_folder WHERE path = '/Written-after-the-snapshot'").Should().Be(0, "the snapshot is what the node holds now");
        Scalar("SELECT COUNT(*) FROM tbl_restore_event_state WHERE state = 'APPLIED'").Should().Be(1);
    }

    [Fact]
    public async Task A_pending_continue_without_backup_decision_survives_a_restart()
    {
        Execute(@"INSERT INTO tbl_folder (id, path, name, status, lamport_ts, created_at, updated_at)
                  VALUES (@id, '/Written-before-restart', 'Written-before-restart', 'A', 1, '2026-01-01T00:00:00Z', '2026-01-01T00:00:00Z')",
            new { id = Guid.NewGuid() });
        _node.Services.GetRequiredService<SnapshotService>().FreeDiskOverride = 0;
        var started = await PostAsync(_admin, "/Admin/Snapshots", "/Admin/Snapshots?handler=InitiateNetworkRestore",
            new() { ["fileName"] = _snapshot, ["masterPassword"] = Password });
        started.StatusCode.Should().Be(HttpStatusCode.OK, await started.Content.ReadAsStringAsync());
        await WaitForStepAsync("NeedsAdminDecision");
        var eventId = _node.Services.GetRequiredService<RestoreInitiatorService>().GetProgress().EventId;

        // Simulate a fresh singleton after restart: starts Idle, then startup calls RestorePendingDecisionAsync.
        var restarted = ActivatorUtilities.CreateInstance<RestoreInitiatorService>(_node.Services, _node.Dir);
        restarted.GetProgress().CurrentStep.Should().Be(RestoreFlowStep.Idle);

        await restarted.RestorePendingDecisionAsync();

        var after = restarted.GetProgress();
        after.CurrentStep.Should().Be(RestoreFlowStep.NeedsAdminDecision);
        after.EventId.Should().Be(eventId);
        after.RequiresMasterPassword.Should().BeTrue();
    }

    [Fact]
    public async Task A_failed_restore_superseded_by_a_newer_applied_restore_is_not_offered_or_continued()
    {
        _node.Services.GetRequiredService<SnapshotService>().FreeDiskOverride = 0;
        var started = await PostAsync(_admin, "/Admin/Snapshots", "/Admin/Snapshots?handler=InitiateNetworkRestore",
            new() { ["fileName"] = _snapshot, ["masterPassword"] = Password });
        started.StatusCode.Should().Be(HttpStatusCode.OK, await started.Content.ReadAsStringAsync());
        await WaitForStepAsync("NeedsAdminDecision");
        var staleEventId = _node.Services.GetRequiredService<RestoreInitiatorService>().GetProgress().EventId!.Value.ToString();

        // A later restore was applied: the earlier failed decision is now stale and must never overwrite newer data.
        var newerAt = DateTimeOffset.UtcNow.AddSeconds(5).ToString("O");
        using (var scope = _node.Services.CreateScope())
        {
            var states = scope.ServiceProvider.GetRequiredService<IRestoreEventStateRepository>();
            await states.UpsertAsync(new RestoreEventStateRow(Guid.NewGuid().ToString(), RestoreEventState.Applied, null, false, newerAt, null, newerAt, newerAt));
        }

        var restarted = ActivatorUtilities.CreateInstance<RestoreInitiatorService>(_node.Services, _node.Dir);
        await restarted.RestorePendingDecisionAsync();
        restarted.GetProgress().CurrentStep.Should().Be(RestoreFlowStep.Idle, "a superseded failed restore must not reappear after restart");

        var continueStale = async () => await restarted.ContinueWithoutBackupAsync(staleEventId, Password);
        await continueStale.Should().ThrowAsync<InvalidOperationException>().WithMessage("*superseded*");
    }

    [Fact]
    public async Task A_self_originated_restore_whose_pending_snapshot_file_is_missing_is_not_offered_or_accepted()
    {
        var eventId = Guid.NewGuid();
        Guid selfNodeId;
        using (var scope = _node.Services.CreateScope())
        {
            selfNodeId = (await scope.ServiceProvider.GetRequiredService<INodeIdentityRepository>().GetAsync())!.NodeId;
            var payload = JsonSerializer.Serialize(new RestoreNetworkEventPayload(
                "00", DateTimeOffset.UtcNow.ToString("O"), 123, DateTimeOffset.UtcNow.AddDays(1).ToString("O"),
                "http://127.0.0.1:1", false), new JsonSerializerOptions(JsonSerializerDefaults.Web));
            var now = DateTimeOffset.UtcNow.ToString("O");
            Execute(@"INSERT INTO tbl_event (event_id, node_id, lamport_ts, event_type, entity_id, payload, signature, protocol_version, created_at)
                      VALUES (@id, @nodeId, 99, 'restore_network', @id, @payload, X'00', 1, @now)",
                new { id = eventId.ToString(), nodeId = selfNodeId.ToString(), payload, now });
            var states = scope.ServiceProvider.GetRequiredService<IRestoreEventStateRepository>();
            await states.UpsertAsync(new RestoreEventStateRow(eventId.ToString(), RestoreEventState.Failed, null, false, null,
                "Insufficient disk space for backup", now, now));
        }

        // No file exists at snapshots/restore-pending/<eventId>.bin.
        var restarted = ActivatorUtilities.CreateInstance<RestoreInitiatorService>(_node.Services, _node.Dir);
        await restarted.RestorePendingDecisionAsync();
        restarted.GetProgress().CurrentStep.Should().Be(RestoreFlowStep.Idle, "a self-originated restore without its pending file must not reappear");

        var continueMissing = async () => await restarted.ContinueWithoutBackupAsync(eventId.ToString(), Password);
        await continueMissing.Should().ThrowAsync<InvalidOperationException>().WithMessage("*missing*");

        // A peer-originated restore still downloads from a peer, so no local pending file is required.
        var peerEventId = Guid.NewGuid();
        using (var scope = _node.Services.CreateScope())
        {
            var payload = JsonSerializer.Serialize(new RestoreNetworkEventPayload(
                "00", DateTimeOffset.UtcNow.ToString("O"), 123, DateTimeOffset.UtcNow.AddDays(1).ToString("O"),
                "http://127.0.0.1:1", false), new JsonSerializerOptions(JsonSerializerDefaults.Web));
            var now = DateTimeOffset.UtcNow.AddSeconds(1).ToString("O");
            Execute(@"INSERT INTO tbl_event (event_id, node_id, lamport_ts, event_type, entity_id, payload, signature, protocol_version, created_at)
                      VALUES (@id, @nodeId, 100, 'restore_network', @id, @payload, X'00', 1, @now)",
                new { id = peerEventId.ToString(), nodeId = Guid.NewGuid().ToString(), payload, now });
            var states = scope.ServiceProvider.GetRequiredService<IRestoreEventStateRepository>();
            await states.UpsertAsync(new RestoreEventStateRow(peerEventId.ToString(), RestoreEventState.Failed, null, false, null,
                "Insufficient disk space for backup", now, now));
        }
        var peerRestarted = ActivatorUtilities.CreateInstance<RestoreInitiatorService>(_node.Services, _node.Dir);
        await peerRestarted.RestorePendingDecisionAsync();
        peerRestarted.GetProgress().CurrentStep.Should().Be(RestoreFlowStep.NeedsAdminDecision);
        peerRestarted.GetProgress().EventId.Should().Be(peerEventId);
    }

    [Fact]
    public async Task Continue_after_pending_snapshot_disappears_moves_step_to_Failed()
    {
        _node.Services.GetRequiredService<SnapshotService>().FreeDiskOverride = 0;
        var started = await PostAsync(_admin, "/Admin/Snapshots", "/Admin/Snapshots?handler=InitiateNetworkRestore",
            new() { ["fileName"] = _snapshot, ["masterPassword"] = Password });
        started.StatusCode.Should().Be(HttpStatusCode.OK, await started.Content.ReadAsStringAsync());
        await WaitForStepAsync("NeedsAdminDecision");

        var initiator = _node.Services.GetRequiredService<RestoreInitiatorService>();
        initiator.GetProgress().CurrentStep.Should().Be(RestoreFlowStep.NeedsAdminDecision);

        // Insert a self-originated failed restore whose pending snapshot file does not exist on disk.
        var missingEventId = Guid.NewGuid();
        using (var scope = _node.Services.CreateScope())
        {
            var selfNodeId = (await scope.ServiceProvider.GetRequiredService<INodeIdentityRepository>().GetAsync())!.NodeId;
            var payload = JsonSerializer.Serialize(new RestoreNetworkEventPayload(
                "00", DateTimeOffset.UtcNow.ToString("O"), 123, DateTimeOffset.UtcNow.AddDays(1).ToString("O"),
                "http://127.0.0.1:1", false), new JsonSerializerOptions(JsonSerializerDefaults.Web));
            var now = DateTimeOffset.UtcNow.ToString("O");
            Execute(@"INSERT INTO tbl_event (event_id, node_id, lamport_ts, event_type, entity_id, payload, signature, protocol_version, created_at)
                      VALUES (@id, @nodeId, 199, 'restore_network', @id, @payload, X'00', 1, @now)",
                new { id = missingEventId.ToString(), nodeId = selfNodeId.ToString(), payload, now });
            var states = scope.ServiceProvider.GetRequiredService<IRestoreEventStateRepository>();
            await states.UpsertAsync(new RestoreEventStateRow(missingEventId.ToString(), RestoreEventState.Failed, null, false, null,
                "Insufficient disk space for backup", now, now));
        }

        var act = async () => await initiator.ContinueWithoutBackupAsync(missingEventId.ToString(), Password);
        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("*missing*");

        initiator.GetProgress().CurrentStep.Should().Be(RestoreFlowStep.Failed,
            "after refusing for a missing snapshot file the sign-in decision card must clear instead of staying stuck on NeedsAdminDecision");
    }

    [Fact]
    public async Task Cancel_during_continue_checks_cannot_race_and_leaves_the_database_untouched()
    {
        Execute(@"INSERT INTO tbl_folder (id, path, name, status, lamport_ts, created_at, updated_at)
                  VALUES (@id, '/Kept-after-cancel', 'Kept-after-cancel', 'A', 1, '2026-01-01T00:00:00Z', '2026-01-01T00:00:00Z')",
            new { id = Guid.NewGuid() });
        _node.Services.GetRequiredService<SnapshotService>().FreeDiskOverride = 0;
        var started = await PostAsync(_admin, "/Admin/Snapshots", "/Admin/Snapshots?handler=InitiateNetworkRestore",
            new() { ["fileName"] = _snapshot, ["masterPassword"] = Password });
        started.StatusCode.Should().Be(HttpStatusCode.OK, await started.Content.ReadAsStringAsync());
        await WaitForStepAsync("NeedsAdminDecision");
        var eventId = _node.Services.GetRequiredService<RestoreInitiatorService>().GetProgress().EventId!.Value.ToString();

        var svc = ActivatorUtilities.CreateInstance<RestoreInitiatorService>(_node.Services, _node.Dir);
        var cancelBlocked = false;
        svc.AfterContinueStateRead = async () =>
        {
            try { await svc.CancelAsync(eventId); }
            catch (InvalidOperationException) { cancelBlocked = true; }
        };

        // Start continue with a wrong password: _executeLock must already be held when stateRow is read, so
        // CancelAsync cannot sneak in between, and the restore itself is refused without applying or locking.
        var badPw = async () => await svc.ContinueWithoutBackupAsync(eventId, "wrong-password");
        await badPw.Should().ThrowAsync<UnauthorizedAccessException>();
        cancelBlocked.Should().BeTrue("PrepareContinueWithoutBackupAsync must hold _executeLock before reading the state row");

        // On refusal after entering maintenance, both _executeLock and maintenance mode must be released so CancelAsync works.
        var maintenance = _node.Services.GetRequiredService<MaintenanceModeService>();
        maintenance.IsInMaintenance.Should().BeFalse();

        // Now cancel cleanly and confirm continue refuses (before maintenance) and leaves CANCELLED and data intact.
        svc.AfterContinueStateRead = null;
        await svc.CancelAsync(eventId);
        var continueAfterCancel = async () => await svc.ContinueWithoutBackupAsync(eventId, Password);
        await continueAfterCancel.Should().ThrowAsync<InvalidOperationException>();
        maintenance.IsInMaintenance.Should().BeFalse();
        using (var scope = _node.Services.CreateScope())
            (await scope.ServiceProvider.GetRequiredService<IRestoreEventStateRepository>().GetAsync(eventId))!.State
                .Should().Be(RestoreEventState.Cancelled);
        Scalar("SELECT COUNT(*) FROM tbl_folder WHERE path = '/Kept-after-cancel'").Should().Be(1);
    }

    [Fact]
    public void IsExpired_ParsesUtcOffsetConsistently()
    {
        RestoreInitiatorService.IsExpired(DateTimeOffset.UtcNow.AddMinutes(-1).ToString("O")).Should().BeTrue();
        RestoreInitiatorService.IsExpired(DateTimeOffset.UtcNow.AddMinutes(5).ToString("O")).Should().BeFalse();
        RestoreInitiatorService.IsExpired(null).Should().BeFalse();
    }

    private async Task WaitForStepAsync(string expected)
    {
        var last = "";
        for (var i = 0; i < 300; i++)
        {
            var progress = await (await _api.GetAsync("/api/snapshots/restore/progress")).Content.ReadFromJsonAsync<JsonElement>();
            last = progress.GetProperty("currentStep").ToString();
            if (last == expected) return;
            if (last is "Failed" or "Completed") break;
            await Task.Delay(100);
        }
        last.Should().Be(expected);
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
