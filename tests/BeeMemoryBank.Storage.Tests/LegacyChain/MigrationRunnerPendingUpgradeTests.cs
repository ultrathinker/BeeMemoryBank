using BeeMemoryBank.Storage.Sqlite;
using Microsoft.Data.Sqlite;

namespace BeeMemoryBank.Storage.Tests.Squash;

/// <summary><see cref="MigrationRunner.FindPendingUpgradeAsync"/>: what a start is about to change, asked before anything is written (the copy before an update).</summary>
public class MigrationRunnerPendingUpgradeTests : SquashTestBase
{
    private const string Later = "BeeMemoryBank.Storage.Migrations.901_next_release.sql";

    private static readonly Dictionary<string, string> NextRelease = new() { [Later] = "CREATE TABLE tbl_next_release (id INTEGER PRIMARY KEY);" };

    private static async Task<PendingUpgrade?> PendingAsync(string path, IReadOnlyDictionary<string, string>? later = null)
    {
        using var factory = new DbConnectionFactory(path);
        var upgrade = await new MigrationRunner(factory) { TestOnly_LaterMigrations = later }.FindPendingUpgradeAsync();
        SqliteConnection.ClearAllPools();
        return upgrade;
    }

    [Fact]
    public async Task A_new_or_empty_database_is_not_an_upgrade()
    {
        var path = NewDbPath();
        (await PendingAsync(path, NextRelease)).Should().BeNull();
        File.Exists(path).Should().BeFalse("asking writes nothing");

        File.WriteAllBytes(path, []);
        (await PendingAsync(path, NextRelease)).Should().BeNull();
    }

    [Fact]
    public async Task A_database_with_every_migration_is_not_an_upgrade_and_one_that_lacks_a_later_one_is()
    {
        var path = await CurrentSchemaDbAsync(NewDbPath());
        var current = Query<int>(path, "SELECT MAX(version) FROM tbl_migration");

        (await PendingAsync(path)).Should().BeNull();
        (await PendingAsync(path, NextRelease)).Should().Be(new PendingUpgrade(current, 901));
    }

    [Fact]
    public async Task A_database_this_program_refuses_is_not_an_upgrade()
    {
        var path = await CurrentSchemaDbAsync(NewDbPath());
        Run(path, "INSERT INTO tbl_migration (version, filename, applied_at, updated_at) VALUES (950, 'nobody knows', 'now', 'now')");

        (await PendingAsync(path, NextRelease)).Should().BeNull("the runner refuses it and changes nothing");
    }

    [LegacyChainFact]
    public async Task The_database_of_a_2_6_release_is_an_upgrade_from_its_chain()
    {
        var path = NewDbPath();
        using (await LegacyChain.BuildAsync(path, "v2.6.1"))
        {
        }
        SqliteConnection.ClearAllPools();
        var newest = Query<int>(await CurrentSchemaDbAsync(NewDbPath("other.db")), "SELECT MAX(version) FROM tbl_migration");

        var upgrade = await PendingAsync(path);

        upgrade.Should().NotBeNull();
        upgrade!.FromSchema.Should().Be(MigrationRunner.BaselineVersion, "the last file of the old chain has the number of the baseline");
        upgrade.ToSchema.Should().Be(newest);
    }
}
