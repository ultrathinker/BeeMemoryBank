using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using BeeMemoryBank.Api.Services;
using BeeMemoryBank.Api.Services.Offboarding;
using BeeMemoryBank.Core.Interfaces;
using BeeMemoryBank.Core.Models;
using BeeMemoryBank.Core.Services;
using BeeMemoryBank.Storage.Sqlite;
using BeeMemoryBank.Sync;
using Dapper;
using Microsoft.Extensions.DependencyInjection;

namespace BeeMemoryBank.Integration.Tests;

/// <summary>
/// "Restore this node only" and what people may see: an account or role limited since the snapshot stays limited, and the rules kept by path
/// come along.
/// </summary>
[Collection(HeavyOperationCollection.Name)]
public sealed class LocalRestoreAccessModeTests : IAsyncLifetime
{
    private const string Password = "localRestorePassword";
    private readonly BmbWebApplicationFactory _factory = new();
    private HttpClient _client = null!;

    public async Task InitializeAsync()
    {
        _client = _factory.CreateClient();
        await _factory.InitializeEncryptedNodeAsync(password: Password);
    }

    public Task DisposeAsync()
    {
        _client.Dispose();
        _factory.Dispose();
        return Task.CompletedTask;
    }

    [Theory]
    [InlineData("user")]
    [InlineData("role")]
    public async Task Limited_since_the_snapshot_stays_limited(string subject)
    {
        var guest = await OpenPersonAsync("guest", subject);
        var work = await FolderAsync("/Work");
        await FolderAsync("/Other");
        var fileName = await SnapshotAsync();
        await RuleAsync(subject, guest, work, "allow");

        await RestoreOkAsync(fileName);

        var access = await AccessAsync(guest);
        access.CanRead("/Work/a").Should().BeTrue("the limit came with its list");
        access.CanRead("/Other/a").Should().BeFalse("the person was limited after the snapshot was taken");
        (await ModeAsync(subject, guest)).Should().Be(AccessModes.Listed);
    }

    [Theory]
    [InlineData("user")]
    [InlineData("role")]
    public async Task A_limit_to_a_folder_the_snapshot_does_not_have_shows_nothing_and_stays_in_the_list(string subject)
    {
        var guest = await OpenPersonAsync("guest", subject);
        await FolderAsync("/Other");
        var fileName = await SnapshotAsync();
        var later = await FolderAsync("/Later");
        await RuleAsync(subject, guest, later, "allow");

        await RestoreOkAsync(fileName);

        var access = await AccessAsync(guest);
        access.CanRead("/Other/a").Should().BeFalse();
        access.CanRead("/Later/a").Should().BeFalse("the restored content has no such folder");
        (await ScalarAsync<long>(
            $"SELECT COUNT(*) FROM {Table(subject)} a JOIN tbl_folder f ON f.id = a.folder_id WHERE f.path = '/Later' AND f.status = 'D'"))
            .Should().Be(1, "the rule is still there to be seen, on a deleted folder of its path");
    }

    [Theory]
    [InlineData("user")]
    [InlineData("role")]
    public async Task Rules_kept_by_path_since_the_snapshot_come_along(string subject)
    {
        var guest = await OpenPersonAsync("guest", subject);
        var gone = await FolderAsync("/Gone");
        var frozen = await FolderAsync("/Frozen");
        var fileName = await SnapshotAsync();
        await KeptAsync(subject, guest, gone, null, "/Gone", "deny", readOnly: false);
        await KeptAsync(subject, guest, frozen, null, "/Frozen", "allow", readOnly: true);

        await RestoreOkAsync(fileName);

        var access = await AccessAsync(guest);
        access.CanRead("/Gone/a").Should().BeFalse("the deny of a deleted folder survives the restore");
        access.CanRead("/Frozen/a").Should().BeTrue();
        access.CanWrite("/Frozen/a").Should().BeFalse("and so does a read-only mark");
        (await KeptPathsAsync(subject, guest)).Should().BeEquivalentTo(["/Gone", "/Frozen"], "the administrator sees them as kept");
    }

