using BeeMemoryBank.AppPaths;
using BeeMemoryBank.Storage.Sqlite;
using BeeMemoryBank.TestSupport;
using BeeMemoryBank.Vault.Upgrade;
using Microsoft.Data.Sqlite;

namespace BeeMemoryBank.Integration.Tests;

/// <summary>
/// The copy before an update, its pruning and its removal at a reset never go through a link: whatever is behind a link that stands where a
/// name of theirs belongs stays exactly as it was.
/// </summary>
public sealed class PreUpdateCopyLinkTests : IDisposable
{
    private readonly string _base = Path.Combine(Path.GetTempPath(), "bmb_prelink_" + Guid.NewGuid().ToString("N"));

    public PreUpdateCopyLinkTests() => Directory.CreateDirectory(_base);

    public void Dispose() => SqliteConnection.ClearAllPools();

    private string Folder(params string[] parts)
    {
        var path = Path.Combine([_base, .. parts]);
        Directory.CreateDirectory(path);
        return path;
    }

    /// <summary>A folder of somebody else, with what a careless removal or copy would take for its own.</summary>
    private string Foreign()
    {
        var foreign = Folder("foreign-" + Guid.NewGuid().ToString("N")[..8]);
        File.WriteAllText(Path.Combine(foreign, "kept.txt"), "not ours");
        Directory.CreateDirectory(Path.Combine(foreign, "20200101T000000000Z-schema-001-to-002"));
        File.WriteAllText(Path.Combine(foreign, "20200101T000000000Z-schema-001-to-002", "kept-too.txt"), "not ours");
        return foreign;
    }

    private static string[] Inventory(string folder) =>
        Directory.GetFileSystemEntries(folder, "*", SearchOption.AllDirectories)
            .Select(e => Path.GetRelativePath(folder, e) + (File.Exists(e) ? "=" + File.ReadAllText(e) : "/"))
            .Order(StringComparer.Ordinal).ToArray();

    /// <summary>A database of the version before, and the runner of a newer one.</summary>
    private static async Task<(DbConnectionFactory Factory, MigrationRunner Newer)> ADatabaseWithAnUpdateToDo(string dataDir, int version = 901)
    {
        var factory = new DbConnectionFactory(Path.Combine(dataDir, "beememorybank.db"));
        await new MigrationRunner(factory).RunMigrationsAsync();
        return (factory, Newer(factory, version));
    }

    private static MigrationRunner Newer(DbConnectionFactory factory, params int[] versions) => new(factory)
    {
        TestOnly_LaterMigrations = versions.ToDictionary(
            v => $"BeeMemoryBank.Storage.Migrations.{v}_next_release.sql", v => $"CREATE TABLE tbl_next_release_{v} (id INTEGER PRIMARY KEY);"),
    };

    [Fact]
    public async Task A_link_where_the_folder_of_the_copies_belongs_is_neither_written_nor_emptied_through()
    {
        var data = Folder("data");
        var foreign = Foreign();
        var before = Inventory(foreign);
        TestDirectoryLinks.Create(Path.Combine(data, PreUpdateCopyLayout.Folder), foreign);

        var (factory, newer) = await ADatabaseWithAnUpdateToDo(data);
        using (factory)
            await new PreUpdateCopy().RunAsync(factory, newer);

        Inventory(foreign).Should().Equal(before, "nothing is written, locked or pruned behind the link");
        PreUpdateCopy.ReadFailure(data)!.Reason.Should().Be(PreUpdateCopy.CopyFailed, "the update goes on without a copy, and says so");

        PreUpdateCopy.RemoveAll(data).Should().BeFalse("what is behind the link was not removed");
        Inventory(foreign).Should().Equal(before, "the reset removes nothing behind the link");
    }

    [Theory]
    [InlineData("20200101T000000000Z-schema-001-to-002")]
    [InlineData(".partial-0123456789abcdef")]
    public async Task A_link_named_as_a_copy_is_left_where_it_is_with_what_is_behind_it(string name)
    {
        var data = Folder("data");
        var foreign = Foreign();
        var before = Inventory(foreign);
        var root = Folder("data", PreUpdateCopyLayout.Folder);
        TestDirectoryLinks.Create(Path.Combine(root, name), foreign);

        var (factory, newer) = await ADatabaseWithAnUpdateToDo(data);
        using (factory)
        {
            var copier = new PreUpdateCopy();
            await copier.RunAsync(factory, newer);          // removes what is unfinished
            await newer.RunMigrationsAsync();
            await copier.RunAsync(factory, Newer(factory, 901, 902));   // and then prunes
            await Newer(factory, 901, 902).RunMigrationsAsync();
            await copier.RunAsync(factory, Newer(factory, 901, 902, 903));
        }

        Inventory(foreign).Should().Equal(before);
        PreUpdateCopy.RemoveAll(data).Should().BeFalse("the link is still there");
        Inventory(foreign).Should().Equal(before);
        Directory.GetDirectories(root).Select(Path.GetFileName).Should().Equal([name], "the real copies are removed all the same");
    }

    [Fact]
    public async Task A_link_inside_a_copy_is_not_gone_into_when_the_copy_is_removed()
    {
        var data = Folder("data");
        var foreign = Foreign();
        var before = Inventory(foreign);
        var (factory, newer) = await ADatabaseWithAnUpdateToDo(data);
        using (factory)
            await new PreUpdateCopy().RunAsync(factory, newer);
        var copy = Directory.GetDirectories(Path.Combine(data, PreUpdateCopyLayout.Folder)).Single();
        TestDirectoryLinks.Create(Path.Combine(copy, "elsewhere"), foreign);
        SqliteConnection.ClearAllPools();

        PreUpdateCopy.RemoveAll(data).Should().BeFalse();

        Inventory(foreign).Should().Equal(before);
        File.Exists(Path.Combine(copy, "beememorybank.db")).Should().BeFalse("the copy of the vault itself is gone");
    }

    [UnixOnlyFact]
    public async Task A_link_where_the_note_of_a_failure_belongs_is_neither_read_nor_written_through()
    {
        var data = Folder("data");
        var foreign = Path.Combine(Folder("elsewhere"), "kept.json");
        const string Note = """{"version":"9.9","fromSchema":1,"toSchema":2,"reason":"no_space","atUtc":"2026-01-01T00:00:00Z"}""";
        File.WriteAllText(foreign, Note);
        File.CreateSymbolicLink(Path.Combine(data, PreUpdateCopyLayout.FailureFile), foreign);

        PreUpdateCopy.ReadFailure(data).Should().BeNull();
        var (factory, newer) = await ADatabaseWithAnUpdateToDo(data);
        using (factory)
            await new PreUpdateCopy { FreeBytes = _ => 1000 }.RunAsync(factory, newer);

        File.ReadAllText(foreign).Should().Be(Note);
    }

    [UnixOnlyFact]
    public async Task A_link_where_the_lock_of_the_copies_belongs_creates_nothing_behind_it()
    {
        var data = Folder("data");
        var foreign = Folder("elsewhere");
        File.CreateSymbolicLink(Path.Combine(Folder("data", PreUpdateCopyLayout.Folder), ".lock"), Path.Combine(foreign, "made"));

        var (factory, newer) = await ADatabaseWithAnUpdateToDo(data);
        using (factory)
            await new PreUpdateCopy().RunAsync(factory, newer);

        Directory.GetFileSystemEntries(foreign).Should().BeEmpty();
    }
}
