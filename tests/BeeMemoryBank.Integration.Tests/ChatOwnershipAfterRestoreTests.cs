using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using BeeMemoryBank.Api.Models;
using BeeMemoryBank.Api.Services;
using BeeMemoryBank.Api.Startup;
using BeeMemoryBank.Core.Interfaces;
using BeeMemoryBank.Core.Models;
using BeeMemoryBank.Core.Services;
using Dapper;
using Microsoft.Extensions.DependencyInjection;

namespace BeeMemoryBank.Integration.Tests;

/// <summary>
/// chat.db stays when the vault database is restored, and account ids start again from the snapshot's: what a person wrote and chose there belongs to
/// the person (tbl_user.person_id), never to whoever holds the number afterwards.
/// </summary>
[Collection(HeavyOperationCollection.Name)]
public sealed class ChatOwnershipAfterRestoreTests : IAsyncLifetime
{
    private const string Password = "chatOwnershipPassword";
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

    private Task<User> CreateUserAsync(string username) =>
        InScopeAsync(sp => sp.GetRequiredService<UserService>().CreateUserAsync(username, username, "Person-Password-1", UserRoles.User));

    private Task<Guid> ConverseAsync(int userId) => InScopeAsync(async sp =>
    {
        var id = Guid.NewGuid();
        var repo = sp.GetRequiredService<ChatConversationRepository>();
        await repo.CreateAsync(new ChatConversation { Id = id, UserId = userId, Title = "private", CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow });
        await repo.SetHomePinnedAsync(userId, id);
        await sp.GetRequiredService<ChatSettingsRepository>().SetAutoApproveWritesAsync(userId, true);
        return id;
    });

    private async Task<(int Conversations, bool Found, bool Pinned, bool AutoApprove)> SeesAsync(int userId, Guid conversation) => await InScopeAsync(async sp =>
    {
        var repo = sp.GetRequiredService<ChatConversationRepository>();
        return ((await repo.ListByUserAsync(userId)).Count,
            await repo.GetByIdForUserAsync(conversation, userId) is not null,
            await repo.GetHomePinnedIdAsync(userId) is not null,
            await sp.GetRequiredService<ChatSettingsRepository>().GetAutoApproveWritesAsync(userId));
    });

