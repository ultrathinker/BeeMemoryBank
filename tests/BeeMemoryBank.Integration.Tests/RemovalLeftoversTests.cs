using System.Net.Http.Json;
using BeeMemoryBank.Api.Services;
using BeeMemoryBank.Api.Services.Offboarding;
using BeeMemoryBank.Api.Services.Providers;
using BeeMemoryBank.Core.Interfaces;
using BeeMemoryBank.Core.Models;
using BeeMemoryBank.Core.Services;
using BeeMemoryBank.Crypto;
using BeeMemoryBank.Infrastructure.AutoUnlock;
using BeeMemoryBank.Storage.Sqlite;
using BeeMemoryBank.Sync;
using Dapper;
using Microsoft.Extensions.DependencyInjection;

namespace BeeMemoryBank.Integration.Tests;

/// <summary>What a removal must not leave behind for the person who left, nor lose for those who stay.</summary>
[Collection(HeavyOperationCollection.Name)]
public class RemovalLeftoversTests
{
    private static async Task<T> OnAsync<T>(BmbWebApplicationFactory node, Func<IServiceProvider, Task<T>> work)
    {
        using var scope = node.Services.CreateScope();
        return await work(scope.ServiceProvider);
    }

    private static Task ExecuteAsync(BmbWebApplicationFactory node, string sql, object? args = null) => OnAsync(node, async sp =>
    {
        using var conn = sp.GetRequiredService<IDbConnectionFactory>().CreateConnection();
        return await conn.ExecuteAsync(sql, args);
    });

    [Fact]
    public async Task One_unreadable_row_does_not_take_the_list_of_removals_with_it()
    {
        await using var stand = await OffboardingStand.CreateAsync();
        var id = await stand.StartRemovalAsync();
        // A closed removal without node ids (a demotion recorded by hand), and a row nothing can name.
        const string insert = @"INSERT INTO tbl_offboarding (process_id, person_id, accounts_node_id, driver_node_id, target, step, started_at,
                updated_at, closed_at, outcome) VALUES (@p, @person, '', '', 'demote', 6, @now, @now, @now, 'demoted')";
        var recorded = Guid.NewGuid();
        var now = DateTime.UtcNow.ToString("O");
        await ExecuteAsync(stand.Accounts, insert, new { p = recorded.ToString("D"), person = Guid.NewGuid().ToString("D"), now });
        await ExecuteAsync(stand.Accounts, insert, new { p = "not-an-id", person = "nor-this", now });

        var list = await stand.Service().ListAsync();

