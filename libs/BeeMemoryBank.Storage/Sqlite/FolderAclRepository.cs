using BeeMemoryBank.Core.Interfaces;
using BeeMemoryBank.Core.Models;
using Dapper;

namespace BeeMemoryBank.Storage.Sqlite;

public class FolderAclRepository(DbConnectionFactory factory) : BaseRepository(factory), IFolderAclRepository
{
    private const string SelectCols =
        @"rowid AS Id, user_id AS UserId,
          folder_id AS FolderId, effect AS Effect,
          is_read_only AS IsReadOnly, created_at AS CreatedAt";

    // The person's rules: the ones on a folder row, and the ones that lost theirs and keep its path (KeptPath).
    private const string SelectUnion =
        $@"SELECT {SelectCols}, NULL AS KeptPath FROM tbl_folder_acl_entry WHERE user_id = @userId
           UNION ALL
           SELECT {SelectCols}, folder_path AS KeptPath FROM tbl_folder_acl_path WHERE user_id = @userId";

    private static readonly string[] Tables = ["tbl_folder_acl_entry", "tbl_folder_acl_path"];

    public async Task<List<FolderAclEntry>> GetByUserIdAsync(int userId)
    {
        using var conn = OpenConnection();
        return (await conn.QueryAsync<FolderAclEntry>(SelectUnion, new { userId })).ToList();
    }

    public async Task AddAsync(FolderAclEntry entry)
    {
        using var conn = OpenConnection();
        await conn.ExecuteAsync(
            @"INSERT INTO tbl_folder_acl_entry (user_id, folder_id, effect, is_read_only, created_at)
              VALUES (@UserId, @FolderId, @Effect, @IsReadOnly, @CreatedAt)",
            new
            {
                entry.UserId,
                entry.FolderId,
                Effect = entry.Effect.ToString().ToLowerInvariant(),
                IsReadOnly = entry.IsReadOnly ? 1 : 0,
                entry.CreatedAt
            });
    }

    public async Task SetReadOnlyAsync(int userId, Guid folderId, AclEffect effect, bool isReadOnly)
    {
        // Only a rule on a folder row: one kept by path is the restriction itself, and can only be removed.
        using var conn = OpenConnection();
        await conn.ExecuteAsync(
            @"UPDATE tbl_folder_acl_entry
                 SET is_read_only = @IsReadOnly
               WHERE user_id = @userId
                 AND folder_id = @folderId
                 AND effect = @effect",
            new
            {
                userId,
                folderId,
                effect = effect.ToString().ToLowerInvariant(),
                IsReadOnly = isReadOnly ? 1 : 0
            });
    }

    public async Task RemoveByUserAndFolderAsync(int userId, Guid folderId)
    {
        using var conn = OpenConnection();
        using var tx = conn.BeginWriteTransaction();
        foreach (var table in Tables)
            await conn.ExecuteAsync(
                $"DELETE FROM {table} WHERE user_id = @userId AND folder_id = @folderId",
                new { userId, folderId }, tx);

        // Removing the rules of a folder that is there lifts what earlier folders of its path left behind: they would go on applying to it.
        // Removing the rules of an earlier folder touches nothing of the one that is there.
        var path = await conn.ExecuteScalarAsync<string?>(
            "SELECT path FROM tbl_folder WHERE id = @folderId AND status = 'A'", new { folderId }, tx);
        if (path is not null)
        {
            await conn.ExecuteAsync(
                @"DELETE FROM tbl_folder_acl_entry WHERE user_id = @userId
                      AND folder_id IN (SELECT id FROM tbl_folder WHERE path = @path AND status <> 'A')", new { userId, path }, tx);
            await conn.ExecuteAsync("DELETE FROM tbl_folder_acl_path WHERE user_id = @userId AND folder_path = @path", new { userId, path }, tx);
        }
        tx.Commit();
    }

    public async Task SetAccessModeAsync(int userId, string accessMode)
    {
        if (!AccessModes.IsValid(accessMode))
            throw new ArgumentException($"Access mode must be '{AccessModes.All}' or '{AccessModes.Listed}'.");
        using var conn = OpenConnection();
        using var tx = conn.BeginWriteTransaction();
        if (accessMode == AccessModes.All)
            foreach (var table in Tables)
                await conn.ExecuteAsync($"DELETE FROM {table} WHERE user_id = @userId AND effect = 'allow'", new { userId }, tx);
        await conn.ExecuteAsync("UPDATE tbl_user SET access_mode = @accessMode WHERE id = @userId", new { userId, accessMode }, tx);
        tx.Commit();
    }

    public async Task<List<FolderAclMarkRow>> ListMarkRowsAsync()
    {
        // One join, three tables: the rule, who it belongs to and the folder's CURRENT path.
        // Inactive users (a deleted account keeps its rows) and superadmins (they bypass folder
        // rules, so a row left from before a promotion is inert) are left out, and so are
        // soft-deleted folders.
        using var conn = OpenConnection();
        return (await conn.QueryAsync<FolderAclMarkRow>(
            @"SELECT 'user'                  AS SubjectType,
                     CAST(a.user_id AS TEXT) AS SubjectId,
                     u.username              AS SubjectName,
                     a.folder_id             AS FolderId,
                     f.path                  AS FolderPath,
                     a.effect                AS Effect,
                     a.is_read_only          AS IsReadOnly
                FROM tbl_folder_acl_entry a
                JOIN tbl_user   u ON u.id = a.user_id AND u.is_active = 1
                                 AND u.role <> @superadmin COLLATE NOCASE
                JOIN tbl_folder f ON f.id = a.folder_id AND f.status = 'A'
               ORDER BY f.path, u.username",
            new { superadmin = UserRoles.Superadmin })).ToList();
    }

    public async Task<List<int>> GetUserIdsByFolderIdAsync(Guid folderId)
    {
        using var conn = OpenConnection();
        return (await conn.QueryAsync<int>(
            @"SELECT user_id FROM tbl_folder_acl_entry WHERE folder_id = @folderId
              UNION SELECT user_id FROM tbl_folder_acl_path WHERE folder_id = @folderId",
            new { folderId })).ToList();
    }
}