    private async Task<string> SnapshotAsync()
    {
        var response = await _client.PostAsync("/api/snapshots", null);
        response.EnsureSuccessStatusCode();
        return (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("fileName").GetString()!;
    }

    private async Task RestoreAsync(string fileName)
    {
        var response = await _client.PostAsJsonAsync("/api/snapshots/restore",
            new { fileName, masterPassword = Password, createBackupFirst = false, mode = "standalone" });
        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        (await _factory.Services.GetRequiredService<SessionService>().UnlockAsync(Password)).Should().BeTrue();
    }

    private async Task<long> ChatScalarAsync(string sql, object? args = null)
    {
        using var c = _factory.Services.GetRequiredService<ChatDbConnectionFactory>().CreateConnection();
        return await c.ExecuteScalarAsync<long>(sql, args);
    }

    private async Task ChatExecuteAsync(string sql, object? args = null)
    {
        using var c = _factory.Services.GetRequiredService<ChatDbConnectionFactory>().CreateConnection();
        await c.ExecuteAsync(sql, args);
    }

    [Fact]
    public async Task A_new_user_with_the_same_id_after_a_restore_sees_nothing_of_the_others_chats()
    {
        var fileName = await SnapshotAsync();
        var carol = await CreateUserAsync("carol");
        var conversation = await ConverseAsync(carol.Id);
        (await SeesAsync(carol.Id, conversation)).Should().Be((1, true, true, true));
        await ChatExecuteAsync(
            @"INSERT INTO dream_run (id, ""trigger"", mode, state, started_by_user_id, created_at) VALUES ('run', 'manual', 'x', 'done', @id, '2026-01-01')",
            new { id = carol.Id });
        await ChatExecuteAsync("INSERT OR IGNORE INTO dream_settings (id) VALUES (1); UPDATE dream_settings SET updated_by = @id", new { id = carol.Id });
        (await ChatScalarAsync("SELECT COUNT(*) FROM dream_settings WHERE updated_by = @id", new { id = carol.Id })).Should().Be(1);

        await RestoreAsync(fileName);
        var dan = await CreateUserAsync("dan");
        dan.Id.Should().Be(carol.Id, "the ids of the restored database start again where the snapshot's did: that is the point of this test");

        (await SeesAsync(dan.Id, conversation)).Should().Be((0, false, false, false), "another person's chats and choices are not his");
        (await ChatScalarAsync("SELECT COUNT(*) FROM chat_conversation")).Should().Be(1, "nothing is deleted: the conversation is Carol's still");
        (await ChatScalarAsync("SELECT COUNT(*) FROM dream_run WHERE started_by_user_id IS NOT NULL")).Should().Be(0,
            "a number that names another person now says nothing about who did it");
        (await ChatScalarAsync("SELECT COUNT(*) FROM dream_settings WHERE updated_by IS NOT NULL")).Should().Be(0);
    }

    [Fact]
    public async Task A_restore_interrupted_right_after_the_swap_still_names_the_accounts_that_changed()
    {
        var fileName = await SnapshotAsync();
        var carol = await CreateUserAsync("carol");
        await ChatExecuteAsync(
            @"INSERT INTO dream_run (id, ""trigger"", mode, state, started_by_user_id, created_at) VALUES ('run', 'manual', 'x', 'done', @id, '2026-01-01')",
            new { id = carol.Id });
        var mark = Path.Combine(_factory.DataPath, "database-replaced.pending");
        string? atTheSwap = null;
        _factory.Services.GetRequiredService<SnapshotService>().AfterCommit = () => atTheSwap = File.ReadAllText(mark);
        await RestoreAsync(fileName);

        // As if the process had died right after the swap: only what was on disk at that moment is there for the next start.
        await ChatExecuteAsync("UPDATE dream_run SET started_by_user_id = @id", new { id = carol.Id });
        File.WriteAllText(mark, atTheSwap!);
        await ApiStartWork.InitializeChatAsync(_factory.Services);

        (await ChatScalarAsync("SELECT COUNT(*) FROM dream_run WHERE started_by_user_id IS NOT NULL")).Should().Be(0);
    }

    private sealed class FailingAfterSwap(ISealedRestoreHooks inner) : ISealedRestoreHooks
    {
        public Task BeforeSwapAsync(Microsoft.Data.Sqlite.SqliteConnection staged, byte[] stagedMasterDek, CancellationToken ct) =>
            inner.BeforeSwapAsync(staged, stagedMasterDek, ct);

        public Task AfterSwapAsync(CancellationToken ct) => throw new IOException("the boot store cannot be written");
    }

    [Fact]
    public async Task A_boot_store_that_cannot_be_rewritten_after_the_swap_does_not_report_the_restore_as_failed()
    {
        var fileName = await SnapshotAsync();
        var snapshots = _factory.Services.GetRequiredService<SnapshotService>();
        snapshots.SealedHooks = new FailingAfterSwap(snapshots.SealedHooks!);

        var response = await _client.PostAsJsonAsync("/api/snapshots/restore",
            new { fileName, masterPassword = Password, createBackupFirst = false, mode = "standalone" });

        var body = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, body);
        JsonDocument.Parse(body).RootElement.GetProperty("warnings").GetArrayLength().Should().BeGreaterThan(0);
        (await _factory.Services.GetRequiredService<SessionService>().UnlockAsync(Password)).Should().BeTrue("the restored node opens");
    }

    [Fact]
    public async Task A_restore_that_could_not_swap_the_database_names_no_account_as_replaced()
    {
        var fileName = await SnapshotAsync();
        await CreateUserAsync("carol");
        _factory.Services.GetRequiredService<SnapshotService>().LiveSwapDrainTimeout = TimeSpan.FromMilliseconds(500);
        var hook = new FailingHook { Fail = false };

        using (var held = _factory.Services.GetRequiredService<IDbConnectionFactory>().CreateConnection())
        {
            var response = await _client.PostAsJsonAsync("/api/snapshots/restore",
                new { fileName, masterPassword = Password, createBackupFirst = false, mode = "standalone" });
            response.StatusCode.Should().Be(HttpStatusCode.BadRequest, "the database is in use: nothing was changed");
        }

        DatabaseReplaced.IsPending(_factory.DataPath).Should().BeFalse("the attempt takes back what it put down: nothing was replaced");
    }