        list.Select(v => v.ProcessId).Should().BeEquivalentTo([id, recorded]);
    }

    /// <summary>Only a key change made for this removal is its step: another re-key proves nothing about when or why the node changed its key.</summary>
    [Fact]
    public async Task S1_is_not_done_by_a_key_change_made_for_another_reason()
    {
        await using var stand = await RemovalWiringTests.RealStandAsync();
        var id = await stand.StartRemovalAsync();
        await stand.Service().AdvanceAsync(id);
        await RemovalWiringTests.ExchangeAsync(stand.Shared!, stand.Accounts);
        // The shared node has its row of the step (a pass that could not re-key yet leaves it), and then gets a new key for some other reason.
        await ExecuteAsync(stand.Shared!,
            "INSERT OR IGNORE INTO tbl_offboarding_node (process_id, node_id, step, state, baseline) VALUES (@p, @n, 1, 'waiting', @b)",
            new { p = id.ToString("D"), n = stand.SharedId.ToString("D"), b = await RemovalWiringTests.FingerprintAsync(stand.Shared!) });
        await OnAsync(stand.Shared!, sp => sp.GetRequiredService<NodeIdentityRekeyService>().RekeyAsync("rotation by hand", "admin"));
        await RemovalWiringTests.ExchangeAsync(stand.Shared!, stand.Accounts);
        await stand.Service().AdvanceAsync(id);

        (await stand.ViewAsync(id)).Steps[1].Waits.Single(w => w.NodeId == stand.SharedId).State.Should().Be("waiting");

        await stand.Service(stand.Shared).ServeRekeyRequestsAsync(id);
        (await RemovalWiringTests.RotationReasonsAsync(stand.Shared!, stand.SharedId)).Should().Contain(EventApplier.RemovalRekeyReason(id));
        await RemovalWiringTests.ExchangeAsync(stand.Shared!, stand.Accounts);
        await stand.Service().AdvanceAsync(id);
        (await stand.ViewAsync(id)).Steps[1].State.Should().Be("done");
    }

    /// <summary>A removal driven by the accounts node, whose shared server has just changed its identity key for it, and that change has arrived.</summary>
    private static async Task<(OffboardingStand Stand, Guid Id)> SharedServerRekeyedAsync()
    {
        var stand = await RemovalWiringTests.RealStandAsync();
        var id = await stand.StartRemovalAsync();
        await stand.Service().AdvanceAsync(id);
        await RemovalWiringTests.ExchangeAsync(stand.Shared!, stand.Accounts);
        await stand.Service(stand.Shared).ServeRekeyRequestsAsync(id);
        await RemovalWiringTests.ExchangeAsync(stand.Shared!, stand.Accounts);
        return (stand, id);
    }

    private static Task CompactKeyChangesAwayAsync(BmbWebApplicationFactory node) =>
        ExecuteAsync(node, "DELETE FROM tbl_event WHERE event_type = 'node_key_rotated'");

    /// <summary>The event that says why a key changed goes with a compaction; what it said stays with the key history.</summary>
    [Fact]
    public async Task S1_is_confirmed_after_the_rotation_event_was_compacted_away()
    {
        var (stand, id) = await SharedServerRekeyedAsync();
        await using var _ = stand;
        await CompactKeyChangesAwayAsync(stand.Accounts);

        await stand.Service().AdvanceAsync(id);

        (await stand.ViewAsync(id)).Steps[1].State.Should().Be("done");
    }

    /// <summary>A record without a reason (from a snapshot, or written by an earlier release): the step says so, asks again, and the new change counts.</summary>
    [Fact]
    public async Task S1_asks_again_for_a_key_change_nothing_explains_and_says_so()
    {
        var (stand, id) = await SharedServerRekeyedAsync();
        await using var _ = stand;
        await CompactKeyChangesAwayAsync(stand.Accounts);
        await ExecuteAsync(stand.Accounts, "UPDATE tbl_node_key_history SET reason = NULL");

        await stand.Service().AdvanceAsync(id);
        var waiting = (await stand.ViewAsync(id)).Steps[1].Waits.Single(w => w.NodeId == stand.SharedId);
        waiting.State.Should().Be("waiting");
        waiting.Why.Should().Contain("nothing on this node says it was changed for this removal");

        await RemovalWiringTests.ExchangeAsync(stand.Shared!, stand.Accounts);
        await stand.Service(stand.Shared).ServeRekeyRequestsAsync(id);
        await RemovalWiringTests.ExchangeAsync(stand.Shared!, stand.Accounts);
        await stand.Service().AdvanceAsync(id);

        (await stand.ViewAsync(id)).Steps[1].State.Should().Be("done");
        (await RemovalWiringTests.RotationReasonsAsync(stand.Shared!, stand.SharedId)).Should().HaveCount(2, "it changed its key once more, and only once");
        await stand.Service(stand.Shared).ServeRekeyRequestsAsync(id);
        (await RemovalWiringTests.RotationReasonsAsync(stand.Shared!, stand.SharedId)).Should().HaveCount(2);
    }

    /// <summary>Two different new keys were announced for a node: which one is genuine is not known, so neither is waited past nor sealed to.</summary>
    [Fact]
    public async Task S1_waits_while_a_node_that_would_get_the_new_key_is_in_an_identity_conflict()
    {
        await using var stand = await OffboardingStand.CreateAsync(shared: true);
        await RecordConflictAsync(stand.Accounts, stand.SharedId);
        var id = await stand.StartRemovalAsync();
        stand.RekeyNode(stand.AccountsId);
        stand.RekeyNode(stand.SharedId);
        await stand.Service().AdvanceAsync(id);

        var view = await stand.ViewAsync(id);
        view.Steps[1].State.Should().NotBe("done");
        view.Steps[1].Sentence.Should().Contain("Shared server").And.Contain("identity conflict");

        await ExecuteAsync(stand.Accounts, "UPDATE tbl_node_key_conflict SET settled_event_id = @e, settled_at = @now",
            new { e = Guid.NewGuid().ToString("D"), now = DateTime.UtcNow.ToString("O") });
        await stand.Service().AdvanceAsync(id);
        (await stand.ViewAsync(id)).Steps[1].State.Should().Be("done");
    }

    /// <summary>Who set a password is kept with the account, whatever becomes of the audit log.</summary>
    [Fact]
    public async Task The_account_remembers_who_set_its_password()
    {
        await using var stand = await OffboardingStand.CreateAsync();
        using var leaver = OffboardingStand.ClientAs(stand.Accounts, stand.LeaverId);
        var created = await leaver.PostAsJsonAsync("/api/users",
            new { username = "scanner", displayName = "Scanner", password = "Scanner-Pass-1", role = "user", passwordHint = "hint of it", chatAccess = true });
        created.EnsureSuccessStatusCode();
        var id = (await OnAsync(stand.Accounts, sp => sp.GetRequiredService<IUserRepository>().GetByUsernameAsync("scanner")))!.Id;
        Task<string> SetterAsync() => OnAsync(stand.Accounts, async sp =>
        {
            using var conn = sp.GetRequiredService<IDbConnectionFactory>().CreateConnection();
            return (await conn.ExecuteScalarAsync<string>("SELECT password_set_by FROM tbl_user WHERE id = @id", new { id }))!;
        });
        (await SetterAsync()).Should().Be(stand.LeaverPersonId.ToString("D"), "the administrator who made the account chose its password");

        await OnAsync(stand.Accounts, async sp =>
        {
            await sp.GetRequiredService<UserService>().ChangePasswordAsync(id, "Scanner-Pass-1", "Own-Password-1");
            return 0;
        });
        (await SetterAsync()).Should().BeEmpty("the person chose it themselves");

        (await leaver.PostAsJsonAsync($"/api/users/{id}/change-password", new { newPassword = "Reset-By-Lee-1", passwordHint = "hint of it" }))
            .EnsureSuccessStatusCode();
        (await SetterAsync()).Should().Be(stand.LeaverPersonId.ToString("D"));
    }

    // ── the check of every shared server before the master key changes ──────────────────────────────────────────

    private static Task<long> RotationsAsync(BmbWebApplicationFactory node) => OnAsync(node, async sp =>
    {
        using var conn = sp.GetRequiredService<IDbConnectionFactory>().CreateConnection();
        return await conn.ExecuteScalarAsync<long>("SELECT COUNT(*) FROM tbl_event WHERE event_type = @t", new { t = EventTypes.DekRotationCommit });
    });

    /// <summary>A removal with one shared server that has its new key and the new list: what is left is the review and the check.</summary>
    private static async Task<(OffboardingStand Stand, Guid Id)> UpToTheCheckAsync()
    {
        var stand = await OffboardingStand.CreateAsync(shared: true);
        var id = await stand.StartRemovalAsync();
        stand.RekeyNode(stand.AccountsId);
        stand.RekeyNode(stand.SharedId);
        stand.SharedDoors.Confirmed[stand.SharedId] = true;
        await stand.Service().AdvanceAsync(id);
        return (stand, id);
    }

    [Fact]
    public async Task The_master_key_does_not_change_before_every_shared_server_is_checked()
    {
        var (stand, id) = await UpToTheCheckAsync();
        await using var _ = stand;
        await stand.AcceptReviewAsync(id);

        (await RotationsAsync(stand.Accounts)).Should().Be(0, "nobody has looked at the shared server");
        var view = await stand.ViewAsync(id);
        view.NeedsPassword.Should().BeFalse("the password is not what is missing");
        var server = view.Servers.Should().ContainSingle().Subject;
        (server.NodeId, server.State, server.CanConfirm).Should().Be((stand.SharedId, OffboardingServerStates.Waiting, true));

        var wrong = () => stand.Service().ConfirmServerAsync(id, stand.SharedId, "another-fingerprint", stand.AdminId);
        (await wrong.Should().ThrowAsync<OffboardingRefusedException>()).Which.Message.Should().Contain("not the identity key");
        (await RotationsAsync(stand.Accounts)).Should().Be(0);

        await stand.ConfirmServersAsync(id);
        (await RotationsAsync(stand.Accounts)).Should().Be(1);
        (await stand.ViewAsync(id)).Servers.Single().State.Should().Be(OffboardingServerStates.Clean);
    }

    [Fact]
    public async Task A_server_whose_key_changed_after_its_check_gets_no_new_key_until_it_is_checked_again()
    {
        var (stand, id) = await UpToTheCheckAsync();
        await using var _ = stand;
        await stand.ConfirmServersAsync(id);
        stand.RekeyNode(stand.SharedId);   // another key is announced for the server between the check and the change of the master key
        await stand.AcceptReviewAsync(id);

        (await RotationsAsync(stand.Accounts)).Should().Be(0);
        (await stand.ViewAsync(id)).Servers.Single().State.Should().Be(OffboardingServerStates.Changed);

        await stand.ConfirmServersAsync(id);
        (await RotationsAsync(stand.Accounts)).Should().Be(1);
    }

    [Fact]
    public async Task An_identity_conflict_found_after_the_check_stops_the_change_of_the_master_key()
    {
        var (stand, id) = await UpToTheCheckAsync();
        await using var _ = stand;
        await stand.ConfirmServersAsync(id);
        await RecordConflictAsync(stand.Accounts, stand.SharedId);
        await stand.AcceptReviewAsync(id);

        (await RotationsAsync(stand.Accounts)).Should().Be(0);

        await ExecuteAsync(stand.Accounts, "UPDATE tbl_node_key_conflict SET settled_event_id = @e, settled_at = @now",
            new { e = Guid.NewGuid().ToString("D"), now = DateTime.UtcNow.ToString("O") });
        await stand.Service().AdvanceAsync(id);
        (await RotationsAsync(stand.Accounts)).Should().Be(1);
    }

    /// <summary>
    /// Somebody who holds a copy of a shared server's identity seed announces a new key of their own as that server, before the server's own. Every
    /// automatic sign of step 2 can be produced with that key; the fingerprint read on the server itself cannot.
    /// </summary>
    [Fact]
    public async Task A_key_substituted_with_a_stolen_seed_before_the_first_step_is_caught_at_the_check()
    {
        await using var stand = await RemovalWiringTests.RealStandAsync();
        var stolen = await RemovalWiringTests.SeedAsync(stand.Shared!);
        var genuine = await RemovalWiringTests.IdentityAsync(stand.Shared!);
        var id = await stand.StartRemovalAsync();
        await stand.Service().AdvanceAsync(id);

        var (_, thiefSeed) = Ed25519Signer.GenerateKeyPair();
        var (forged, _) = NodeKeyRotationEvents.Rotation(stand.SharedId, genuine.Ed25519PublicKey, bytes => Ed25519Signer.Sign(stolen, bytes), thiefSeed,
            1, 1_000_000, 0, [], EventApplier.RemovalRekeyReason(id), SyncProtocolVersion.Current, "Shared server");
        await OnAsync(stand.Accounts, sp => sp.GetRequiredService<EventApplier>().ApplyAsync(forged));
        await stand.Service().AdvanceAsync(id);
        (await stand.ViewAsync(id)).Steps[1].State.Should().Be("done", "the accounts node cannot tell the forged key change from the server's own");
        // ... and the server's report of the new list is as easily signed with that key.
        await ExecuteAsync(stand.Accounts, "UPDATE tbl_offboarding_node SET state = 'confirmed' WHERE step = 2 AND node_id = @n COLLATE NOCASE",
            new { n = stand.SharedId.ToString("D") });

        var check = () => stand.Service().ConfirmServerAsync(id, stand.SharedId,
            NodeStateDraft.IdentityFingerprint(genuine.Ed25519PublicKey), stand.AdminId);
        (await check.Should().ThrowAsync<OffboardingRefusedException>()).Which.Message.Should().Contain("somebody else may be signing as this server");
        await stand.AcceptReviewAsync(id);
        (await RotationsAsync(stand.Accounts)).Should().Be(0, "the new master key is sealed to nobody before the server is checked");
    }

    // ── a device or a door removed after the master key changed ─────────────────────────────────────────────────

    /// <summary>A removal whose new master key is made and which waits for another superadmin's device to report it.</summary>
    private static async Task<(OffboardingStand Stand, Guid Id, string Device)> RotatedAndWaitingAsync()
    {
        var stand = await OffboardingStand.CreateAsync(othersDevice: true);
        var id = await stand.StartRemovalAsync();
        stand.RekeyNode(stand.AccountsId);
        await stand.AcceptReviewAsync(id);
        var view = await stand.ViewAsync(id);
        view.Step.Should().Be(OffboardingSteps.Rotate);
        var item = view.Review.Single(i => i.Id == $"device:{stand.OthersDeviceId:D}");
        item.Decision.Should().Be("keep");
        return (stand, id, item.Id);
    }

    [Fact]
    public async Task A_device_removed_after_the_master_key_changed_makes_it_change_again()
    {
        var (stand, id, device) = await RotatedAndWaitingAsync();
        await using var _ = stand;
        (await RotationsAsync(stand.Accounts)).Should().Be(1);

        // "keep" turned into "remove" after the review was done.
        await stand.Service().ResolveReviewAsync(id, [new OffboardingDecision(device, "remove")], acceptDefaults: false, stand.AdminId);

        (await OnAsync(stand.Accounts, sp => sp.GetRequiredService<IWhitelistRepository>().GetByNodeIdAsync(stand.OthersDeviceId)))
            .Should().BeNull("the decision is carried out, not only recorded");
        var view = await stand.ViewAsync(id);
        view.Open.Should().BeTrue("the removed device holds the master key everybody else goes on using");
        view.NeedsPassword.Should().BeTrue();

        await stand.Service().ContinueAsync(id, OffboardingStand.AdminPassword, stand.AdminId);
        (await RotationsAsync(stand.Accounts)).Should().Be(2);
        (await stand.ViewAsync(id)).Open.Should().BeFalse();
    }

    /// <summary>A node the new key was sealed to holds it, however it leaves the network afterwards: the key is changed once more.</summary>
    [Theory]
    [InlineData("the button of the removal")]
    [InlineData("the Devices page")]
    public async Task A_node_revoked_while_the_new_key_waits_for_it_makes_the_key_change_again(string how)
    {
        var (stand, id, _) = await RotatedAndWaitingAsync();
        await using var __ = stand;

        if (how == "the button of the removal")
            await stand.Service().RevokeNodeAsync(id, stand.OthersDeviceId, stand.AdminId);
        else
        {
            using var admin = OffboardingStand.ClientAs(stand.Accounts, stand.AdminId);
            await OkAsync(admin.DeleteAsync($"/api/whitelist/{stand.OthersDeviceId}"));
        }
        await stand.Service().AdvanceAsync(id);

        var view = await stand.ViewAsync(id);
        view.Open.Should().BeTrue("the revoked node holds the master key everybody else goes on using");
        view.NeedsPassword.Should().BeTrue();

        await stand.Service().ContinueAsync(id, OffboardingStand.AdminPassword, stand.AdminId);
        (await RotationsAsync(stand.Accounts)).Should().Be(2);
        (await stand.ViewAsync(id)).Open.Should().BeFalse("nothing that holds the newest key is waited for any more");
    }

    /// <summary>
    /// A removal started by release 2.12.0 kept no list of who was sent the new key, and the event that said so may be compacted away by now: the
    /// nodes its key step waits for stand in for it.
    /// </summary>
    [Fact]
    public async Task A_removal_of_an_earlier_release_whose_commit_was_compacted_away_still_changes_the_key_again()
    {
        var (stand, id, _) = await RotatedAndWaitingAsync();
        await using var __ = stand;
        await ExecuteAsync(stand.Accounts, "UPDATE tbl_offboarding SET state_json = json_remove(state_json, '$.sealedTo')");
        await ExecuteAsync(stand.Accounts, "DELETE FROM tbl_event WHERE event_type = @t", new { t = EventTypes.DekRotationCommit });

        await stand.Service().RevokeNodeAsync(id, stand.OthersDeviceId, stand.AdminId);
        await stand.Service().AdvanceAsync(id);

        var view = await stand.ViewAsync(id);
        view.Open.Should().BeTrue("the revoked node may hold the master key everybody else goes on using");
        view.NeedsPassword.Should().BeTrue();
        await stand.Service().ContinueAsync(id, OffboardingStand.AdminPassword, stand.AdminId);
        (await RotationsAsync(stand.Accounts)).Should().Be(1, "the new one; the first was compacted away");
        (await stand.ViewAsync(id)).Open.Should().BeFalse();
    }

    // ── "start unlocked after a restart" ────────────────────────────────────────────────────────────────────────

    /// <summary>The door of a server that starts unlocked is sealed again to the new key; a copy of its key file must not go with it.</summary>
    [Fact]
    public async Task The_secret_of_a_server_that_starts_unlocked_is_new_after_the_removal()
    {
        await using var stand = await OffboardingStand.CreateAsync(serverAccounts: true);
        var server = stand.Accounts.Services.GetRequiredService<ServerAutoUnlockService>();
        await server.EnableAsync();
        var copied = await File.ReadAllBytesAsync(server.NodeKeyFilePath);

        var id = await stand.StartRemovalAsync();
        stand.RekeyNode(stand.AccountsId);
        await stand.AcceptReviewAsync(id);

        var item = (await stand.ViewAsync(id)).Review.Single(i => i.Kind == "start-unlocked");
        (item.DefaultRemove, item.Decision).Should().Be((false, "keep"), "the node writes the new secret itself");
        (await stand.ViewAsync(id)).Open.Should().BeFalse();
        (await File.ReadAllBytesAsync(server.NodeKeyFilePath)).Should().NotEqual(copied);
        (await server.GetStatusAsync()).Enabled.Should().BeTrue("the server still starts unlocked for those who stay");

        stand.Accounts.Services.GetRequiredService<SessionService>().Lock();
        (await OnAsync(stand.Accounts, sp => server.RunAtStartAsync(sp.GetRequiredService<INodeIdentityRepository>())))
            .Should().Be(ServerAutoUnlockStartOutcome.Unlocked);
    }

    // ── what the person left in place: providers, passwords, access ─────────────────────────────────────────────

    private static async Task<HttpResponseMessage> OkAsync(Task<HttpResponseMessage> call)
    {
        var response = await call;
        response.IsSuccessStatusCode.Should().BeTrue(await response.Content.ReadAsStringAsync());
        return response;
    }

    private static Task<User?> FindAsync(BmbWebApplicationFactory node, string username) =>
        OnAsync(node, sp => sp.GetRequiredService<IUserRepository>().GetByUsernameAsync(username));

    private static Task<bool> SignsInAsync(BmbWebApplicationFactory node, string username, string password) =>
        OnAsync(node, async sp => await sp.GetRequiredService<UserService>().AuthenticateAsync(username, password) is not null);

    [Fact]
    public async Task The_review_shows_the_providers_passwords_and_access_the_person_left_and_takes_them_back()
    {
        await using var stand = await OffboardingStand.CreateAsync();
        using var leaver = OffboardingStand.ClientAs(stand.Accounts, stand.LeaverId);
        using var admin = OffboardingStand.ClientAs(stand.Accounts, stand.AdminId);
        // The administrator makes an account; the leaver later sets its password and widens what it sees.
        await OkAsync(admin.PostAsJsonAsync("/api/users",
            new { username = "clerk", displayName = "Clerk", password = "Clerk-Password-1", role = "user", passwordHint = "hint of it", chatAccess = true }));
        var clerk = (await FindAsync(stand.Accounts, "clerk"))!;
        await OkAsync(leaver.PostAsJsonAsync($"/api/users/{clerk.Id}/change-password", new { newPassword = "Set-By-Lee-1", passwordHint = "hint of it" }));
        await OkAsync(leaver.PostAsJsonAsync($"/api/restrictions/user/{clerk.Id}/access", new { accessMode = "all" }));
        var provider = await (await OkAsync(leaver.PostAsJsonAsync("/api/chat/providers",
            new { name = "Company LLM", baseUrl = "https://llm.example.com/v1", protocol = "openai-chat" }))).Content.ReadFromJsonAsync<System.Text.Json.JsonElement>();
        var providerId = provider.GetProperty("id").GetGuid();
        await OkAsync(leaver.PostAsJsonAsync($"/api/chat/providers/{providerId}/approve", new { host = "llm.example.com" }));

        var id = await stand.StartRemovalAsync();
        stand.RekeyNode(stand.AccountsId);

        var review = (await stand.ViewAsync(id)).Review;
        var approved = review.Single(i => i.Id == $"ai-provider:{providerId:D}");
        (approved.DefaultRemove, approved.Label.Contains("llm.example.com")).Should().Be((true, true));
        review.Single(i => i.Id == $"password:{clerk.Id}").DefaultRemove.Should().BeTrue();
        var access = review.Single(i => i.Id == $"access:user:{clerk.Id}");
        access.Why.Should().Contain("whole vault");
        OffboardingService.NeedsOwnDecision(access).Should().BeTrue("somebody has to look at it");

        var remove = () => stand.Service().ResolveReviewAsync(id, [new OffboardingDecision(access.Id, "remove")], acceptDefaults: false, stand.AdminId);
        (await remove.Should().ThrowAsync<OffboardingRefusedException>()).Which.Message.Should().Contain("Users page");

        await stand.AcceptReviewAsync(id);
        (await OnAsync(stand.Accounts, async sp => (await sp.GetRequiredService<ChatProviderRepository>().GetAsync(providerId))!))
            .ApprovedAt.Should().BeNull("its approval is withdrawn");
        (await SignsInAsync(stand.Accounts, "clerk", "Set-By-Lee-1")).Should().BeFalse("a new password is needed");
        (await stand.ViewAsync(id)).Review.Single(i => i.Id == access.Id).Decision.Should().BeNull("it is never decided by default");

        await stand.Service().ResolveReviewAsync(id, [new OffboardingDecision(access.Id, "keep")], acceptDefaults: false, stand.AdminId);
        (await stand.ViewAsync(id)).Open.Should().BeFalse();

        await OkAsync(admin.PostAsJsonAsync($"/api/users/{clerk.Id}/change-password", new { newPassword = "New-Password-1", passwordHint = "hint of it" }));
        (await SignsInAsync(stand.Accounts, "clerk", "New-Password-1")).Should().BeTrue("the account itself stays");
    }

    /// <summary>Whoever set an account's password could sign in as it and make agents: stopping the password stops those too.</summary>
    [Fact]
    public async Task Removing_a_password_also_stops_the_AI_agents_of_that_account()
    {
        await using var stand = await OffboardingStand.CreateAsync();
        var clerk = await OnAsync(stand.Accounts, sp => sp.GetRequiredService<UserService>()
            .CreateUserAsync("clerk", "Clerk", "Clerk-Password-1", UserRoles.User, passwordHint: "hint of it"));
        using var leaver = OffboardingStand.ClientAs(stand.Accounts, stand.LeaverId);
        await OkAsync(leaver.PostAsJsonAsync($"/api/users/{clerk.Id}/change-password", new { newPassword = "Set-By-Lee-1", passwordHint = "hint of it" }));
        using var asClerk = OffboardingStand.ClientAs(stand.Accounts, clerk.Id);
        await OkAsync(asClerk.PostAsJsonAsync("/api/agents", new { name = "scanner" }));
        var id = await stand.StartRemovalAsync();
        stand.RekeyNode(stand.AccountsId);

        (await stand.ViewAsync(id)).Review.Single(i => i.Id == $"password:{clerk.Id}").Why.Should().Contain("AI agent").And.Contain("scanner");
        await stand.AcceptReviewAsync(id);

        (await OnAsync(stand.Accounts, sp => sp.GetRequiredService<IAgentRepository>().CountByOwnerAsync(clerk.Id))).Should().Be(0);
    }

    /// <summary>A provider the organisation keeps is the deciding administrator's from then on: nothing later takes it for the leaver's.</summary>
    [Fact]
    public async Task A_provider_that_is_kept_passes_to_the_administrator_who_kept_it()
    {
        await using var stand = await OffboardingStand.CreateAsync();
        using var leaver = OffboardingStand.ClientAs(stand.Accounts, stand.LeaverId);
        var provider = await (await OkAsync(leaver.PostAsJsonAsync("/api/chat/providers",
            new { name = "Company LLM", baseUrl = "https://llm.example.com/v1", protocol = "openai-chat" }))).Content.ReadFromJsonAsync<System.Text.Json.JsonElement>();
        var providerId = provider.GetProperty("id").GetGuid();
        await OkAsync(leaver.PostAsJsonAsync($"/api/chat/providers/{providerId}/approve", new { host = "llm.example.com" }));
        var id = await stand.StartRemovalAsync();
        stand.RekeyNode(stand.AccountsId);
        await stand.Service().ResolveReviewAsync(id, [new OffboardingDecision($"ai-provider:{providerId:D}", "keep", "It is our own gateway.")],
            acceptDefaults: true, stand.AdminId);
        (await stand.ViewAsync(id)).Open.Should().BeFalse();

        var kept = await OnAsync(stand.Accounts, async sp => (await sp.GetRequiredService<ChatProviderRepository>().GetAsync(providerId))!);
        kept.ApprovedAt.Should().NotBeNull();
        kept.ApprovedBy.Should().Be(stand.AdminId);
    }

    /// <summary>What an administrator looks through on a server: its fingerprint, and what the leaver set, approved and changed.</summary>
    [Fact]
    public async Task The_server_check_shows_the_fingerprint_and_what_the_leaver_left()
    {
        await using var stand = await OffboardingStand.CreateAsync();
        var clerk = await OnAsync(stand.Accounts, sp => sp.GetRequiredService<UserService>()
            .CreateUserAsync("clerk", "Clerk", "Clerk-Password-1", UserRoles.User, passwordHint: "hint of it"));
        using var leaver = OffboardingStand.ClientAs(stand.Accounts, stand.LeaverId);
        await OkAsync(leaver.PostAsJsonAsync($"/api/users/{clerk.Id}/change-password", new { newPassword = "Set-By-Lee-1", passwordHint = "hint of it" }));
        await OkAsync(leaver.PostAsJsonAsync($"/api/restrictions/user/{clerk.Id}/access", new { accessMode = "all" }));
        var provider = await (await OkAsync(leaver.PostAsJsonAsync("/api/chat/providers",
            new { name = "Company LLM", baseUrl = "https://llm.example.com/v1", protocol = "openai-chat" }))).Content.ReadFromJsonAsync<System.Text.Json.JsonElement>();
        await OkAsync(leaver.PostAsJsonAsync($"/api/chat/providers/{provider.GetProperty("id").GetGuid()}/approve", new { host = "llm.example.com" }));
        await stand.StartRemovalAsync();
        // Open invitations: one made by the administrator who looks, one by the leaver (as on a server where their removal closed nothing).
        foreach (var (label, maker) in new[] { ("From the administrator", stand.AdminId), ("From the leaver", stand.LeaverId) })
            await OnAsync(stand.Accounts, sp => sp.GetRequiredService<IBlindInviteRepository>().TryInsertAsync(new BlindInviteRecord
            {
                InviteId = Guid.NewGuid().ToString("N"), SecretHash = label, Label = label, SourceName = "s", Address = "https://hub.test", Trust = "auto",
                CreatedBy = maker.ToString(System.Globalization.CultureInfo.InvariantCulture), CreatedAt = DateTime.UtcNow,
                ExpiresAt = DateTime.UtcNow.AddHours(1),
            }, DateTime.UtcNow, 20));

        using var admin = OffboardingStand.ClientAs(stand.Accounts, stand.AdminId);
        var report = (await (await OkAsync(admin.GetAsync("/api/offboarding/server-check"))).Content.ReadFromJsonAsync<ServerCheckView>())!;

        report.Fingerprint.Should().Be(NodeKeyTransition.Fingerprint(
            (await OnAsync(stand.Accounts, sp => sp.GetRequiredService<INodeIdentityRepository>().GetAsync()))!.Ed25519PublicKey));
        ServerCheckItem One(string section, string about) => report.Sections.Single(s => s.Key == section).Items.Single(i => i.Label.Contains(about));
        One("accounts", "clerk").Should().Match<ServerCheckItem>(i => i.Attention && i.Note.Contains("password was set by a person who is no longer here"));
        One("ai-providers", "llm.example.com").Should().Match<ServerCheckItem>(i => i.Attention && i.Note.Contains("no longer here"));
        One("invitations", "From the administrator").Should().Match<ServerCheckItem>(i => !i.Attention && i.Note.Contains("admin"));
        One("invitations", "From the leaver").Should().Match<ServerCheckItem>(i => i.Attention && i.Note.Contains("an account that is gone"));
        One("access", "clerk").Should().Match<ServerCheckItem>(i => i.Attention && i.Note.Contains("whole vault"));

        using var ordinary = OffboardingStand.ClientAs(stand.Accounts, clerk.Id);
        (await ordinary.GetAsync("/api/offboarding/server-check")).StatusCode.Should().Be(System.Net.HttpStatusCode.Forbidden);
    }

    /// <summary>What a node keeps beside the vault about a person goes with them: conversations, their chat choices, their approvals.</summary>
    [Fact]
    public async Task A_removed_person_leaves_no_conversations_or_approvals_behind()
    {
        await using var stand = await OffboardingStand.CreateAsync();
        var node = stand.Accounts;
        var clerk = await OnAsync(node, sp => sp.GetRequiredService<UserService>()
            .CreateUserAsync("clerk", "Clerk", "Clerk-Password-1", UserRoles.User, passwordHint: "hint of it"));
        var demoted = Guid.NewGuid();
        var yesterday = DateTime.UtcNow.AddDays(-1).ToString("o");
        var tomorrow = DateTime.UtcNow.AddDays(1).ToString("o");
        await ChatAsync(node, "INSERT INTO chat_conversation (id, user_id, person_id, title, created_at, updated_at) VALUES (@id, @u, @p, 't', @at, @at)",
            new { id = "clerks", u = clerk.Id, p = clerk.PersonId.ToString("D"), at = yesterday });
        await ChatAsync(node, "INSERT INTO chat_message (id, conversation_id, role, created_at) VALUES ('m1', 'clerks', 'user', @at)", new { at = yesterday });
        await ChatAsync(node, "INSERT INTO chat_conversation (id, user_id, person_id, title, created_at, updated_at) VALUES (@id, 900, @p, 't', @at, @at)",
            new { id = "before", p = demoted.ToString("D"), at = yesterday });
        await ChatAsync(node, "INSERT INTO chat_conversation (id, user_id, person_id, title, created_at, updated_at) VALUES (@id, 900, @p, 't', @at, @at)",
            new { id = "after", p = demoted.ToString("D"), at = tomorrow });
        await ChatAsync(node, "INSERT INTO chat_user_settings (user_id, person_id, auto_approve_writes) VALUES (900, @p, 1)", new { p = demoted.ToString("D") });
        await ChatAsync(node, @"INSERT INTO chat_provider (id, name, protocol, base_url, approved_host, approved_by_person, approved_at, created_at, updated_at)
                                VALUES ('gateway', 'Gateway', 'openai-chat', 'https://llm.example.com/v1', 'llm.example.com', @p, @at, @at, @at)",
            new { p = demoted.ToString("D"), at = yesterday });
        await ExecuteAsync(node, "INSERT INTO tbl_removed_person (person_id, outcome, removed_at, event_id) VALUES (@p, 'demoted', @at, NULL)",
            new { p = demoted.ToString("D"), at = DateTime.UtcNow.ToString("O") });

        await OnAsync(node, async sp => { await sp.GetRequiredService<UserService>().DeleteUserAsync(clerk.Id); return 0; });
        await OnAsync(node, sp => sp.GetRequiredService<IRemovedPersonEnforcer>().EnforceAsync());

        (await ChatListAsync(node, "SELECT id FROM chat_conversation ORDER BY id")).Should().Equal("after");
        (await ChatListAsync(node, "SELECT id FROM chat_message")).Should().BeEmpty();
        (await ChatListAsync(node, "SELECT CAST(user_id AS TEXT) FROM chat_user_settings")).Should().Equal(["900"], "a demoted person keeps the choices they make");
        (await ChatListAsync(node, "SELECT id FROM chat_provider WHERE approved_at IS NOT NULL")).Should().BeEmpty();
    }

    private static Task ChatAsync(BmbWebApplicationFactory node, string sql, object args) => OnAsync(node, async sp =>
    {
        using var conn = sp.GetRequiredService<ChatDbConnectionFactory>().CreateConnection();
        return await conn.ExecuteAsync(sql, args);
    });

    private static Task<List<string>> ChatListAsync(BmbWebApplicationFactory node, string sql) => OnAsync(node, async sp =>
    {
        using var conn = sp.GetRequiredService<ChatDbConnectionFactory>().CreateConnection();
        return (await conn.QueryAsync<string>(sql)).ToList();
    });

    internal static Task RecordConflictAsync(BmbWebApplicationFactory node, Guid peer) => OnAsync(node, async sp =>
    {
        using var conn = sp.GetRequiredService<IDbConnectionFactory>().CreateConnection();
        await NodeKeyHistoryStore.RecordConflictAsync(conn, null, peer, 1, new byte[32], Guid.NewGuid(), new byte[32], Guid.NewGuid(), new byte[32]);
        return 0;
    });
}