    [Theory]
    [InlineData("user")]
    [InlineData("role")]
    public async Task A_kept_read_only_mark_of_a_renamed_folder_also_goes_with_its_restored_content(string subject)
    {
        var guest = await OpenPersonAsync("guest", subject);
        var folder = await FolderAsync("/Old");
        var fileName = await SnapshotAsync();
        await ExecuteAsync("UPDATE tbl_folder SET path = '/New', name = 'New' WHERE id = @folder", new { folder });
        await KeptAsync(subject, guest, Guid.NewGuid(), folder, "/New", "allow", readOnly: true);

        await RestoreOkAsync(fileName);

        var access = await AccessAsync(guest);
        access.CanWrite("/Old/a").Should().BeFalse("the content is under its old path again");
        access.CanWrite("/New/a").Should().BeFalse("what was said of the path stays said");
    }

    [Fact]
    public async Task A_demotion_applied_again_does_not_open_an_account_that_was_limited_after_it()
    {
        var carol = await SuperadminAsync("carol");
        var work = await FolderAsync("/Work");
        await FolderAsync("/Other");
        var fileName = await SnapshotAsync();
        // Demoted to the open role, said out loud; limited later.
        await DemotedAsync(carol, rulesJson: null, allowOpenRole: true);
        await RuleAsync("user", carol, work, "allow");

        await RestoreOkAsync(fileName);

        (await ScalarAsync<string>("SELECT role FROM tbl_user WHERE username = 'carol'")).Should().Be(UserRoles.User, "the demotion was applied again");
        var access = await AccessAsync(carol);
        access.CanRead("/Work/a").Should().BeTrue();
        access.CanRead("/Other/a").Should().BeFalse();
    }

    [Fact]
    public async Task A_demotion_applied_again_gives_the_folders_the_person_has_now_not_those_of_the_day_it_happened()
    {
        var carol = await SuperadminAsync("carol");
        var work = await FolderAsync("/Work");
        var former = await FolderAsync("/Former");
        var inside = await FolderAsync("/Work/Private");
        var fileName = await SnapshotAsync();
        var rules = JsonSerializer.Serialize(new[] { new DemotionFolderRule(work, AclEffect.Allow), new DemotionFolderRule(former, AclEffect.Allow) });
        await DemotedAsync(carol, rules, allowOpenRole: false);
        // Since then /Former was taken away and a part of /Work denied.
        await RuleAsync("user", carol, work, "allow");
        await RuleAsync("user", carol, inside, "deny");

        await RestoreOkAsync(fileName);

        var access = await AccessAsync(carol);
        access.CanRead("/Work/a").Should().BeTrue();
        access.CanRead("/Former/a").Should().BeFalse("it was taken away after the demotion");
        access.CanRead("/Work/Private/a").Should().BeFalse("and this was denied after it");
    }

    // ------------------------------------------------------------ the snapshot says one thing about an account, the node another

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_demotion_applied_again_starts_from_the_rules_of_now_not_rows_left_from_before_the_promotion(bool open)
    {
        var carol = await OpenPersonAsync("carol", "user");
        var work = await FolderAsync("/Work");
        await FolderAsync("/Other");
        var secret = await FolderAsync("/Secret");
        // A rule of her own from before she was promoted: a superadmin's rows stay, and do nothing.
        await RuleAsync("user", carol, secret, "allow");
        await ExecuteAsync("UPDATE tbl_user SET role = 'superadmin', access_mode = 'listed' WHERE id = @Id", new { carol.Id });
        var fileName = await SnapshotAsync();
        // Demoted since: the old rows went, and either a choice of folders was written or the open role was meant.
        await ExecuteAsync("DELETE FROM tbl_folder_acl_entry WHERE user_id = @Id", new { carol.Id });
        await DemotedAsync(carol, open ? null : JsonSerializer.Serialize(new[] { new DemotionFolderRule(work, AclEffect.Allow) }), allowOpenRole: open);
        if (!open) await RuleAsync("user", carol, work, "allow");

        var (_, after) = await AcrossRestoreAsync(carol, fileName);

        after.Should().BeEquivalentTo(open ? Probes : ["/Work/a"]);
    }