    [Fact]
    public async Task A_restore_that_could_not_swap_takes_back_only_what_it_put_down()
    {
        var fileName = await SnapshotAsync();
        await CreateUserAsync("carol");
        var path = _factory.DataPath;
        DatabaseReplaced.Mark(path, [41L]);   // an earlier replacement that is not followed through yet
        var mark = Path.Combine(path, "database-replaced.pending");
        var before = File.ReadAllText(mark);
        _factory.Services.GetRequiredService<SnapshotService>().LiveSwapDrainTimeout = TimeSpan.FromMilliseconds(500);

        using (var held = _factory.Services.GetRequiredService<IDbConnectionFactory>().CreateConnection())
        {
            var response = await _client.PostAsJsonAsync("/api/snapshots/restore",
                new { fileName, masterPassword = Password, createBackupFirst = false, mode = "standalone" });
            response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        }

        File.ReadAllText(mark).Should().Be(before);
    }

    [Fact]
    public async Task A_mark_that_cannot_be_read_stops_no_start_and_no_restore_writes_over_it()
    {
        var path = _factory.DataPath;
        var mark = Path.Combine(path, "database-replaced.pending");
        DatabaseReplaced.Mark(path, [3L]);
        var written = File.ReadAllText(mark);
        var hook = new FailingHook { Fail = false };

        using (new FileStream(mark, FileMode.Open, FileAccess.Read, FileShare.None))   // another program holds it
        {
            (await DatabaseReplaced.RunHooksAsync(path, null, [hook])).Should().BeFalse("who was replaced is not known: nothing is bound");
            hook.Seen.Should().BeEmpty("the step ran, with nobody named");
            var another = () => DatabaseReplaced.Expect(path, null, Guid.NewGuid(), [9L]);
            another.Should().Throw<InvalidOperationException>("the restore is refused rather than the mark lost");
            await ApiStartWork.InitializeChatAsync(_factory.Services);
        }

        File.ReadAllText(mark).Should().Be(written);
        (await DatabaseReplaced.RunHooksAsync(path, null, [hook])).Should().BeTrue();
        hook.Seen.Should().BeEquivalentTo([3L]);
    }

    [Fact]
    public async Task A_damaged_mark_is_not_written_over_by_a_restore_and_goes_once_the_steps_have_run()
    {
        var path = _factory.DataPath;
        var mark = Path.Combine(path, "database-replaced.pending");
        File.WriteAllText(mark, "{ half a");
        var hook = new FailingHook { Fail = false };

        var restore = () => DatabaseReplaced.Expect(path, null, Guid.NewGuid(), [9L]);
        restore.Should().Throw<InvalidOperationException>();
        File.ReadAllText(mark).Should().Be("{ half a");

        (await DatabaseReplaced.RunHooksAsync(path, null, [hook])).Should().BeTrue();
        hook.Seen.Should().BeEmpty();
        DatabaseReplaced.IsPending(path).Should().BeFalse();
    }

    [Fact]
    public async Task The_same_person_keeps_their_chats_through_a_restore()
    {
        var carol = await CreateUserAsync("carol");
        var fileName = await SnapshotAsync();
        var conversation = await ConverseAsync(carol.Id);

        await RestoreAsync(fileName);

        (await SeesAsync(carol.Id, conversation)).Should().Be((1, true, true, true));
    }

    [Fact]
    public async Task Conversations_written_before_people_were_recorded_get_their_person_at_the_next_start()
    {
        var carol = await CreateUserAsync("carol");
        await ChatExecuteAsync(
            "INSERT INTO chat_conversation (id, user_id, title, created_at, updated_at) VALUES (@id, @user, 'old', '2026-01-01', '2026-01-01')",
            new { id = Guid.NewGuid().ToString(), user = carol.Id });
        await ChatExecuteAsync("INSERT INTO chat_user_settings (user_id, auto_approve_writes) VALUES (@user, 1)", new { user = carol.Id });

        await ApiStartWork.InitializeChatAsync(_factory.Services);

        (await InScopeAsync(async sp => (await sp.GetRequiredService<ChatConversationRepository>().ListByUserAsync(carol.Id)).Count)).Should().Be(1);
        (await InScopeAsync(sp => sp.GetRequiredService<ChatSettingsRepository>().GetAutoApproveWritesAsync(carol.Id))).Should().BeTrue();
    }

    private sealed class FailingHook : IDatabaseReplacedHook
    {
        public bool Fail = true;
        public IReadOnlyCollection<long>? Seen;

        public Task AfterDatabaseReplacedAsync(IReadOnlyCollection<long> replacedAccounts, CancellationToken ct)
        {
            Seen = replacedAccounts;
            return Fail ? throw new IOException("busy") : Task.CompletedTask;
        }
    }

