using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using BeeMemoryBank.Api.Services;
using BeeMemoryBank.Core.Interfaces;
using BeeMemoryBank.Core.Models;
using BeeMemoryBank.Core.Services;
using BeeMemoryBank.Storage.Sqlite;
using Dapper;
using Microsoft.Extensions.DependencyInjection;

namespace BeeMemoryBank.Integration.Tests;

/// <summary>
/// "Restore this node only" puts the snapshot's database in place, and what the node learned since that keeps people and content away must survive it:
/// removals (tombstones and their records), permanent deletions, and the folder rules that forbid something or make it read-only.
/// </summary>
[Collection(HeavyOperationCollection.Name)]
public sealed class LocalRestoreCarryOverTests : IAsyncLifetime
{
    private const string Password = "localRestorePassword";
    private const string LeaverPassword = "Leaver-Password-1";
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

    private async Task<T> InScopeAsync<T>(Func<IServiceProvider, Task<T>> work)
    {
        using var scope = _factory.Services.CreateScope();
        return await work(scope.ServiceProvider);
    }

    private async Task ExecuteAsync(string sql, object? args = null) => await InScopeAsync(async sp =>
    {
        using var c = sp.GetRequiredService<IDbConnectionFactory>().CreateConnection();
        return await c.ExecuteAsync(sql, args);
    });

    private async Task<T> ScalarAsync<T>(string sql, object? args = null) => await InScopeAsync(async sp =>
    {
        using var c = sp.GetRequiredService<IDbConnectionFactory>().CreateConnection();
        return (await c.ExecuteScalarAsync<T>(sql, args))!;
    });

    private Task<User> CreateUserAsync(string username, string role, string password = LeaverPassword) =>
        InScopeAsync(sp => sp.GetRequiredService<UserService>().CreateUserAsync(username, username, password, role));

    private async Task<Guid> FolderAsync(string path)
    {
        var id = Guid.NewGuid();
        await ExecuteAsync(
            @"INSERT INTO tbl_folder (id, path, name, status, lamport_ts, created_at, updated_at)
              VALUES (@id, @path, @name, 'A', 1, '2026-01-01T00:00:00Z', '2026-01-01T00:00:00Z')",
            new { id, path, name = path.TrimStart('/') });
        return id;
    }

    private async Task<string> SnapshotAsync()
    {
        var response = await _client.PostAsync("/api/snapshots", null);
        response.EnsureSuccessStatusCode();
        return (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("fileName").GetString()!;
    }

    private async Task<HttpResponseMessage> RestoreAsync(string fileName) =>
        await _client.PostAsJsonAsync("/api/snapshots/restore", new { fileName, masterPassword = Password, createBackupFirst = false, mode = "standalone" });

    private async Task RestoreOkAsync(string fileName)
    {
        var response = await RestoreAsync(fileName);
        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        await UnlockAsync();
    }

    private async Task UnlockAsync() =>
        (await _factory.Services.GetRequiredService<SessionService>().UnlockAsync(Password)).Should().BeTrue();

    private async Task<HttpStatusCode> SignInAsync(string username, string password) =>
        (await _client.PostAsJsonAsync("/api/session/login", new { username, password })).StatusCode;

    private static string PersonText(User user) => user.PersonId.ToString("D");

    private Task OpenProcessAsync(User person) => ExecuteAsync(
        @"INSERT INTO tbl_offboarding (process_id, person_id, user_id, accounts_node_id, driver_node_id, target, step, started_at, updated_at)
          VALUES (@id, @person, @user, 'accounts', 'driver', 'delete', 1, @now, @now)",
        new { id = Guid.NewGuid().ToString("D"), person = PersonText(person), user = person.Id, now = DateTime.UtcNow.ToString("O") });

    private async Task RemovedAsync(User person, string outcome, string? role = null, string? rulesJson = null)
    {
        await ExecuteAsync("INSERT INTO tbl_removed_person (person_id, outcome, removed_at) VALUES (@person, @outcome, @now)",
            new { person = PersonText(person), outcome, now = DateTime.UtcNow.ToString("O") });
        await ExecuteAsync(
            @"INSERT INTO tbl_offboarding (process_id, person_id, user_id, accounts_node_id, driver_node_id, target, target_role, target_rules_json, step,
                                           started_at, updated_at, closed_at, outcome)
              VALUES (@id, @person, @user, 'accounts', 'driver', @target, @role, @rules, 6, @now, @now, @now, @outcome)",
            new
            {
                id = Guid.NewGuid().ToString("D"), person = PersonText(person), user = person.Id, target = outcome == "demoted" ? "demote" : "delete",
                role, rules = rulesJson, now = DateTime.UtcNow.ToString("O"), outcome,
            });
    }