    [Fact]
    public async Task A_superadmin_demoted_without_a_removal_does_not_come_back_as_a_superadmin()
    {
        var carol = await SuperadminAsync("carol");
        var work = await FolderAsync("/Work");
        await FolderAsync("/Other");
        var fileName = await SnapshotAsync();
        await InScopeAsync(async sp =>
        {
            await sp.GetRequiredService<UserService>().DemoteSuperadminAsync(carol.Id, UserRoles.User, [new DemotionFolderRule(work, AclEffect.Allow)]);
            return 0;
        });

        var (_, after) = await AcrossRestoreAsync(carol, fileName);

        after.Should().BeEquivalentTo(["/Work/a"]);
        (await ScalarAsync<long>("SELECT COUNT(*) FROM tbl_user WHERE username = 'carol' AND role = 'user' AND key_slot_id IS NULL"))
            .Should().Be(1, "no door of the vault either");

        // The demotion is on record as a closed removal of this (re-identified) node, and the list of removals can be read.
        var self = await InScopeAsync(async sp => (await sp.GetRequiredService<INodeIdentityRepository>().GetAsync())!.NodeId);
        var listed = await InScopeAsync(sp => sp.GetRequiredService<OffboardingService>().ListAsync());
        listed.Should().ContainSingle().Which.DrivenHere.Should().BeTrue();
        (await ScalarAsync<long>(
            "SELECT COUNT(*) FROM tbl_offboarding WHERE accounts_node_id = @n COLLATE NOCASE AND driver_node_id = @n COLLATE NOCASE",
            new { n = self.ToString("D") })).Should().Be(1);
    }