    [Fact]
    public async Task A_step_that_fails_stays_pending_and_runs_again_with_the_same_accounts()
    {
        var path = _factory.DataPath;
        var hook = new FailingHook();
        DatabaseReplaced.Mark(path, [3L]);
        DatabaseReplaced.Mark(path, [5L]);   // a second restore before the first was followed through

        (await DatabaseReplaced.RunHooksAsync(path, null, [hook])).Should().BeFalse();
        DatabaseReplaced.IsPending(path).Should().BeTrue();

        hook.Fail = false;
        (await DatabaseReplaced.RunHooksAsync(path, null, [hook])).Should().BeTrue();
        hook.Seen.Should().BeEquivalentTo([3L, 5L]);
        DatabaseReplaced.IsPending(path).Should().BeFalse();
    }

    [Fact]
    public async Task Accounts_expected_by_a_swap_count_once_the_node_has_the_new_id_and_never_when_it_does_not()
    {
        var path = _factory.DataPath;
        var (old, swapped, never) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        var hook = new FailingHook();

        DatabaseReplaced.Expect(path, old, never, [7L]);     // a swap that did not happen
        DatabaseReplaced.Expect(path, old, swapped, [8L]);   // and one that did, with nothing run after it
        (await DatabaseReplaced.RunHooksAsync(path, swapped, [hook])).Should().BeFalse();
        hook.Seen.Should().BeEquivalentTo([8L]);

        // A later restore gives the node yet another id before the step succeeded.
        DatabaseReplaced.Expect(path, swapped, Guid.NewGuid(), [9L]);
        hook.Fail = false;
        (await DatabaseReplaced.RunHooksAsync(path, Guid.NewGuid(), [hook])).Should().BeTrue();
        hook.Seen.Should().BeEquivalentTo([8L], "what happened stays certain");
    }

    [Fact]
    public async Task A_node_that_cannot_lock_itself_after_the_restore_does_not_report_it_as_failed()
    {
        var fileName = await SnapshotAsync();
        var session = _factory.Services.GetRequiredService<SessionService>();
        var fail = true;
        session.Locked += () => { if (fail) { fail = false; throw new InvalidOperationException("a subscriber of the lock failed"); } };

        var response = await _client.PostAsJsonAsync("/api/snapshots/restore",
            new { fileName, masterPassword = Password, createBackupFirst = false, mode = "standalone" });

        var body = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, body);
        JsonDocument.Parse(body).RootElement.GetProperty("warnings").GetArrayLength().Should().BeGreaterThan(0);
    }

    [Fact]
    public async Task A_step_that_is_done_does_not_run_again_with_one_that_is_not()
    {
        var path = _factory.DataPath;
        var (done, failing) = (new CountingHook(), new FailingHook());
        DatabaseReplaced.Mark(path, [3L]);

        (await DatabaseReplaced.RunHooksAsync(path, null, [done, failing])).Should().BeFalse();
        failing.Fail = false;
        (await DatabaseReplaced.RunHooksAsync(path, null, [done, failing])).Should().BeTrue();
        done.Runs.Should().Be(1, "it succeeded the first time");

        DatabaseReplaced.Mark(path, [4L]);   // another replacement is everybody's again
        (await DatabaseReplaced.RunHooksAsync(path, null, [done, failing])).Should().BeTrue();
        done.Runs.Should().Be(2);
    }

    private sealed class CountingHook : IDatabaseReplacedHook
    {
        public int Runs;

        public Task AfterDatabaseReplacedAsync(IReadOnlyCollection<long> replacedAccounts, CancellationToken ct)
        {
            Runs++;
            return Task.CompletedTask;
        }
    }

    [Fact]
    public async Task While_a_step_is_pending_a_start_does_not_give_unrecorded_conversations_to_the_holder_of_the_id()
    {
        var dan = await CreateUserAsync("dan");
        await ChatExecuteAsync(
            "INSERT INTO chat_conversation (id, user_id, title, created_at, updated_at) VALUES (@id, @user, 'old', '2026-01-01', '2026-01-01')",
            new { id = Guid.NewGuid().ToString(), user = dan.Id });
        DatabaseReplaced.Mark(_factory.DataPath, [dan.Id]);

        await ApiStartWork.InitializeChatAsync(_factory.Services);

        DatabaseReplaced.IsPending(_factory.DataPath).Should().BeFalse("the step ran at the start");
        (await InScopeAsync(async sp => (await sp.GetRequiredService<ChatConversationRepository>().ListByUserAsync(dan.Id)).Count))
            .Should().Be(0, "the conversation was there before the database was replaced: it is not the newcomer's");
    }
}