    // ------------------------------------------------------------ an open removal

    [Fact]
    public async Task A_restore_is_refused_while_a_removal_is_open_and_nothing_changes()
    {
        var leaver = await CreateUserAsync("leaver", UserRoles.Superadmin);
        var fileName = await SnapshotAsync();
        await OpenProcessAsync(leaver);
        await FolderAsync("/Written-since");

        var response = await RestoreAsync(fileName);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await response.Content.ReadAsStringAsync()).Should().Contain("being removed");
        await UnlockAsync();
        (await ScalarAsync<long>("SELECT COUNT(*) FROM tbl_folder WHERE path = '/Written-since'")).Should().Be(1, "nothing was replaced");
    }

    // Why the refusal can not leave a node open that was closed: a closed encrypted node does not take the request at all.
    [Fact]
    public async Task A_closed_node_does_not_take_a_restore_request()
    {
        var leaver = await CreateUserAsync("leaver", UserRoles.Superadmin);
        var fileName = await SnapshotAsync();
        await OpenProcessAsync(leaver);
        var session = _factory.Services.GetRequiredService<SessionService>();
        session.Lock();

        var response = await RestoreAsync(fileName);

        response.StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable);
        session.IsUnlocked.Should().BeFalse();
    }

    // ------------------------------------------------------------ removals that are over

    [Fact]
    public async Task A_person_removed_since_the_snapshot_stays_removed_and_cannot_sign_in()
    {
        var leaver = await CreateUserAsync("leaver", UserRoles.Superadmin);
        var fileName = await SnapshotAsync();
        await RemovedAsync(leaver, "deleted");

        await RestoreOkAsync(fileName);

        (await ScalarAsync<long>("SELECT COUNT(*) FROM tbl_removed_person WHERE person_id = @p COLLATE NOCASE", new { p = PersonText(leaver) })).Should().Be(1);
        (await SignInAsync("leaver", LeaverPassword)).Should().Be(HttpStatusCode.Unauthorized);
        (await ScalarAsync<long>("SELECT COUNT(*) FROM tbl_user WHERE person_id = @p COLLATE NOCASE AND is_active = 1", new { p = PersonText(leaver) })).Should().Be(0);
    }

    [Fact]
    public async Task A_person_demoted_since_the_snapshot_is_demoted_again_not_deleted()
    {
        var leaver = await CreateUserAsync("leaver", UserRoles.Superadmin);
        var folder = await FolderAsync("/Their-work");
        var fileName = await SnapshotAsync();
        var rules = JsonSerializer.Serialize(new[] { new DemotionFolderRule(folder, AclEffect.Allow) });
        await RemovedAsync(leaver, "demoted", UserRoles.User, rules);

        await RestoreOkAsync(fileName);

        (await ScalarAsync<string>("SELECT role FROM tbl_user WHERE person_id = @p COLLATE NOCASE AND is_active = 1", new { p = PersonText(leaver) }))
            .Should().Be(UserRoles.User, "the record of the demotion came along");
        (await ScalarAsync<long>(
            @"SELECT COUNT(*) FROM tbl_folder_acl_entry a JOIN tbl_folder f ON f.id = a.folder_id
               WHERE a.effect = 'allow' AND f.path = '/Their-work'")).Should().Be(1);
    }

    [Fact]
    public async Task A_demotion_whose_folder_the_restored_data_does_not_have_leaves_that_person_locked_out_and_applies_the_rest()
    {
        var demoted = await CreateUserAsync("demoted", UserRoles.Superadmin);
        var deleted = await CreateUserAsync("deleted", UserRoles.Superadmin);
        var fileName = await SnapshotAsync();
        var folder = await FolderAsync("/Made-since");
        var rules = JsonSerializer.Serialize(new[] { new DemotionFolderRule(folder, AclEffect.Allow) });
        await RemovedAsync(demoted, "demoted", UserRoles.User, rules);
        await RemovedAsync(deleted, "deleted");

        await RestoreOkAsync(fileName);

        (await SignInAsync("demoted", LeaverPassword)).Should().Be(HttpStatusCode.Unauthorized, "the demotion could not be finished: nobody comes in half-demoted");
        (await SignInAsync("deleted", LeaverPassword)).Should().Be(HttpStatusCode.Unauthorized);
        (await ScalarAsync<long>("SELECT COUNT(*) FROM tbl_user WHERE person_id = @p COLLATE NOCASE AND is_active = 1", new { p = PersonText(deleted) })).Should().Be(0);
    }

    [Fact]
    public async Task A_removal_that_was_open_when_the_snapshot_was_taken_does_not_stay_open_and_the_person_stays_out()
    {
        var leaver = await CreateUserAsync("leaver", UserRoles.Superadmin);
        await OpenProcessAsync(leaver);
        var fileName = await SnapshotAsync();
        await ExecuteAsync("DELETE FROM tbl_offboarding");   // over by now; the snapshot still says "open"
        await RemovedAsync(leaver, "deleted");

        await RestoreOkAsync(fileName);

        (await ScalarAsync<long>("SELECT COUNT(*) FROM tbl_offboarding WHERE closed_at IS NULL")).Should().Be(0);
        (await ScalarAsync<long>("SELECT COUNT(*) FROM tbl_user WHERE person_id = @p COLLATE NOCASE AND is_active = 1", new { p = PersonText(leaver) })).Should().Be(0);
        (await SignInAsync("leaver", LeaverPassword)).Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task A_removal_open_only_in_the_snapshot_is_finished_as_it_was_meant()
    {
        var leaver = await CreateUserAsync("leaver", UserRoles.Superadmin);
        await OpenProcessAsync(leaver);
        var fileName = await SnapshotAsync();
        await ExecuteAsync("DELETE FROM tbl_offboarding");   // this node knows nothing of it: no open process, no tombstone

        await RestoreOkAsync(fileName);

        (await ScalarAsync<long>("SELECT COUNT(*) FROM tbl_offboarding WHERE closed_at IS NULL")).Should().Be(0);
        (await SignInAsync("leaver", LeaverPassword)).Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task In_a_snapshot_without_person_ids_the_same_id_and_name_are_the_same_person()
    {
        var guest = await CreateUserAsync("guest", UserRoles.User);
        var secret = await FolderAsync("/Secret");
        // The shape of an account before migration 047: no person id.
        await ExecuteAsync("ALTER TABLE tbl_user DROP COLUMN person_id");
        await ExecuteAsync("DROP TRIGGER IF EXISTS trg_migration_ledger_guard");
        await ExecuteAsync("DELETE FROM tbl_migration WHERE version = 47");
        var fileName = await SnapshotAsync();
        await InScopeAsync(async sp =>
        {
            await sp.GetRequiredService<MigrationRunner>().RunMigrationsAsync();
            return 0;
        });
        await ExecuteAsync("INSERT INTO tbl_folder_acl_entry (user_id, folder_id, effect, created_at) VALUES (@user, @secret, 'deny', '2026-02-01T00:00:00Z')",
            new { user = guest.Id, secret });

        await RestoreOkAsync(fileName);

        (await ScalarAsync<long>(
            @"SELECT COUNT(*) FROM tbl_folder_acl_entry a JOIN tbl_user u ON u.id = a.user_id WHERE u.username = 'guest' AND a.effect = 'deny'"))
            .Should().Be(1);
    }

    // The database is the restored one from the swap on: what fails then costs itself only.
    [Fact]
    public async Task A_step_that_fails_after_the_swap_stops_none_of_the_others()
    {
        var leaver = await CreateUserAsync("leaver", UserRoles.Superadmin);
        var media = Path.Combine(_factory.DataPath, "media");
        Directory.CreateDirectory(media);
        var attachment = Path.Combine(media, Guid.NewGuid().ToString("D") + ".enc");
        File.WriteAllBytes(attachment, [1, 2, 3]);
        var fileName = await SnapshotAsync();
        File.WriteAllBytes(attachment, [9]);
        var carol = await CreateUserAsync("carol", UserRoles.User);
        await ChatAsync(c => c.ExecuteAsync(
            @"INSERT INTO dream_run (id, ""trigger"", mode, state, started_by_user_id, created_at) VALUES ('run', 'manual', 'x', 'done', @id, '2026-01-01')",
            new { id = carol.Id }));
        await RemovedAsync(leaver, "deleted");
        var snapshots = _factory.Services.GetRequiredService<SnapshotService>();
        snapshots.AfterCommit = () => throw new IOException("the disk is full");

        var outcome = await snapshots.RestoreAsync(fileName, Password);

        // Asked at once: nothing has opened the database again, so no step of a start has had a part in it.
        outcome.Warnings.Should().NotBeNullOrEmpty();
        (await ScalarAsync<long>("SELECT COUNT(*) FROM tbl_user WHERE person_id = @p COLLATE NOCASE AND is_active = 1", new { p = PersonText(leaver) }))
            .Should().Be(0, "the removal is applied before anybody signs in");
        (await ChatAsync(c => c.ExecuteScalarAsync<long>("SELECT COUNT(*) FROM dream_run WHERE started_by_user_id IS NOT NULL"))).Should().Be(0);
        File.ReadAllBytes(attachment).Should().Equal([1, 2, 3], "the attachments are the restored ones");
    }

    private async Task<T> ChatAsync<T>(Func<System.Data.IDbConnection, Task<T>> work)
    {
        using var c = _factory.Services.GetRequiredService<ChatDbConnectionFactory>().CreateConnection();
        return await work(c);
    }

    // ------------------------------------------------------------ permanent deletions and rules

    [Fact]
    public async Task The_trace_of_a_permanent_deletion_survives()
    {
        var fileName = await SnapshotAsync();
        var article = Guid.NewGuid().ToString("D");
        await ExecuteAsync(
            @"INSERT INTO tbl_hard_delete_audit (occurred_at, entity_type, entity_identifier, lamport_ts)
              VALUES (@now, 'article', @article, 500)", new { now = DateTime.UtcNow.ToString("O"), article });

        await RestoreOkAsync(fileName);

        (await ScalarAsync<long>("SELECT COUNT(*) FROM tbl_hard_delete_audit WHERE entity_identifier = @article", new { article }))
            .Should().Be(1, "an article purged since the snapshot must not come back by sync");
    }

    [Fact]
    public async Task Denies_and_read_only_rules_written_since_the_snapshot_survive_and_plain_allows_do_not_come()
    {
        var guest = await CreateUserAsync("guest", UserRoles.User);
        var secret = await FolderAsync("/Secret");
        var fileName = await SnapshotAsync();
        var readOnly = await FolderAsync("/Created-since");
        var open = await FolderAsync("/Open");
        await ExecuteAsync(
            @"INSERT INTO tbl_folder_acl_entry (user_id, folder_id, effect, is_read_only, created_at) VALUES
                 (@user, @secret, 'deny', 0, '2026-02-01T00:00:00Z'),
                 (@user, @readOnly, 'allow', 1, '2026-02-01T00:00:00Z'),
                 (@user, @open, 'allow', 0, '2026-02-01T00:00:00Z')", new { user = guest.Id, secret, readOnly, open });
        await ExecuteAsync(
            "INSERT INTO tbl_role_folder_acl_entry (role_name, folder_id, effect, is_read_only, created_at) VALUES ('user', @secret, 'deny', 0, '2026-02-01T00:00:00Z')",
            new { secret });

        await RestoreOkAsync(fileName);

        async Task<long> UserRules(string path, string effect, int ro) => await ScalarAsync<long>(
            @"SELECT COUNT(*) FROM tbl_folder_acl_entry a JOIN tbl_folder f ON f.id = a.folder_id JOIN tbl_user u ON u.id = a.user_id
               WHERE u.username = 'guest' AND f.path = @path AND a.effect = @effect AND a.is_read_only = @ro", new { path, effect, ro });
        (await UserRules("/Secret", "deny", 0)).Should().Be(1);
        (await UserRules("/Created-since", "allow", 1)).Should().Be(1, "on a deleted folder row of its path, the content has no such folder");
        (await UserRules("/Open", "allow", 0)).Should().Be(0, "an allow is not carried: the snapshot says what was permitted then");
        (await ScalarAsync<long>(
            @"SELECT COUNT(*) FROM tbl_role_folder_acl_entry a JOIN tbl_folder f ON f.id = a.folder_id
               WHERE a.role_name = 'user' AND a.effect = 'deny' AND f.path = '/Secret'")).Should().Be(1);
    }

    [Fact]
    public async Task A_rule_does_not_go_to_a_different_person_who_took_the_same_id()
    {
        var fileName = await SnapshotAsync();
        var newcomer = await CreateUserAsync("newcomer", UserRoles.User);
        var secret = await FolderAsync("/Secret");
        await ExecuteAsync("INSERT INTO tbl_folder_acl_entry (user_id, folder_id, effect, created_at) VALUES (@user, @secret, 'deny', '2026-02-01T00:00:00Z')",
            new { user = newcomer.Id, secret });

        await RestoreOkAsync(fileName);

        (await ScalarAsync<long>("SELECT COUNT(*) FROM tbl_folder_acl_entry")).Should().Be(0, "the person it was written for is not in the restored data");
    }

    [Theory]
    [InlineData("user", false)]
    [InlineData("user", true)]
    [InlineData("role", false)]
    [InlineData("role", true)]
    public async Task Read_only_written_on_a_folder_renamed_since_the_snapshot_stops_writing_where_the_content_is_again(string subject, bool broad)
    {
        var guest = await CreateUserAsync("guest", UserRoles.User);
        var department = await FolderAsync("/Dept");
        var hr = await FolderAsync("/Dept/HR");
        if (broad) await AllowAsync(subject, guest, department, readOnly: false);
        var fileName = await SnapshotAsync();
        await ExecuteAsync("UPDATE tbl_folder SET path = '/Public', name = 'Public', parent_path = NULL WHERE id = @hr", new { hr });
        await AllowAsync(subject, guest, hr, readOnly: true);

        await RestoreOkAsync(fileName);

        var access = await Access.OfAsync(_factory.Services, guest.Id);
        access.CanWrite("/Dept/HR/a").Should().BeFalse("the content was read-only before the restore");
        access.CanRead("/Dept/HR/a").Should().Be(broad, "a restore gives no reading that nothing gave");
        if (broad) access.CanWrite("/Dept/Other/a").Should().BeTrue("the mark covers the folder it was on, nothing else");
    }

    private Task AllowAsync(string subject, User user, Guid folder, bool readOnly) => ExecuteAsync(
        subject == "user"
            ? "INSERT INTO tbl_folder_acl_entry (user_id, folder_id, effect, is_read_only, created_at) VALUES (@who, @folder, 'allow', @readOnly, '2026-02-01T00:00:00Z')"
            : "INSERT INTO tbl_role_folder_acl_entry (role_name, folder_id, effect, is_read_only, created_at) VALUES (@who, @folder, 'allow', @readOnly, '2026-02-01T00:00:00Z')",
        new { who = subject == "user" ? (object)user.Id : user.Role, folder, readOnly });

    // The snapshot already forbids the path the folder has now (another folder was there then): the deny still goes with the content.
    [Fact]
    public async Task A_deny_the_snapshot_already_has_for_the_new_path_still_follows_the_folder_it_was_written_on()
    {
        var guest = await CreateUserAsync("guest", UserRoles.User);
        var hr = await FolderAsync("/HR");
        var earlier = await FolderAsync("/Public");
        await DenyAsync(guest, earlier);
        var fileName = await SnapshotAsync();
        await ExecuteAsync("DELETE FROM tbl_folder_acl_entry; DELETE FROM tbl_folder WHERE id = @earlier", new { earlier });
        await ExecuteAsync("UPDATE tbl_folder SET path = '/Public', name = 'Public' WHERE id = @hr", new { hr });
        await DenyAsync(guest, hr);

        await RestoreOkAsync(fileName);

        (await Access.OfAsync(_factory.Services, guest.Id)).CanRead("/HR/a").Should().BeFalse("the content the deny was written for is at /HR again");
    }

    private Task DenyAsync(User user, Guid folder) => ExecuteAsync(
        "INSERT INTO tbl_folder_acl_entry (user_id, folder_id, effect, created_at) VALUES (@user, @folder, 'deny', '2026-02-01T00:00:00Z')",
        new { user = user.Id, folder });

    // ------------------------------------------------------------ a snapshot older than the tables

    [Fact]
    public async Task A_snapshot_from_before_the_removal_tables_is_brought_up_to_date_before_anything_is_carried()
    {
        var leaver = await CreateUserAsync("leaver", UserRoles.Superadmin);
        // The shape of a database before migrations 049-051: the snapshot is taken of that.
        await ExecuteAsync("DROP TABLE tbl_offboarding");
        await ExecuteAsync("DROP TABLE tbl_offboarding_node");
        await ExecuteAsync("DROP TABLE tbl_removed_person");
        await ExecuteAsync("ALTER TABLE tbl_user DROP COLUMN account_state");
        await ExecuteAsync("DROP TRIGGER IF EXISTS trg_migration_ledger_guard");
        await ExecuteAsync("DELETE FROM tbl_migration WHERE version = 51");
        var fileName = await SnapshotAsync();
        await InScopeAsync(async sp =>
        {
            await sp.GetRequiredService<MigrationRunner>().RunMigrationsAsync();
            return 0;
        });
        await RemovedAsync(leaver, "deleted");

        await RestoreOkAsync(fileName);

        (await ScalarAsync<long>("SELECT COUNT(*) FROM tbl_removed_person WHERE person_id = @p COLLATE NOCASE", new { p = PersonText(leaver) })).Should().Be(1);
        (await SignInAsync("leaver", LeaverPassword)).Should().Be(HttpStatusCode.Unauthorized);
    }

    // ------------------------------------------------------------ the clock

    [Fact]
    public async Task What_is_written_after_a_restore_is_above_every_version_the_restore_brought()
    {
        await FolderAsync("/Far");
        await ExecuteAsync("UPDATE tbl_folder SET lamport_ts = 5000 WHERE path = '/Far'");
        var fileName = await SnapshotAsync();

        await RestoreOkAsync(fileName);

        _factory.Services.GetRequiredService<BeeMemoryBank.Sync.LamportClock>().Current.Should().BeGreaterThanOrEqualTo(5000);
        (await InScopeAsync(async sp =>
        {
            using var c = sp.GetRequiredService<IDbConnectionFactory>().CreateConnection();
            return await Task.FromResult(LamportFloor.Read(c));
        })).Should().BeGreaterThanOrEqualTo(5000, "a restore empties the event log, and the next start counts from what is left");
    }
}