    [Fact]
    public async Task An_account_deleted_since_the_snapshot_stays_deleted()
    {
        var bob = await OpenPersonAsync("bob", "user");
        await FolderAsync("/Work");
        var fileName = await SnapshotAsync();
        await InScopeAsync(async sp =>
        {
            await sp.GetRequiredService<UserService>().DeleteUserAsync(bob.Id);
            return 0;
        });

        var (_, after) = await AcrossRestoreAsync(bob, fileName);

        after.Should().BeEmpty();
        (await _client.PostAsJsonAsync("/api/session/login", new { username = "bob", password = "Person-Password-1" }))
            .StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task A_promotion_since_the_snapshot_is_not_carried_and_shows_nothing_more()
    {
        var guest = await OpenPersonAsync("guest", "user");
        var work = await FolderAsync("/Work");
        await FolderAsync("/Other");
        await RuleAsync("user", guest, work, "allow");
        var fileName = await SnapshotAsync();
        await ExecuteAsync("UPDATE tbl_user SET role = 'superadmin' WHERE id = @Id", new { guest.Id });

        var (_, after) = await AcrossRestoreAsync(guest, fileName);

        after.Should().BeEquivalentTo(["/Work/a"]);
    }

    [Theory]
    [InlineData("to a listed role")]
    [InlineData("from a listed role")]
    [InlineData("to a role made since")]
    [InlineData("to a role deleted and made again")]
    public async Task Moved_between_roles_since_the_snapshot_a_person_sees_no_more_than_before_the_restore(string move)
    {
        var work = await FolderAsync("/Work");
        await FolderAsync("/Other");
        var secret = await FolderAsync("/Secret");
        var guest = await OpenPersonAsync("guest", "user");
        if (move == "to a listed role") await RoleAsync("auditors", RoleBasePolicy.Closed, work);
        if (move == "from a listed role")
        {
            await RoleAsync("team", RoleBasePolicy.Closed, secret);
            await MoveAsync(guest, "team");
        }
        if (move == "to a role deleted and made again")
        {
            await RoleAsync("team", RoleBasePolicy.Closed, secret);
            await MoveAsync(guest, "team");
        }
        var fileName = await SnapshotAsync();

        switch (move)
        {
            case "to a listed role": await MoveAsync(guest, "auditors"); break;
            case "from a listed role": await MoveAsync(guest, UserRoles.User); break;
            case "to a role made since":
                await RoleAsync("auditors", RoleBasePolicy.Closed, work);
                await MoveAsync(guest, "auditors");
                break;
            default:
                await MoveAsync(guest, UserRoles.User);
                await InScopeAsync(async sp =>
                {
                    await sp.GetRequiredService<RoleService>().DeleteAsync("team");
                    return 0;
                });
                await RoleAsync("team", RoleBasePolicy.Closed, work);
                await MoveAsync(guest, "team");
                break;
        }

        var (before, after) = await AcrossRestoreAsync(guest, fileName);

        after.Should().BeEquivalentTo(before, "the role the person has now, and what it lists now, are what counts");
    }

    [Fact]
    public async Task The_same_person_under_another_account_number_is_limited_all_the_same()
    {
        var guest = await OpenPersonAsync("guest", "user");
        var work = await FolderAsync("/Work");
        await FolderAsync("/Other");
        var fileName = await SnapshotAsync();
        await ExecuteAsync("UPDATE tbl_user SET id = 500 WHERE id = @Id", new { guest.Id });
        await ExecuteAsync(
            "INSERT INTO tbl_folder_acl_entry (user_id, folder_id, effect, created_at) VALUES (500, @work, 'allow', '2026-02-01T00:00:00Z')",
            new { work });

        var (_, after) = await AcrossRestoreAsync(guest, fileName);

        after.Should().BeEquivalentTo(["/Work/a"]);
    }

    private static readonly string[] Probes = ["/Work/a", "/Other/a", "/Secret/a"];

    /// <summary>Which of the probe paths this person sees: none when the account is gone, all of them for a superadmin.</summary>
    private async Task<List<string>> VisibleAsync(User person)
    {
        var account = await InScopeAsync(async sp =>
        {
            using var c = sp.GetRequiredService<IDbConnectionFactory>().CreateConnection();
            return await c.QuerySingleOrDefaultAsync<(long Id, string Role)?>(
                "SELECT id, role FROM tbl_user WHERE person_id = @p COLLATE NOCASE AND is_active = 1", new { p = person.PersonId.ToString("D") });
        });
        if (account is not { } found) return [];
        if (found.Role == UserRoles.Superadmin) return [.. Probes];
        var access = await Access.OfAsync(_factory.Services, (int)found.Id);
        return Probes.Where(access.CanRead).ToList();
    }

    /// <summary>Restores and says what the person saw before and sees after: never more.</summary>
    private async Task<(List<string> Before, List<string> After)> AcrossRestoreAsync(User person, string fileName)
    {
        var before = await VisibleAsync(person);
        await RestoreOkAsync(fileName);
        var after = await VisibleAsync(person);
        after.Should().BeSubsetOf(before, "a restore shows nobody more than they saw before it");
        return (before, after);
    }

    private Task RoleAsync(string name, string policy, params Guid[] allowed) => InScopeAsync(async sp =>
    {
        var roles = sp.GetRequiredService<RoleService>();
        await roles.CreateAsync(name, name, null, policy);
        foreach (var folder in allowed) await roles.AddRuleAsync(name, folder, AclEffect.Allow, isReadOnly: false);
        return 0;
    });

    private Task MoveAsync(User person, string role) => InScopeAsync(async sp =>
    {
        await sp.GetRequiredService<UserService>().UpdateUserAsync(person.Id, person.DisplayName, role);
        return 0;
    });

    /// <summary>A superadmin account as the product makes it: it says "listed", which means nothing while the person is a superadmin.</summary>
    private Task<User> SuperadminAsync(string name) => InScopeAsync(sp => sp.GetRequiredService<UserService>()
        .CreateUserAsync(name, name, "Person-Password-1", UserRoles.Superadmin));

    /// <summary>What a finished demotion leaves: the account on the role "user", and the record that a restore applies again.</summary>
    private async Task DemotedAsync(User person, string? rulesJson, bool allowOpenRole)
    {
        await ExecuteAsync("UPDATE tbl_user SET role = 'user', key_slot_id = NULL, access_mode = @mode WHERE id = @Id",
            new { person.Id, mode = allowOpenRole ? AccessModes.All : AccessModes.Listed });
        var now = DateTime.UtcNow.ToString("O");
        var personId = person.PersonId.ToString("D");
        await ExecuteAsync("INSERT INTO tbl_removed_person (person_id, outcome, removed_at) VALUES (@personId, 'demoted', @now)", new { personId, now });
        await ExecuteAsync(
            @"INSERT INTO tbl_offboarding (process_id, person_id, user_id, accounts_node_id, driver_node_id, target, target_role, target_rules_json,
                                           allow_open_role, step, started_at, updated_at, closed_at, outcome)
              VALUES (@id, @personId, @user, 'accounts', 'driver', 'demote', 'user', @rulesJson, @allow, 6, @now, @now, @now, 'demoted')",
            new { id = Guid.NewGuid().ToString("D"), personId, user = person.Id, rulesJson, allow = allowOpenRole ? 1 : 0, now });
    }

