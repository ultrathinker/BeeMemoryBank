using BeeMemoryBank.Core.Exceptions;
using BeeMemoryBank.Core.Interfaces;
using BeeMemoryBank.Core.Models;
using Dapper;
using Microsoft.Data.Sqlite;

namespace BeeMemoryBank.Storage.Sqlite;

public class UserRepository(DbConnectionFactory factory) : BaseRepository(factory), IUserRepository
{
    private const string SelectColumns =
        @"id AS Id, COALESCE(NULLIF(person_id, ''), '00000000-0000-0000-0000-000000000000') AS PersonId, username AS Username, display_name AS DisplayName,
          password_hash AS PasswordHash, role AS Role, key_slot_id AS KeySlotId,
          is_active AS IsActive, chat_access AS ChatAccess, created_at AS CreatedAt, last_login_at AS LastLoginAt,
          security_stamp AS SecurityStamp, password_hint AS PasswordHint, replicated AS Replicated, account_state AS AccountState,
          password_set_by AS PasswordSetBy, password_set_at AS PasswordSetAt,
          CASE access_mode WHEN 'all' THEN 'all' ELSE 'listed' END AS AccessMode";

    public async Task<User?> GetByUsernameAsync(string username)
    {
        using var conn = OpenConnection();
        return await conn.QuerySingleOrDefaultAsync<User>(
            $"SELECT {SelectColumns} FROM tbl_user WHERE username = @username AND is_active = 1",
            new { username });
    }

    public async Task<User?> GetByIdAsync(int id)
    {
        using var conn = OpenConnection();
        return await conn.QuerySingleOrDefaultAsync<User>(
            $"SELECT {SelectColumns} FROM tbl_user WHERE id = @id AND is_active = 1",
            new { id });
    }

    public async Task<List<User>> ListActiveAsync()
    {
        using var conn = OpenConnection();
        return (await conn.QueryAsync<User>(
            $"SELECT {SelectColumns} FROM tbl_user WHERE is_active = 1 ORDER BY created_at")).ToList();
    }

    public async Task<int> CreateAsync(User user)
    {
        // Stamp every new user immediately so the login cookie has a claim to validate against.
        if (string.IsNullOrEmpty(user.SecurityStamp))
            user.SecurityStamp = GenerateStamp();
        if (user.PersonId == Guid.Empty)
            user.PersonId = Guid.NewGuid();

        using var conn = OpenConnection();
        return await conn.ExecuteScalarAsync<int>(
            @"INSERT INTO tbl_user (person_id, username, display_name, password_hash, role, key_slot_id, is_active, chat_access, created_at, last_login_at, security_stamp, password_hint, replicated, access_mode, password_set_by, password_set_at)
              VALUES (@PersonId, @Username, @DisplayName, @PasswordHash, @Role, @KeySlotId, @IsActive, @ChatAccess, @CreatedAt, @LastLoginAt, @SecurityStamp, @PasswordHint, @Replicated, @AccessMode, @PasswordSetBy, @PasswordSetAt);
              SELECT last_insert_rowid()",
            user);
    }

    public async Task UpdateAsync(User user)
    {
        using var conn = OpenConnection();
        await conn.ExecuteAsync(
            @"UPDATE tbl_user SET display_name = @DisplayName, role = @Role,
              key_slot_id = @KeySlotId, password_hash = @PasswordHash,
              is_active = @IsActive, chat_access = @ChatAccess, password_hint = @PasswordHint,
              -- An update of an account only ever restricts it: opening the whole vault is its own action (IFolderAclRepository.SetAccessModeAsync),
              -- so an object that was read before somebody restricted the account cannot undo that.
              access_mode = CASE WHEN @AccessMode = 'all' THEN access_mode ELSE 'listed' END
              WHERE id = @Id",
            new
            {
                user.Id, user.DisplayName, user.Role,
                user.KeySlotId, user.PasswordHash, user.AccessMode,
                user.PasswordHint,
                IsActive = user.IsActive ? 1 : 0,
                ChatAccess = user.ChatAccess ? 1 : 0
            });
    }

    public async Task DeleteAsync(int id, string releasedUsername)
    {
        using var conn = OpenConnection();
        try
        {
            await conn.ExecuteAsync(
                "UPDATE tbl_user SET is_active = 0, username = @releasedUsername WHERE id = @id",
                new { id, releasedUsername });
        }
        catch (SqliteException ex) when (ex.SqliteErrorCode == 19)
        {
            // The caller retries this with a fresh suffix, so it needs to recognise it: the
            // exception TYPE carries that signal, and the message is for humans (it is what an
            // operator sees when all the retries run out) -- don't turn it into a machine token.
            throw new UsernameConflictException(
                $"Username '{releasedUsername}' is already taken.", ex);
        }
    }

    public async Task UpdateLastLoginAsync(int id)
    {
        using var conn = OpenConnection();
        await conn.ExecuteAsync(
            "UPDATE tbl_user SET last_login_at = @now WHERE id = @id",
            new { now = UtcNow(), id });
    }

    public async Task RepointKeySlotAsync(int oldSlotId, int newSlotId)
    {
        using var conn = OpenConnection();
        await conn.ExecuteAsync(
            "UPDATE tbl_user SET key_slot_id = @newSlotId WHERE key_slot_id = @oldSlotId",
            new { oldSlotId, newSlotId });
    }

