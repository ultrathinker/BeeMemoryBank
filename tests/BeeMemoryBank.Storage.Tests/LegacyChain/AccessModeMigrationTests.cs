using BeeMemoryBank.Core.Interfaces;
using BeeMemoryBank.Core.Models;
using BeeMemoryBank.Core.Services;
using BeeMemoryBank.Storage.Sqlite;
using BeeMemoryBank.Tests.Shared;
using Dapper;
using Microsoft.Extensions.DependencyInjection;

namespace BeeMemoryBank.Storage.Tests.Squash;

/// <summary>053 writes down what each role and account could see already, so nobody's access changes with the update.</summary>
public sealed class AccessModeMigrationTests : SquashTestBase
{
    private const string Undo053 =
        "DROP TRIGGER trg_access_user_allow; DROP TRIGGER trg_access_role_allow; " +
        "DROP TABLE tbl_folder_acl_path; DROP TABLE tbl_role_folder_acl_path; " +
        "ALTER TABLE tbl_user DROP COLUMN access_mode; ALTER TABLE tbl_role DROP COLUMN access_mode;";

    private static readonly string[] Probes = ["/A", "/A/Sub", "/B", "/C", "/D", "/Other"];

    private sealed record Row(string Folder, string Effect, bool ReadOnly = false);

    private static readonly Row[][] RoleRows =
    [
        [],
        [new("/A", "allow")],
        [new("/B", "deny")],
        [new("/A", "allow", true), new("/B", "deny")],
    ];

    private static readonly Row[][] UserRows =
    [
        [],
        [new("/C", "allow")],
        [new("/A", "deny")],
        [new("/C", "allow", true), new("/D", "deny")],
    ];

    [Fact]
    public async Task Migration_053_is_registered_as_additive()
    {
        MigrationRunner.AdditiveMigrations.Should().Contain(53);
        var path = await CurrentSchemaDbAsync(NewDbPath());
        using var factory = new DbConnectionFactory(path);
        using var conn = factory.CreateConnection();
        MigrationRunner.JudgeDatabase(conn).Should().BeNull("a backup of this program restores");
    }

    [Fact]
    public async Task Upgrading_changes_nobodys_access()
    {
        var path = await CurrentSchemaDbAsync(NewDbPath());
        Run(path, Undo053);
        SetLedger(path, ExpectedMigrations.UpTo(51));

        var expected = new Dictionary<int, string>();
        var folders = Probes.Where(p => p != "/A/Sub" && p != "/Other").ToDictionary(p => p, _ => Guid.NewGuid());
        using (var factory = new DbConnectionFactory(path))
        using (var conn = factory.CreateConnection())
        {
            DapperConfig.Configure();
            const string now = "2026-12-01T00:00:00Z";
            foreach (var (folderPath, id) in folders)
                conn.Execute("INSERT INTO tbl_folder (id, path, name, parent_path, created_at, updated_at) VALUES (@id, @folderPath, @folderPath, '/', @now, @now)",
                    new { id, folderPath, now });

            var userId = 0;
            foreach (var basePolicy in new[] { "open", "closed" })
                for (var r = 0; r < RoleRows.Length; r++)
                {
                    var role = $"role-{basePolicy}-{r}";
                    conn.Execute("INSERT INTO tbl_role (name, display_name, base_policy, created_at, updated_at) VALUES (@role, @role, @basePolicy, @now, @now)",
                        new { role, basePolicy, now });
                    foreach (var row in RoleRows[r])
                        conn.Execute("INSERT INTO tbl_role_folder_acl_entry (role_name, folder_id, effect, is_read_only, created_at) VALUES (@role, @id, @effect, @ro, @now)",
                            new { role, id = folders[row.Folder], effect = row.Effect, ro = row.ReadOnly, now });

                    for (var u = 0; u < UserRows.Length; u++)
                    {
                        userId++;
                        conn.Execute("INSERT INTO tbl_user (id, username, display_name, password_hash, role, created_at) VALUES (@userId, @name, @name, 'x', @role, @now)",
                            new { userId, name = $"user{userId}", role, now });
                        foreach (var row in UserRows[u])
                            conn.Execute("INSERT INTO tbl_folder_acl_entry (user_id, folder_id, effect, is_read_only, created_at) VALUES (@userId, @id, @effect, @ro, @now)",
                                new { userId, id = folders[row.Folder], effect = row.Effect, ro = row.ReadOnly, now });
                        expected[userId] = AsBefore(basePolicy, [.. RoleRows[r], .. UserRows[u]]);
                    }
                }
        }
        SetLedger(path, ExpectedMigrations.UpTo(51));
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();

        await RunNewRunnerAsync(path);

        using var upgraded = new DbConnectionFactory(path);
        var scope = new CallerScopeHolder { Scope = SystemCallerScope.Instance };
        var access = new FolderAccessService(new ServiceCollection()
            .AddSingleton<IDbConnectionFactory>(_ => upgraded)
            .AddScoped<IFolderAclRepository>(_ => new FolderAclRepository(upgraded))
            .AddScoped<IRoleRepository>(_ => new RoleRepository(upgraded))
            .AddScoped<IRoleAclRepository>(_ => new RoleAclRepository(upgraded))
            .AddScoped<IUserRepository>(_ => new UserRepository(upgraded))
            .AddScoped<IFolderRepository>(_ => new FolderRepository(upgraded, scope))
            .AddScoped(_ => scope)
            .BuildServiceProvider());

        expected.Should().HaveCount(32);
        foreach (var (userId, before) in expected)
        {
            var (deny, allow, readOnly) = await access.GetFullAccessInfoAsync(userId);
            var after = string.Join(' ', Probes.Select(p =>
                $"{p}:{(FolderAccessService.IsAccessDenied(deny, allow, p) ? "-" : FolderAccessService.IsWriteDenied(deny, allow, readOnly, p) ? "r" : "w")}"));
            after.Should().Be(before, "user {0} sees after the update what they saw before it", userId);
        }
    }

    /// <summary>The rule of the releases before 053: a non-empty allow list is a whitelist, an empty one means what the role's base policy says.</summary>
    private static string AsBefore(string basePolicy, IReadOnlyList<Row> rows)
    {
        static bool Under(string path, string folder) => path == folder || path.StartsWith(folder + "/", StringComparison.Ordinal);
        var allows = rows.Where(r => r.Effect == "allow").ToList();
        return string.Join(' ', Probes.Select(path =>
        {
            var visible = !rows.Any(r => r.Effect == "deny" && Under(path, r.Folder))
                && (allows.Count > 0 ? allows.Any(r => Under(path, r.Folder)) : basePolicy == "open");
            var readOnly = allows.Any(r => r.ReadOnly && Under(path, r.Folder));
            return $"{path}:{(!visible ? "-" : readOnly ? "r" : "w")}";
        }));
    }
}
