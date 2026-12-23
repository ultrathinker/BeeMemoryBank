using System.Reflection;
using BeeMemoryBank.Storage.Sqlite;
using BeeMemoryBank.Tests.Shared;

namespace BeeMemoryBank.Storage.Tests.Squash;

/// <summary>
/// BMB-314, the rule of the public tree: "the version on GitHub must contain no migrations at all", so Migrations/ holds the baseline and
/// nothing else, the baseline is the only embedded migration, and no other SQL file of the Storage project is a migration of the vault.
/// Release 2.7 adds the first migrations after the baseline (041, the invitations to a blind copy, and 042, a server blind node as the invited) and 2.7.5 adds 043 (the password hint and the recovery-key flags), so the lists below name them; when the public
/// tree is squashed again (a new baseline that contains it, a recognised chain for the databases that ran 041) these lists go back to one file.
/// </summary>
public class TreeTests
{
    private static string StorageDir() => Path.Combine(LegacyChain.RepoRoot(), "libs", "BeeMemoryBank.Storage");

    [Fact]
    public void The_migrations_folder_holds_exactly_the_baseline_file_and_the_migrations_after_it()
    {
        var dir = Path.Combine(StorageDir(), "Migrations");

        Directory.GetFileSystemEntries(dir).Select(Path.GetFileName).OrderBy(n => n, StringComparer.Ordinal).Should().Equal(
            ExpectedMigrations.FileNames,
            "a further file in this folder is a new migration: it is named in ExpectedMigrations on purpose, with its number following the last one");
    }

    [Fact]
    public void The_baseline_and_the_migrations_after_it_are_the_embedded_vault_migrations()
    {
        var names = typeof(MigrationRunner).Assembly.GetManifestResourceNames()
            .Where(n => n.StartsWith("BeeMemoryBank.Storage.Migrations.", StringComparison.Ordinal) && n.EndsWith(".sql", StringComparison.OrdinalIgnoreCase))
            .ToList();

        names.OrderBy(n => n, StringComparer.Ordinal).Should().Equal(ExpectedMigrations.ResourceNames);
    }

    [Fact]
    public void No_other_sql_file_of_the_storage_project_is_a_vault_migration()
    {
        var sql = Directory.EnumerateFiles(StorageDir(), "*.sql", SearchOption.AllDirectories)
            .Where(f => !f.Contains(Path.DirectorySeparatorChar + "bin" + Path.DirectorySeparatorChar) && !f.Contains(Path.DirectorySeparatorChar + "obj" + Path.DirectorySeparatorChar))
            .Select(f => Path.GetRelativePath(StorageDir(), f).Replace('\\', '/'))
            .OrderBy(f => f, StringComparer.Ordinal)
            .ToList();

        var expected = new[]
        {
            "BootMigrations/B001_boot_store.sql",
            "BootMigrations/B002_whitelist_concern_versions.sql",
            "BootMigrations/B003_sealed_doors.sql",
            "BootMigrations/B004_whitelist_ownership.sql",
        }.Concat(ExpectedMigrations.FileNames.Select(f => "Migrations/" + f)).OrderBy(f => f, StringComparer.Ordinal);

        sql.Should().Equal(expected,
            "the boot store of a sealed node has its own ledger and its own files (B002 and B004 follow the whitelist columns of 045 and 047, B003 the doors of 046); nothing else belongs here");
    }
}