    [Fact]
    public async Task A_snapshot_from_before_access_modes_gets_them_worked_out_and_nobody_sees_more_than_before_the_restore()
    {
        var listedThen = await OpenPersonAsync("listed-then", "user");
        var openThen = await OpenPersonAsync("open-then", "user");
        var work = await FolderAsync("/Work");
        await FolderAsync("/Other");
        await RuleAsync("user", listedThen, work, "allow");
        await ForgetAccessModesAsync();
        var fileName = await SnapshotAsync();
        await InScopeAsync(async sp =>
        {
            await sp.GetRequiredService<MigrationRunner>().RunMigrationsAsync();
            return 0;
        });
        await RuleAsync("user", openThen, work, "allow");

        await RestoreOkAsync(fileName);

        foreach (var person in new[] { listedThen, openThen })
        {
            var access = await AccessAsync(person);
            access.CanRead("/Work/a").Should().BeTrue();
            access.CanRead("/Other/a").Should().BeFalse($"{person.Username} did not see it before the restore");
        }
    }

    [Fact]
    public async Task The_rules_are_read_again_after_a_restore()
    {
        var guest = await OpenPersonAsync("guest", "user");
        var work = await FolderAsync("/Work");
        await FolderAsync("/Other");
        await ExecuteAsync("UPDATE tbl_user SET access_mode = 'listed' WHERE id = @Id", new { guest.Id });
        await RuleAsync("user", guest, work, "allow");
        var fileName = await SnapshotAsync();
        await ExecuteAsync("DELETE FROM tbl_folder_acl_entry WHERE user_id = @Id; UPDATE tbl_user SET access_mode = 'all' WHERE id = @Id", new { guest.Id });
        _factory.Services.CreateScope().ServiceProvider.GetRequiredService<FolderAccessService>().InvalidateCache(guest.Id);
        (await CachedCanReadAsync(guest, "/Other/a")).Should().BeTrue("the open account is now in the cache");

        await RestoreOkAsync(fileName);

        (await CachedCanReadAsync(guest, "/Other/a")).Should().BeFalse();
    }

    private async Task<bool> CachedCanReadAsync(User person, string path)
    {
        using var scope = _factory.Services.CreateScope();
        var (deny, allow, _) = await scope.ServiceProvider.GetRequiredService<FolderAccessService>().GetFullAccessInfoAsync(person.Id);
        return !FolderAccessService.IsAccessDenied(deny, allow, path);
    }

    private Task<Access> AccessAsync(User person) => Access.OfAsync(_factory.Services, person.Id);

    private async Task<T> InScopeAsync<T>(Func<IServiceProvider, Task<T>> work)
    {
        using var scope = _factory.Services.CreateScope();
        return await work(scope.ServiceProvider);
    }

    private Task ExecuteAsync(string sql, object? args = null) => InScopeAsync(async sp =>
    {
        using var c = sp.GetRequiredService<IDbConnectionFactory>().CreateConnection();
        return await c.ExecuteAsync(sql, args);
    });

    private Task<T> ScalarAsync<T>(string sql, object? args = null) => InScopeAsync(async sp =>
    {
        using var c = sp.GetRequiredService<IDbConnectionFactory>().CreateConnection();
        return (await c.ExecuteScalarAsync<T>(sql, args))!;
    });

    /// <summary>A person who sees the whole vault: of the role "user", or of a role of their own kind when the test is about a role.</summary>
    private async Task<User> OpenPersonAsync(string name, string subject)
    {
        var role = UserRoles.User;
        if (subject == "role")
        {
            role = "team";
            await InScopeAsync(async sp => await sp.GetRequiredService<RoleService>().CreateAsync(role, "Team", null, RoleBasePolicy.Open));
        }
        return await InScopeAsync(sp => sp.GetRequiredService<UserService>()
            .CreateUserAsync(name, name, "Person-Password-1", role, accessMode: AccessModes.All));
    }

    private async Task<Guid> FolderAsync(string path)
    {
        var id = Guid.NewGuid();
        await ExecuteAsync(
            @"INSERT INTO tbl_folder (id, path, name, status, lamport_ts, created_at, updated_at)
              VALUES (@id, @path, @name, 'A', 1, '2026-01-01T00:00:00Z', '2026-01-01T00:00:00Z')",
            new { id, path, name = path.TrimStart('/') });
        return id;
    }