    // The WHERE clause re-checks every precondition the caller validated before spending
    // ~100ms in Argon2id, so a concurrent login or an admin demote/deactivate in that window
    // loses the race instead of being silently overwritten. Only key_slot_id is written.
    public async Task<bool> TryAssignKeySlotAsync(int userId, int slotId)
    {
        using var conn = OpenConnection();
        var rows = await conn.ExecuteAsync(
            @"UPDATE tbl_user SET key_slot_id = @slotId
              WHERE id = @userId AND key_slot_id IS NULL AND role = 'superadmin' AND is_active = 1 AND account_state = 'active'",
            new { userId, slotId });
        return rows > 0;
    }

    public async Task SetPasswordSetterAsync(int userId, string setByPersonId)
    {
        using var conn = OpenConnection();
        await conn.ExecuteAsync("UPDATE tbl_user SET password_set_by = @setByPersonId, password_set_at = @now WHERE id = @userId",
            new { userId, setByPersonId, now = DateTime.UtcNow.ToString("O") });
    }

    // Writes only the columns a password replacement owns, and only while the row is what the replacement loaded (see the interface).
    public async Task<bool> TryReplacePasswordAsync(int userId, string expectedRole, int? expectedKeySlotId, int? newKeySlotId, string passwordHash, bool setHint, string? passwordHint)
    {
        using var conn = OpenConnection();
        var rows = await conn.ExecuteAsync(
            @"UPDATE tbl_user SET password_hash = @passwordHash, key_slot_id = @newKeySlotId,
                  password_hint = CASE WHEN @setHint = 1 THEN @passwordHint ELSE password_hint END
              WHERE id = @userId AND role = @expectedRole AND key_slot_id IS @expectedKeySlotId AND is_active = 1 AND account_state = 'active'",
            new { userId, expectedRole, expectedKeySlotId, newKeySlotId, passwordHash, setHint = setHint ? 1 : 0, passwordHint });
        return rows > 0;
    }

    public async Task ClearKeySlotAsync(int slotId)
    {
        using var conn = OpenConnection();
        await conn.ExecuteAsync(
            "UPDATE tbl_user SET key_slot_id = NULL WHERE key_slot_id = @slotId",
            new { slotId });
    }

    public async Task<List<int>> GetUserIdsByRoleAsync(string role)
    {
        using var conn = OpenConnection();
        // COLLATE NOCASE matches tbl_role.name's own collation — a role stored as "user" and a
        // tbl_user.role of "User" are the same role everywhere else, so they must be here too.
        return (await conn.QueryAsync<int>(
            "SELECT id FROM tbl_user WHERE role = @role COLLATE NOCASE AND is_active = 1",
            new { role })).ToList();
    }

    public async Task<Dictionary<string, int>> CountActiveUsersPerRoleAsync()
    {
        using var conn = OpenConnection();
        var rows = await conn.QueryAsync<(string Role, int Count)>(
            "SELECT role AS Role, COUNT(*) AS Count FROM tbl_user WHERE is_active = 1 GROUP BY role COLLATE NOCASE");
        return rows.ToDictionary(r => r.Role, r => r.Count, StringComparer.OrdinalIgnoreCase);
    }

    // NOTE: no is_active filter — deletion bumps the stamp, so a pre-deletion cookie must
    // still resolve here to be rejected on mismatch. Only a truly absent row returns null.
    public async Task<string?> GetSecurityStampAsync(int id)
    {
        using var conn = OpenConnection();
        return await conn.ExecuteScalarAsync<string?>(
            "SELECT security_stamp FROM tbl_user WHERE id = @id",
            new { id });
    }

    public async Task<string> BumpSecurityStampAsync(int id)
    {
        var stamp = GenerateStamp();
        using var conn = OpenConnection();
        await conn.ExecuteAsync(
            "UPDATE tbl_user SET security_stamp = @stamp WHERE id = @id",
            new { stamp, id });
        return stamp;
    }

    // The hint is read without any key: tbl_user is node-local plaintext, which is what lets the sign-in page show
    // it while the vault is locked. Active users only, exactly like GetByUsernameAsync, so a deleted account's hint
    // is not a way to probe who used to exist.
    public async Task<string?> GetPasswordHintAsync(string username)
    {
        using var conn = OpenConnection();
        return await conn.QuerySingleOrDefaultAsync<string?>(
            "SELECT password_hint FROM tbl_user WHERE username = @username COLLATE NOCASE AND is_active = 1",
            new { username });
    }

    public async Task SetPasswordHintAsync(int id, string? hint)
    {
        using var conn = OpenConnection();
        await conn.ExecuteAsync(
            "UPDATE tbl_user SET password_hint = @hint WHERE id = @id",
            new { id, hint });
    }

    /// <summary>32 lowercase hex chars, matching the migration's lower(hex(randomblob(16))).</summary>
    private static string GenerateStamp()
    {
        var bytes = System.Security.Cryptography.RandomNumberGenerator.GetBytes(16);
        return Convert.ToHexString(bytes).ToLowerInvariant();
    }
}
