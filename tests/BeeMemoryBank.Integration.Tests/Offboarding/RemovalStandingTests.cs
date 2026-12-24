using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using BeeMemoryBank.Core.Interfaces;
using BeeMemoryBank.Core.Models;
using BeeMemoryBank.Sync;
using Dapper;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace BeeMemoryBank.Integration.Tests;

/// <summary>
/// A node that the others refuse as an administrator writes no event of the removal process: not from the Users page, not from a
/// removal that is already open, and not from the loop that moves one. It says where to make the change instead.
/// </summary>
[Collection(ProcessWideRateLimiterCollection.Name)]
public class RemovalStandingTests
{
    [Fact]
    public async Task The_users_page_starts_no_removal_on_a_refused_node()
    {
        await using var stand = await OffboardingStand.CreateAsync(shared: true);
        await SetRefusedAsync(stand, true);
        var before = await ProcessEventsAsync(stand);
        using var http = stand.Accounts.CreateClient();
        http.DefaultRequestHeaders.Add("X-User-Id", stand.AdminId.ToString());

        using var deleted = await http.SendAsync(new HttpRequestMessage(HttpMethod.Delete, $"/api/users/{stand.LeaverId}")
        {
            Content = JsonContent.Create(new { adminPassword = OffboardingStand.AdminPassword }),
        });
        using var demoted = await http.PutAsJsonAsync($"/api/users/{stand.LeaverId}",
            new { displayName = "Lee Leaver", role = "user", allowOpenRole = true, adminPassword = OffboardingStand.AdminPassword });

        foreach (var response in new[] { deleted, demoted })
        {
            response.StatusCode.Should().Be(HttpStatusCode.Conflict);
            (await response.Content.ReadAsStringAsync()).Should().Contain("administrator device");
        }
        (await ProcessEventsAsync(stand)).Should().Be(before);
        using var scope = stand.Accounts.Services.CreateScope();
        (await scope.ServiceProvider.GetRequiredService<IUserRepository>().GetByIdAsync(stand.LeaverId))!
            .AccountState.Should().Be(UserAccountStates.Active);
    }

    [Fact]
    public async Task An_open_removal_waits_on_a_refused_node_and_goes_on_when_the_right_is_back()
    {
        await using var stand = await OffboardingStand.CreateAsync(shared: true, personal: true);
        var service = stand.Service();
        service.AfterLockOutCommitForTests = () => throw new IOException("the process died here");
        var start = () => stand.StartRemovalAsync();
        await start.Should().ThrowAsync<IOException>();
        service.AfterLockOutCommitForTests = null;
        var id = (await service.ListAsync()).Single().ProcessId;
        await SetRefusedAsync(stand, true);
        var before = await ProcessEventsAsync(stand);

        await service.ResumeAsync(id);
        using var http = stand.Accounts.CreateClient();
        http.DefaultRequestHeaders.Add("X-User-Id", stand.AdminId.ToString());
        using var continued = await http.PostAsJsonAsync($"/api/offboarding/{id}/continue", new { });
        using var reviewed = await http.PostAsJsonAsync($"/api/offboarding/{id}/review", new { acceptDefaults = true });

        foreach (var response in new[] { continued, reviewed })
        {
            response.StatusCode.Should().Be(HttpStatusCode.Conflict);
            (await response.Content.ReadAsStringAsync()).Should().Contain("administrator device");
        }
        (await ProcessEventsAsync(stand)).Should().Be(before, "nothing the others would refuse is logged");

        await SetRefusedAsync(stand, false);
        await service.ResumeAsync(id);
        (await ProcessEventsAsync(stand)).Should().BeGreaterThan(before);
    }

    [Fact]
    public async Task An_open_removal_on_a_refused_node_says_why_it_waits()
    {
        await using var stand = await OffboardingStand.CreateAsync(shared: true);
        var id = await stand.StartRemovalAsync();
        using var http = stand.Accounts.CreateClient();
        http.DefaultRequestHeaders.Add("X-User-Id", stand.AdminId.ToString());
        async Task<string?> WaitingAsync() =>
            (await http.GetFromJsonAsync<JsonElement>($"/api/offboarding/{id}")).TryGetProperty("blocked", out var blocked) ? blocked.GetString() : null;

        (await WaitingAsync()).Should().BeNull();

        await SetRefusedAsync(stand, true);
        (await WaitingAsync()).Should().Contain("does not see this node as an administrator").And.Contain("goes on by itself");

        await SetRefusedAsync(stand, false);
        (await WaitingAsync()).Should().BeNull();
    }

    [Fact]
    public async Task Checking_a_server_on_a_refused_node_writes_no_event()
    {
        await using var stand = await OffboardingStand.CreateAsync(shared: true);
        var id = await stand.StartRemovalAsync();
        stand.RekeyNode(stand.SharedId);
        stand.RekeyNode(stand.AccountsId);
        stand.SharedDoors.Confirmed[stand.SharedId] = true;
        await stand.Service().AdvanceAsync(id);
        await stand.AcceptReviewAsync(id);
        (await stand.ViewAsync(id)).Servers.Should().Contain(s => s.CanConfirm, "the master-key change waits for the check");
        await SetRefusedAsync(stand, true);
        var before = await AllEventsAsync(stand);
        using var http = stand.Accounts.CreateClient();
        http.DefaultRequestHeaders.Add("X-User-Id", stand.AdminId.ToString());

        using var checked_ = await http.PostAsJsonAsync($"/api/offboarding/{id}/servers/{stand.SharedId}/clean",
            new { fingerprint = await stand.FingerprintOnServerAsync(stand.SharedId) });

        checked_.StatusCode.Should().Be(HttpStatusCode.OK, "the check itself is this node's own note");
        (await AllEventsAsync(stand)).Should().Be(before);
    }

    private static async Task<long> AllEventsAsync(OffboardingStand stand)
    {
        using var scope = stand.Accounts.Services.CreateScope();
        using var conn = scope.ServiceProvider.GetRequiredService<IDbConnectionFactory>().CreateConnection();
        return await conn.ExecuteScalarAsync<long>("SELECT COUNT(*) FROM tbl_event");
    }

    /// <summary>What the shared server last said of the accounts node's right, as a session learns it.</summary>
    private static async Task SetRefusedAsync(OffboardingStand stand, bool refused)
    {
        using var scope = stand.Accounts.Services.CreateScope();
        await OwnAdminRights.NoteAsync(scope.ServiceProvider.GetRequiredService<IDbConnectionFactory>(), stand.SharedId, !refused);
    }

    private static async Task<long> ProcessEventsAsync(OffboardingStand stand)
    {
        using var scope = stand.Accounts.Services.CreateScope();
        using var conn = scope.ServiceProvider.GetRequiredService<IDbConnectionFactory>().CreateConnection();
        return await conn.ExecuteScalarAsync<long>(
            "SELECT COUNT(*) FROM tbl_event WHERE event_type IN ('whitelist_revoke', 'person_removed', 'offboarding_state', 'node_rekey_request')");
    }
}