    private static string Table(string subject) => subject == "user" ? "tbl_folder_acl_entry" : "tbl_role_folder_acl_entry";

    private Task RuleAsync(string subject, User person, Guid folderId, string effect) => ExecuteAsync(
        subject == "user"
            ? "INSERT INTO tbl_folder_acl_entry (user_id, folder_id, effect, created_at) VALUES (@who, @folderId, @effect, '2026-02-01T00:00:00Z')"
            : "INSERT INTO tbl_role_folder_acl_entry (role_name, folder_id, effect, created_at) VALUES (@who, @folderId, @effect, '2026-02-01T00:00:00Z')",
        new { who = subject == "user" ? (object)person.Id : person.Role, folderId, effect });

    private Task KeptAsync(string subject, User person, Guid folderId, Guid? follows, string path, string effect, bool readOnly) => ExecuteAsync(
        $@"INSERT INTO {(subject == "user" ? "tbl_folder_acl_path (user_id" : "tbl_role_folder_acl_path (role_name")},
                folder_id, follows_id, folder_path, effect, is_read_only, created_at)
           VALUES (@who, @folderId, @follows, @path, @effect, @readOnly, '2026-02-01T00:00:00Z')",
        new { who = subject == "user" ? (object)person.Id : person.Role, folderId, follows = (object?)follows ?? "", path, effect, readOnly });

    private Task<List<string>> KeptPathsAsync(string subject, User person) => InScopeAsync(async sp =>
    {
        IEnumerable<IFolderRule> rules = subject == "user"
            ? await sp.GetRequiredService<IFolderAclRepository>().GetByUserIdAsync(person.Id)
            : await sp.GetRequiredService<IRoleAclRepository>().GetByRoleNameAsync(person.Role);
        return rules.Where(r => r.KeptPath is not null).Select(r => r.KeptPath!).ToList();
    });

    private Task<string> ModeAsync(string subject, User person) => subject == "user"
        ? ScalarAsync<string>("SELECT access_mode FROM tbl_user WHERE username = @Username", new { person.Username })
        : ScalarAsync<string>("SELECT access_mode FROM tbl_role WHERE name = @Role", new { person.Role });

    /// <summary>The database as it was before the migration that brought access modes in.</summary>
    private async Task ForgetAccessModesAsync()
    {
        foreach (var statement in new[]
                 {
                     "DROP TRIGGER trg_access_user_allow", "DROP TRIGGER trg_access_role_allow", "DROP TABLE tbl_folder_acl_path",
                     "DROP TABLE tbl_role_folder_acl_path", "ALTER TABLE tbl_user DROP COLUMN access_mode", "ALTER TABLE tbl_role DROP COLUMN access_mode",
                     "DROP TRIGGER IF EXISTS trg_migration_ledger_guard", "DELETE FROM tbl_migration WHERE version = 53",
                 })
            await ExecuteAsync(statement);
    }

    private async Task<string> SnapshotAsync()
    {
        var response = await _client.PostAsync("/api/snapshots", null);
        response.EnsureSuccessStatusCode();
        return (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("fileName").GetString()!;
    }

    private async Task RestoreOkAsync(string fileName)
    {
        var response = await _client.PostAsJsonAsync("/api/snapshots/restore",
            new { fileName, masterPassword = Password, createBackupFirst = false, mode = "standalone" });
        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        (await _factory.Services.GetRequiredService<SessionService>().UnlockAsync(Password)).Should().BeTrue();
    }
}

/// <summary>A network restore replaces the folders under a node's own rules: what a rule gives or forbids must not reach further afterwards.</summary>
[Collection(HeavyOperationCollection.Name)]
public sealed class NetworkRestoreAccessModeTests(SealedNodeTemplate template) : IClassFixture<SealedNodeTemplate>
{
    [Theory]
    [InlineData("user")]
    [InlineData("role")]
    public async Task An_allow_of_a_deleted_folder_is_not_given_on_the_folder_the_restored_content_has_at_its_path(string subject)
    {
        using var node = await SealedNode.CreateAsync(template);
        var service = Restorer(node);
        var restored = Guid.NewGuid();
        Folder(node, restored, "/Team");
        var snapshot = await service.CreateAsync(filterSecrets: false, sign: false);
        // Here the folder was deleted and made again, and nobody has said who may see the new one.
        Execute(node, "DELETE FROM tbl_folder WHERE id = @restored", new { restored });
        var deleted = Guid.NewGuid();
        Folder(node, deleted, "/Team", "D");
        Folder(node, Guid.NewGuid(), "/Team");
        var person = await Access.UserAsync(node.Factory, "guest");
        Rule(node, subject, person, deleted, "allow");
        (await Access.OfAsync(node.Factory, person)).CanRead("/Team/a").Should().BeFalse();

        await service.ApplyNetworkRestoreAsync(service.GetSnapshotPath(snapshot.FileName), Payload(), await RestoreEventAsync(node));

        (await Access.OfAsync(node.Factory, person)).CanRead("/Team/a").Should().BeFalse("the rule gave nothing before the restore");
        Scalar<long>(node, $"SELECT COUNT(*) FROM {(subject == "user" ? "tbl_folder_acl_entry" : "tbl_role_folder_acl_entry")} WHERE effect = 'allow'")
            .Should().Be(1, "and it is still there to be seen");
    }

    [Fact]
    public async Task A_read_only_mark_gives_no_reading_through_an_allow_of_a_deleted_folder()
    {
        using var node = await SealedNode.CreateAsync(template);
        var service = Restorer(node);
        var department = Guid.NewGuid();
        var hr = Guid.NewGuid();
        Folder(node, department, "/Dept");
        Folder(node, hr, "/Dept/HR");
        var snapshot = await service.CreateAsync(filterSecrets: false, sign: false);
        Execute(node, "UPDATE tbl_folder SET path = '/Public', name = 'Public', parent_path = NULL WHERE id = @hr", new { hr });
        var person = await Access.UserAsync(node.Factory, "reader");
        Rule(node, "user", person, hr, "allow", readOnly: true);
        var deleted = Guid.NewGuid();
        Folder(node, deleted, "/Dept", "D");
        Rule(node, "user", person, deleted, "allow");

        await service.ApplyNetworkRestoreAsync(service.GetSnapshotPath(snapshot.FileName), Payload(), await RestoreEventAsync(node));

        var access = await Access.OfAsync(node.Factory, person);
        access.CanRead("/Dept/HR/a").Should().BeFalse("an allow of a deleted folder gives nothing for a mark to stand on");
        access.CanWrite("/Dept/HR/a").Should().BeFalse();
    }

    [Theory]
    [InlineData("user")]
    [InlineData("role")]
    public async Task Rules_kept_by_path_also_go_with_the_content_the_restore_moved_back(string subject)
    {
        using var node = await SealedNode.CreateAsync(template);
        var service = Restorer(node);
        var folder = Guid.NewGuid();
        var inside = Guid.NewGuid();
        Folder(node, folder, "/Old");
        Folder(node, inside, "/Old/Inside");
        var snapshot = await service.CreateAsync(filterSecrets: false, sign: false);
        // Since then: /Old was renamed, and the folder inside it was deleted for good, leaving its deny by path.
        Execute(node, "UPDATE tbl_folder SET path = '/New', name = 'New' WHERE id = @folder", new { folder });
        Execute(node, "DELETE FROM tbl_folder WHERE id = @inside", new { inside });
        var person = await Access.UserAsync(node.Factory, "guest");
        Execute(node, "UPDATE tbl_user SET access_mode = 'all' WHERE id = @person", new { person });
        Kept(node, subject, person, Guid.NewGuid(), folder, "/New", "allow", readOnly: true);
        Kept(node, subject, person, inside, null, "/New/Inside", "deny", readOnly: false);
        var warm = await CachedAsync(node, person);
        warm.CanWrite("/Old/a").Should().BeTrue();

        await service.ApplyNetworkRestoreAsync(service.GetSnapshotPath(snapshot.FileName), Payload(), await RestoreEventAsync(node));

        var access = await CachedAsync(node, person);
        access.CanWrite("/Old/a").Should().BeFalse("the content is under its old path again, and the rules are read again");
        access.CanWrite("/New/a").Should().BeFalse();
        access.CanRead("/Old/Inside/a").Should().BeFalse("the content back from the snapshot was denied");
        access.CanRead("/New/Inside/a").Should().BeFalse();
    }

    private static SnapshotService Restorer(SealedNode node) => new(node.Dir, node.Factory, node.NodeRepo, new NullLamportClock(),
        replayShieldRepo: new RestoreReplayShieldRepository(node.Factory), whitelistRepo: new WhitelistRepository(node.Factory),
        keys: new SessionSnapshotKeyOperations(node.Session));

    private static RestoreNetworkEventPayload Payload() => new("hash", "ts", 1, "exp", "https://example.invalid/x", false);

    private static async Task<SyncEvent> RestoreEventAsync(SealedNode node) => new()
    {
        EventId = Guid.NewGuid(), NodeId = (await node.NodeRepo.GetAsync())!.NodeId, LamportTs = 100, EventType = "restore_network", ProtocolVersion = 1,
        CreatedAt = DateTime.UtcNow,
    };

    /// <summary>What the product answers now, from its cache where it has one.</summary>
    private static async Task<Access> CachedAsync(SealedNode node, int userId)
    {
        var holder = new CallerScopeHolder();
        using var services = new ServiceCollection()
            .AddSingleton<IDbConnectionFactory>(node.Factory)
            .AddSingleton<IUserRepository>(new UserRepository(node.Factory))
            .AddSingleton<IFolderAclRepository>(new FolderAclRepository(node.Factory))
            .AddSingleton<IRoleRepository>(new RoleRepository(node.Factory))
            .AddSingleton<IRoleAclRepository>(new RoleAclRepository(node.Factory))
            .AddSingleton<IFolderRepository>(new FolderRepository(node.Factory, holder))
            .AddSingleton(holder)
            .AddScoped<FolderAccessService>()
            .BuildServiceProvider();
        using var scope = services.CreateScope();
        var (deny, allow, readOnly) = await scope.ServiceProvider.GetRequiredService<FolderAccessService>().GetFullAccessInfoAsync(userId);
        return new Access(deny, allow, readOnly);
    }

    private static void Execute(SealedNode node, string sql, object? args = null)
    {
        using var c = node.Factory.CreateConnection();
        c.Execute(sql, args);
    }

    private static T Scalar<T>(SealedNode node, string sql, object? args = null)
    {
        using var c = node.Factory.CreateConnection();
        return c.ExecuteScalar<T>(sql, args)!;
    }

    private static void Folder(SealedNode node, Guid id, string path, string status = "A")
    {
        var name = path[(path.LastIndexOf('/') + 1)..];
        var parent = path.LastIndexOf('/') == 0 ? null : path[..path.LastIndexOf('/')];
        Execute(node,
            @"INSERT INTO tbl_folder (id, path, name, parent_path, status, lamport_ts, created_at, updated_at)
              VALUES (@id, @path, @name, @parent, @status, 5, '2026-01-01T00:00:00Z', '2026-01-01T00:00:00Z')",
            new { id, path, name, parent, status });
    }

    private static void Rule(SealedNode node, string subject, int person, Guid folderId, string effect, bool readOnly = false) => Execute(node,
        subject == "user"
            ? "INSERT INTO tbl_folder_acl_entry (user_id, folder_id, effect, is_read_only, created_at) VALUES (@person, @folderId, @effect, @readOnly, '2026-01-01T00:00:00Z')"
            : "INSERT INTO tbl_role_folder_acl_entry (role_name, folder_id, effect, is_read_only, created_at) VALUES ('user', @folderId, @effect, @readOnly, '2026-01-01T00:00:00Z')",
        new { person, folderId, effect, readOnly });

    private static void Kept(SealedNode node, string subject, int person, Guid folderId, Guid? follows, string path, string effect, bool readOnly) =>
        Execute(node,
            $@"INSERT INTO {(subject == "user" ? "tbl_folder_acl_path (user_id" : "tbl_role_folder_acl_path (role_name")},
                    folder_id, follows_id, folder_path, effect, is_read_only, created_at)
               VALUES (@who, @folderId, @follows, @path, @effect, @readOnly, '2026-01-01T00:00:00Z')",
            new { who = subject == "user" ? (object)person : UserRoles.User, folderId, follows = (object?)follows ?? "", path, effect, readOnly });
}
