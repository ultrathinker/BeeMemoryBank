using System.Globalization;
using BeeMemoryBank.Core.Interfaces;
using BeeMemoryBank.Storage.Sqlite;
using Dapper;

namespace BeeMemoryBank.Api.Services;

/// <summary>
/// Whose a row of chat.db is. chat.db stays when the vault database is restored, and account ids start again from the restored ones, so a conversation
/// and a person's own chat choices carry the person id (<c>tbl_user.person_id</c>) beside the account id, and are read for both
/// (<see cref="PersonOfAsync"/>). The other account ids chat.db keeps say only who did something (a Dream run, a provider's approval); after a
/// restore gave an id to somebody else they are cleared.
/// </summary>
public sealed class ChatOwnership(ChatDbConnectionFactory chatFactory, IDbConnectionFactory vault) : IDatabaseReplacedHook, IPersonRemovedHook
{
    /// <summary>What an id without an account reads as: no row has it.</summary>
    private const string NoAccount = "no-account";

    private static readonly (string Table, string Column)[] Attributions =
    [
        ("dream_run", "started_by_user_id"),
        ("dream_advice", "status_by_user_id"),
        ("dream_rule", "created_by_user_id"),
        ("dream_settings", "updated_by"),
        ("chat_provider", "approved_by"),
    ];

    private static readonly string[] OwnedTables = ["chat_conversation", "chat_user_settings"];

    /// <summary>The person the account id names now.</summary>
    internal static async Task<string> PersonOfAsync(IUserRepository users, int userId) =>
        (await users.GetByIdAsync(userId))?.PersonId.ToString("D") ?? NoAccount;

    /// <summary>
    /// Gives the rows written before persons were recorded (an older version wrote them) the person their account id names now. Only when no replacement
    /// of the database waits to be followed through: then the id may name somebody else. A row that names no account gets no person, for good.
    /// </summary>
    public async Task BindAsync()
    {
        List<(long Id, string PersonId)> people;
        using (var conn = vault.CreateConnection())
            people = (await conn.QueryAsync<(long, string)>("SELECT id, person_id FROM tbl_user WHERE person_id <> ''")).AsList();

        using var chat = chatFactory.CreateConnection();
        using var tx = chat.BeginWriteTransaction();
        foreach (var table in OwnedTables)
        {
            foreach (var (id, person) in people)
                await chat.ExecuteAsync($"UPDATE {table} SET person_id = @person WHERE user_id = @id AND person_id IS NULL",
                    new { id, person = Guid.Parse(person).ToString("D") }, tx);
            await chat.ExecuteAsync($"UPDATE {table} SET person_id = '' WHERE person_id IS NULL", transaction: tx);
        }
        foreach (var (id, person) in people)
            await chat.ExecuteAsync("UPDATE chat_provider SET approved_by_person = @person WHERE approved_by = @id AND approved_by_person IS NULL",
                new { id, person = Guid.Parse(person).ToString("D") }, tx);
        tx.Commit();
    }

    /// <summary>
    /// Their conversations (article texts may be quoted in them), their own chat choices and the approvals they gave to AI providers go: nobody else
    /// can read them, and an approval would keep note text going where the person who left decided.
    /// </summary>
    public async Task AfterPersonRemovedAsync(Guid personId, DateTime before, bool settingsToo, CancellationToken ct)
    {
        var person = personId.ToString("D");
        using var chat = chatFactory.CreateConnection();
        using var tx = chat.BeginWriteTransaction();

        var conversations = (await chat.QueryAsync<(string Id, string CreatedAt)>(
                "SELECT id, created_at FROM chat_conversation WHERE person_id = @person COLLATE NOCASE", new { person }, tx))
            .Where(c => Older(c.CreatedAt, before)).Select(c => c.Id).ToList();
        foreach (var id in conversations)
        {
            await chat.ExecuteAsync(
                "DELETE FROM chat_attachment WHERE message_id IN (SELECT id FROM chat_message WHERE conversation_id = @id)", new { id }, tx);
            await chat.ExecuteAsync("DELETE FROM chat_message WHERE conversation_id = @id", new { id }, tx);
            await chat.ExecuteAsync("DELETE FROM chat_conversation WHERE id = @id", new { id }, tx);
        }
        if (settingsToo)
            await chat.ExecuteAsync("DELETE FROM chat_user_settings WHERE person_id = @person COLLATE NOCASE", new { person }, tx);

        var approvals = (await chat.QueryAsync<(string Id, string? ApprovedAt)>(
                "SELECT id, approved_at FROM chat_provider WHERE approved_by_person = @person COLLATE NOCASE", new { person }, tx))
            .Where(p => p.ApprovedAt is not null && Older(p.ApprovedAt, before)).Select(p => p.Id).ToList();
        foreach (var id in approvals)
            await chat.ExecuteAsync(
                @"UPDATE chat_provider SET approval_ciphertext = NULL, approval_iv = NULL, approval_key_v = NULL, approved_host = NULL,
                         approved_by = NULL, approved_by_person = NULL, approved_at = NULL WHERE id = @id", new { id }, tx);
        tx.Commit();
    }

    /// <summary>A time that cannot be read counts as old: what belongs to a removed person goes rather than stays.</summary>
    private static bool Older(string at, DateTime before) =>
        !DateTime.TryParse(at, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var made) || made.ToUniversalTime() <= before.ToUniversalTime();

    public async Task AfterDatabaseReplacedAsync(IReadOnlyCollection<long> replacedAccounts, CancellationToken ct)
    {
        if (replacedAccounts.Count == 0) return;

        using var chat = chatFactory.CreateConnection();
        using var tx = chat.BeginWriteTransaction();
        foreach (var table in OwnedTables)
            await chat.ExecuteAsync($"UPDATE {table} SET person_id = '' WHERE person_id IS NULL AND user_id IN @replacedAccounts",
                new { replacedAccounts }, tx);
        foreach (var (table, column) in Attributions)
            await chat.ExecuteAsync($"UPDATE {table} SET {column} = NULL WHERE {column} IN @replacedAccounts", new { replacedAccounts }, tx);
        tx.Commit();
    }
}
