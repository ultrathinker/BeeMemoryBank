using BeeMemoryBank.Api.Services.Sealed;
using BeeMemoryBank.AppPaths;
using BeeMemoryBank.Core.Interfaces;
using BeeMemoryBank.Core.IO;
using BeeMemoryBank.Core.Services;
using BeeMemoryBank.Storage.Sealed;
using BeeMemoryBank.Storage.Sqlite;
using BeeMemoryBank.Vault.Sealed;
using BeeMemoryBank.Vault.Upgrade;
using Dapper;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace BeeMemoryBank.Integration.Tests;

/// <summary>
/// The copy of the database a full node takes before a newer version migrates it, through the product's own start. "A newer version" is this program
/// with one more migration; "the version before it" is this program as it is, which refuses the migrated database and opens the copy.
/// </summary>
public sealed class PreUpdateCopyTests(SealedNodeTemplate template, ActivatedPlainTemplate activated)
    : IClassFixture<SealedNodeTemplate>, IClassFixture<ActivatedPlainTemplate>
{
    private const string Password = "testPassword";

    internal static Action<IServiceCollection> NewerRelease(params (int Version, string Sql)[] migrations) => services =>
        services.Replace(ServiceDescriptor.Singleton(sp => new MigrationRunner(sp.GetRequiredService<DbConnectionFactory>())
        {
            TestOnly_LaterMigrations = migrations.ToDictionary(
                m => $"BeeMemoryBank.Storage.Migrations.{m.Version:000}_next_release.sql", m => m.Sql),
        }));

    internal static (int, string) NextTable(int version = 901) => (version, $"CREATE TABLE tbl_next_release_{version} (id INTEGER PRIMARY KEY);");

    private static string TempDir() => Path.Combine(Path.GetTempPath(), "bmb_preupdate_" + Guid.NewGuid().ToString("N"));

    internal static string[] Copies(string dir)
    {
        var root = Path.Combine(dir, PreUpdateCopyLayout.Folder);
        return Directory.Exists(root) ? Directory.GetDirectories(root).Order(StringComparer.Ordinal).ToArray() : [];
    }

    /// <summary>A plain node of this version with a row to look for, stopped.</summary>
    internal static async Task<string> ANodeOfTheVersionBeforeAsync()
    {
        var dir = TempDir();
        using (var node = new BmbWebApplicationFactory(dir) { KeepData = true })
        {
            _ = node.Services;
            await node.InitializeNodeAsync(password: Password);
            using var c = node.Services.GetRequiredService<DbConnectionFactory>().CreateConnection();
            await c.ExecuteAsync("INSERT INTO tbl_migration_marker (key, value, set_at) VALUES ('test_note', 'written before the update', 'now')");
        }
        SqliteConnection.ClearAllPools();
        return dir;
    }

    internal static void Start(string dir, Action<IServiceCollection>? release = null)
    {
        using (var node = new BmbWebApplicationFactory(dir) { KeepData = true, TestServices = release })
            _ = node.Services;
        SqliteConnection.ClearAllPools();
    }

    // Best effort, like the factory's own: a folder still held by a closing host must not take the place of what a test found.
    internal static void CleanUp(string dir)
    {
        SqliteConnection.ClearAllPools();
        try { Directory.Delete(dir, recursive: true); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    private static T Read<T>(string database, string sql)
    {
        using var c = new SqliteConnection($"Data Source={database};Mode=ReadOnly;Pooling=False");
        c.Open();
        return c.ExecuteScalar<T>(sql)!;
    }

    private static void PutBack(string copy, string dir, params string[] names)
    {
        foreach (var name in names)
        {
            foreach (var suffix in new[] { "", "-wal", "-shm" })
                File.Delete(Path.Combine(dir, name + suffix));
            File.Copy(Path.Combine(copy, name), Path.Combine(dir, name));
        }
    }

    [Fact]
    public async Task The_first_start_of_a_newer_version_copies_the_database_before_it_migrates_and_the_next_start_does_not()
    {
        var dir = await ANodeOfTheVersionBeforeAsync();
        try
        {
            Copies(dir).Should().BeEmpty("a new node has nothing to copy");
            var database = Path.Combine(dir, VaultStoreFiles.Database);
            var before = Read<long>(database, "SELECT MAX(version) FROM tbl_migration");

            Start(dir, NewerRelease(NextTable()));

            var copy = Copies(dir).Should().ContainSingle().Which;
            var copied = Path.Combine(copy, VaultStoreFiles.Database);
            Read<long>(copied, "SELECT MAX(version) FROM tbl_migration").Should().Be(before, "the copy is of the database before the first new migration");
            Read<string>(copied, "SELECT value FROM tbl_migration_marker WHERE key = 'test_note'").Should().Be("written before the update");
            Read<long>(database, "SELECT MAX(version) FROM tbl_migration").Should().Be(901, "the update went on");
            OwnerOnlyFile.IsOwnerOnly(copied).Should().BeTrue("the copy is the whole vault");
            if (!OperatingSystem.IsWindows())
            {
                const UnixFileMode File600 = UnixFileMode.UserRead | UnixFileMode.UserWrite;
                File.GetUnixFileMode(copied).Should().Be(File600, "the copy is the whole vault");
                foreach (var folder in new[] { copy, Path.GetDirectoryName(copy)! })
                    File.GetUnixFileMode(folder).Should().Be(File600 | UnixFileMode.UserExecute);
            }

            Start(dir, NewerRelease(NextTable()));
            Copies(dir).Should().ContainSingle().Which.Should().Be(copy, "nothing is migrated at the second start");
        }
        finally { CleanUp(dir); }
    }

    [Fact]
    public async Task An_open_node_put_back_from_the_copy_opens_with_the_previous_version()
    {
        var dir = await ANodeOfTheVersionBeforeAsync();
        try
        {
            Start(dir, NewerRelease(NextTable()));
            // Asked of the runner, not of a whole start: a host that fails to start keeps the folder's instance lock in this process.
            using (var factory = new DbConnectionFactory(Path.Combine(dir, VaultStoreFiles.Database)))
            {
                var previous = () => new MigrationRunner(factory).RunMigrationsAsync();
                await previous.Should().ThrowAsync<MigrationRefusedException>("the previous version does not open a migrated database");
            }
            SqliteConnection.ClearAllPools();

            PutBack(Copies(dir).Single(), dir, VaultStoreFiles.Database);

            using (var node = new BmbWebApplicationFactory(dir) { KeepData = true })
            {
                (await node.Services.GetRequiredService<SessionService>().UnlockAsync(Password)).Should().BeTrue();
                using var c = node.Services.GetRequiredService<DbConnectionFactory>().CreateConnection();
                (await c.ExecuteScalarAsync<string>("SELECT value FROM tbl_migration_marker WHERE key = 'test_note'")).Should().Be("written before the update");
                (await c.ExecuteScalarAsync<long>("SELECT COUNT(*) FROM sqlite_master WHERE name = 'tbl_next_release_901'")).Should().Be(0);
                await c.ExecuteAsync("UPDATE tbl_migration_marker SET value = 'written after the return' WHERE key = 'test_note'");
            }
            SqliteConnection.ClearAllPools();

            Start(dir, NewerRelease(NextTable()));
            Copies(dir).Should().HaveCount(2, "what was written after the return is copied again before the next update");
            Read<string>(Path.Combine(Copies(dir)[^1], VaultStoreFiles.Database), "SELECT value FROM tbl_migration_marker WHERE key = 'test_note'")
                .Should().Be("written after the return");
        }
        finally { CleanUp(dir); }
    }

    [Fact]
    public async Task An_encrypted_node_put_back_from_the_copy_and_its_boot_store_opens_with_the_previous_version()
    {
        var files = await SealedApiDirBuilder.BuildAsync(template);
        var dir = files.Dir;
        try
        {
            long articles;
            using (var node = SealedApiNode.Over(files, NewerRelease(NextTable())))
            {
                node.Factory.KeepData = true;
                (await node.Session.UnlockAsync(SealedNodeTemplate.Password)).Should().BeTrue();
                using (var c = node.Services.GetRequiredService<DbConnectionFactory>().CreateConnection())
                {
                    articles = await c.ExecuteScalarAsync<long>("SELECT COUNT(*) FROM tbl_article");
                    articles.Should().BePositive();
                    (await c.ExecuteScalarAsync<long>("SELECT MAX(version) FROM tbl_migration")).Should().Be(901);
                }
                node.Factory.Dispose();
                SqliteConnection.ClearAllPools();

                var copy = Copies(dir).Should().ContainSingle().Which;
                VaultStoreFiles.HasSqliteMagic(Path.Combine(copy, VaultStoreFiles.Database)).Should().BeFalse("no unencrypted copy of an encrypted vault is written");
                File.Exists(Path.Combine(copy, VaultStoreFiles.Boot)).Should().BeTrue("the encrypted database does not open without its boot store");
                PlainVaultCopyScanner.Scan(dir, PlainScanMode.Sealed).Should().BeEmpty();

                PutBack(copy, dir, VaultStoreFiles.Database, VaultStoreFiles.Boot);

                var previous = SealedApiNode.Over(files);
                previous.Factory.KeepData = true;
                try
                {
                    previous.Gate.State.Should().Be(VaultState.Closed);
                    (await previous.Session.UnlockAsync(SealedNodeTemplate.Password)).Should().BeTrue("the password opens the pair that was copied together");
                    using (var restored = previous.Services.GetRequiredService<DbConnectionFactory>().CreateConnection())
                    {
                        (await restored.ExecuteScalarAsync<long>("SELECT COUNT(*) FROM tbl_article")).Should().Be(articles);
                        (await restored.ExecuteScalarAsync<long>("SELECT COUNT(*) FROM sqlite_master WHERE name = 'tbl_next_release_901'")).Should().Be(0);
                    }
                }
                finally
                {
                    previous.Factory.Dispose();
                    SqliteConnection.ClearAllPools();
                }
            }
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
        }
    }

    // ---------------------------------------------------------------- encrypting an open node afterwards

    [Fact]
    public async Task The_copy_does_not_stand_in_the_way_of_encrypting_the_node_which_leaves_no_plain_copy()
    {
        var dir = TempDir();
        SealedNode.CopyTree(activated.PlainDir, dir, skipDatabases: false);
        using var node = SealedApiNode.PlainOver(dir, NewerRelease(NextTable()));
        (await node.Session.UnlockAsync(ActivatedPlainTemplate.Password)).Should().BeTrue();
        var plain = Path.Combine(Copies(dir).Should().ContainSingle().Which, VaultStoreFiles.Database);
        VaultStoreFiles.HasSqliteMagic(plain).Should().BeTrue("the copy of an open node is an open database");

        var seal = node.Services.GetRequiredService<SealMigrationService>();
        var preflight = await seal.PreflightAsync(new SealOptions());
        preflight.Blockers.Should().BeEmpty(string.Join(", ", preflight.Blockers.Select(b => b.Message)));
        var result = await seal.RunAsync(new SealOptions());

        result.Phase.Should().Be(SealProgress.Done, result.Error);
        File.Exists(plain).Should().BeFalse("a plain copy left beside an encrypted vault would open it to whoever takes the disk");
        PlainVaultCopyScanner.Scan(dir, PlainScanMode.Sealed).Should().BeEmpty();
    }

    private sealed class LittleRoom(ISealMigrationHost host) : ISealMigrationHost
    {
        public long? FreeBytes(string path) => 1;
        public Task PrepareVaultAsync(CancellationToken ct) => host.PrepareVaultAsync(ct);
        public Task<IReadOnlyList<SealBlocker>> HostBlockersAsync(SealOptions options, CancellationToken ct) => host.HostBlockersAsync(options, ct);
        public Task<IReadOnlyList<SealWarning>> HostWarningsAsync(CancellationToken ct) => host.HostWarningsAsync(ct);
    }

    [Fact]
    public async Task A_lack_of_room_to_encrypt_names_the_copies_that_take_some_of_it()
    {
        var dir = TempDir();
        SealedNode.CopyTree(activated.PlainDir, dir, skipDatabases: false);
        using var node = SealedApiNode.PlainOver(dir, services =>
        {
            NewerRelease(NextTable())(services);
            services.Replace(ServiceDescriptor.Singleton<ISealMigrationHost>(sp => new LittleRoom(new ApiSealMigrationHost(sp))));
        });
        (await node.Session.UnlockAsync(ActivatedPlainTemplate.Password)).Should().BeTrue();
        Copies(dir).Should().ContainSingle();

        var preflight = await node.Services.GetRequiredService<SealMigrationService>().PreflightAsync(new SealOptions());

        preflight.Blockers.Should().ContainSingle(b => b.Code == SealBlockers.FreeSpace).Which.Message.Should().Contain(PreUpdateCopyLayout.Folder).And.Contain("MB");
    }

    // ---------------------------------------------------------------- the copy that cannot be made

    public enum Trouble { FullDisk, CannotCreate, BreaksHalfWay }

    [Theory]
    [InlineData(Trouble.FullDisk, PreUpdateCopy.NoSpace)]
    [InlineData(Trouble.CannotCreate, PreUpdateCopy.CopyFailed)]
    [InlineData(Trouble.BreaksHalfWay, PreUpdateCopy.CopyFailed)]
    public async Task A_copy_that_cannot_be_made_leaves_nothing_half_written_and_the_update_goes_on(Trouble trouble, string reason)
    {
        var dir = await ANodeOfTheVersionBeforeAsync();
        try
        {
            var root = Path.Combine(dir, PreUpdateCopyLayout.Folder);
            if (trouble == Trouble.CannotCreate) File.WriteAllText(root, "a file where the folder of the copies would be");
            var copier = new PreUpdateCopy();
            if (trouble == Trouble.FullDisk) copier.FreeBytes = _ => 1000;
            if (trouble == Trouble.BreaksHalfWay) copier.TestOnly_AfterDatabaseCopied = () => throw new IOException("the disk went away");

            using (var node = new BmbWebApplicationFactory(dir)
            {
                KeepData = true,
                TestServices = services =>
                {
                    NewerRelease(NextTable())(services);
                    services.Replace(ServiceDescriptor.Singleton(copier));
                },
            })
            {
                var client = node.CreateClient();
                var answer = await SealedApiNode.GetJsonAsync(client, "/api/node/pre-update-copy");
                answer.GetProperty("failure").GetProperty("reason").GetString().Should().Be(reason);
                answer.GetProperty("failure").GetProperty("toSchema").GetInt32().Should().Be(901);
            }
            SqliteConnection.ClearAllPools();

            Read<long>(Path.Combine(dir, VaultStoreFiles.Database), "SELECT MAX(version) FROM tbl_migration").Should().Be(901, "the update went on");
            if (Directory.Exists(root))
                Directory.GetFileSystemEntries(root).Select(Path.GetFileName).Should().BeSubsetOf([".lock"], "no half of a copy stays");

            if (trouble == Trouble.CannotCreate) File.Delete(root);
            Start(dir, NewerRelease(NextTable(), NextTable(902)));
            Copies(dir).Should().ContainSingle();
            PreUpdateCopy.ReadFailure(dir).Should().BeNull("the next update was copied");
        }
        finally { CleanUp(dir); }
    }

    [Fact]
    public void The_free_space_of_a_data_folder_is_read() =>
        new PreUpdateCopy().FreeBytes(Path.GetTempPath()).Should().BePositive("an unknown free space would skip the check");

    // ---------------------------------------------------------------- how many, and once

    [Fact]
    public async Task The_last_two_copies_are_kept()
    {
        var dir = await ANodeOfTheVersionBeforeAsync();
        try
        {
            Start(dir, NewerRelease(NextTable()));
            var first = Copies(dir).Single();
            Start(dir, NewerRelease(NextTable(), NextTable(902)));
            var second = Copies(dir)[^1];
            Start(dir, NewerRelease(NextTable(), NextTable(902), NextTable(903)));

            Copies(dir).Should().HaveCount(2).And.NotContain(first).And.Contain(second);
        }
        finally { CleanUp(dir); }
    }

    [Fact]
    public async Task An_update_that_stops_part_way_does_not_copy_the_half_migrated_database_over_the_good_copy()
    {
        var dir = await ANodeOfTheVersionBeforeAsync();
        try
        {
            var database = Path.Combine(dir, VaultStoreFiles.Database);
            using var factory = new DbConnectionFactory(database);
            var runner = new MigrationRunner(factory)
            {
                TestOnly_LaterMigrations = new Dictionary<string, string>
                {
                    ["BeeMemoryBank.Storage.Migrations.901_next_release.sql"] = NextTable().Item2,
                    ["BeeMemoryBank.Storage.Migrations.902_next_release.sql"] = "THIS IS NOT SQL",
                },
            };
            var copier = new PreUpdateCopy();

            // Two starts of a version whose second migration fails: the first migration is applied by the first of them.
            for (var start = 0; start < 2; start++)
            {
                await copier.RunAsync(factory, runner);
                await runner.Invoking(r => r.RunMigrationsAsync()).Should().ThrowAsync<SqliteException>();
            }

            var copy = Copies(dir).Should().ContainSingle().Which;
            Read<long>(Path.Combine(copy, VaultStoreFiles.Database), "SELECT COUNT(*) FROM sqlite_master WHERE name = 'tbl_next_release_901'")
                .Should().Be(0, "the copy kept is the one of before the update");
        }
        finally { CleanUp(dir); }
    }

    // ---------------------------------------------------------------- what is said about it

    [Fact]
    public async Task A_start_with_nothing_to_update_says_nothing_even_when_the_folder_of_the_copies_is_in_trouble()
    {
        var dir = await ANodeOfTheVersionBeforeAsync();
        try
        {
            // A folder where the lock file belongs: nothing can be locked there.
            Directory.CreateDirectory(Path.Combine(dir, PreUpdateCopyLayout.Folder, ".lock"));
            using var factory = new DbConnectionFactory(Path.Combine(dir, VaultStoreFiles.Database));

            await new PreUpdateCopy().RunAsync(factory, new MigrationRunner(factory));

            PreUpdateCopy.ReadFailure(dir).Should().BeNull("no copy was due");
        }
        finally { CleanUp(dir); }
    }

    [Fact]
    public async Task A_copy_that_was_made_is_not_reported_missing_when_what_follows_it_fails()
    {
        var dir = await ANodeOfTheVersionBeforeAsync();
        try
        {
            var copier = new PreUpdateCopy { TestOnly_AfterCopyMade = () => throw new IOException("the marker could not be written") };

            Start(dir, services =>
            {
                NewerRelease(NextTable())(services);
                services.Replace(ServiceDescriptor.Singleton(copier));
            });

            Copies(dir).Should().ContainSingle();
            PreUpdateCopy.ReadFailure(dir).Should().BeNull("the copy is there");
        }
        finally { CleanUp(dir); }
    }

    [Fact]
    public async Task The_last_copy_is_told_with_the_version_it_holds_and_where_it_lies()
    {
        var dir = await ANodeOfTheVersionBeforeAsync();
        try
        {
            using (var factory = new DbConnectionFactory(Path.Combine(dir, VaultStoreFiles.Database)))
            using (var c = factory.CreateConnection())
                await c.ExecuteAsync(@"INSERT OR REPLACE INTO tbl_node_state (node_id, app_version, updated_at)
                                       SELECT node_id, '2.12.0', 'now' FROM tbl_node_identity");
            SqliteConnection.ClearAllPools();
            PreUpdateCopy.ReadLast(dir).Should().BeNull("no update has copied anything yet");

            Start(dir, NewerRelease(NextTable()));

            var last = PreUpdateCopy.ReadLast(dir)!;
            last.Path.Should().Be(Copies(dir).Single());
            last.FromVersion.Should().Be("2.12.0");
            last.ToSchema.Should().Be(901);
            last.TakenAtUtc.Should().BeCloseTo(DateTime.UtcNow, TimeSpan.FromMinutes(5));
        }
        finally { CleanUp(dir); }
    }

    [Fact]
    public async Task A_dismissed_warning_stays_on_record_until_a_copy_is_made()
    {
        var dir = await ANodeOfTheVersionBeforeAsync();
        try
        {
            var full = new PreUpdateCopy { FreeBytes = _ => 1000 };
            Start(dir, services =>
            {
                NewerRelease(NextTable())(services);
                services.Replace(ServiceDescriptor.Singleton(full));
            });
            PreUpdateCopy.ReadFailure(dir)!.Dismissed.Should().BeFalse();

            PreUpdateCopy.DismissFailure(dir).Should().BeTrue();

            PreUpdateCopy.ReadFailure(dir).Should().Match<PreUpdateCopyFailure>(f => f.Dismissed && f.Reason == PreUpdateCopy.NoSpace);
            Start(dir, NewerRelease(NextTable(), NextTable(902)));
            PreUpdateCopy.ReadFailure(dir).Should().BeNull("the next update was copied");
        }
        finally { CleanUp(dir); }
    }

    private sealed class LinuxFactAttribute : FactAttribute
    {
        public LinuxFactAttribute()
        {
            if (!OperatingSystem.IsLinux()) Skip = "The open descriptors of the process are read from /proc.";
        }
    }

    [LinuxFact]
    public async Task No_descriptor_stays_on_a_copy_that_was_looked_at_and_removed()
    {
        var dir = await ANodeOfTheVersionBeforeAsync();
        try
        {
            Start(dir, NewerRelease(NextTable()));
            // What the last pass of an encryption does: it reads every database file in the folder, the copies included.
            PlainVaultCopyScanner.Scan(dir, PlainScanMode.Sealed).Should().Contain(f => f.RelativePath.StartsWith(PreUpdateCopyLayout.Folder + "/"));

            PreUpdateCopy.RemoveAll(dir).Should().BeTrue();

            var held = Directory.GetFileSystemEntries("/proc/self/fd")
                .Select(fd => new FileInfo(fd).LinkTarget)
                .Where(target => target is not null && target.Contains(Path.Combine(dir, PreUpdateCopyLayout.Folder), StringComparison.Ordinal));
            held.Should().BeEmpty("a removed copy takes no room and nothing of it can be read through this process");
        }
        finally { CleanUp(dir); }
    }

    [Fact]
    public async Task The_copy_being_made_says_how_far_it_has_got()
    {
        var dir = await ANodeOfTheVersionBeforeAsync();
        try
        {
            long before = 0, after = 0;
            var copier = new PreUpdateCopy();
            copier.TestOnly_AfterDatabaseCopied = () =>
            {
                before = copier.BytesBeingCopied();
                var partial = Directory.GetDirectories(Path.Combine(dir, PreUpdateCopyLayout.Folder), PreUpdateCopyLayout.PartialPrefix + "*").Single();
                // Still open, as the database is while it is written.
                using var more = new FileStream(Path.Combine(partial, "still-being-written"), FileMode.CreateNew);
                more.Write(new byte[1 << 20]);
                more.Flush();
                after = copier.BytesBeingCopied();
            };

            Start(dir, services =>
            {
                NewerRelease(NextTable())(services);
                services.Replace(ServiceDescriptor.Singleton(copier));
            });

            before.Should().BePositive();
            (after - before).Should().Be(1 << 20);
            copier.BytesBeingCopied().Should().Be(0, "no copy is being made");
        }
        finally { CleanUp(dir); }
    }

    [Fact]
    public async Task The_reset_of_a_node_removes_the_copies_of_its_vault()
    {
        var dir = await ANodeOfTheVersionBeforeAsync();
        try
        {
            using (var node = new BmbWebApplicationFactory(dir) { KeepData = true, TestServices = NewerRelease(NextTable()) })
            {
                _ = node.Services;
                Copies(dir).Should().ContainSingle();
                using var scope = node.Services.CreateScope();
                var result = await scope.ServiceProvider.GetRequiredService<NodeResetService>().ResetAsync(Password, "test");
                result.Outcome.Should().Be(NodeResetOutcome.Done);
            }
            Directory.Exists(Path.Combine(dir, PreUpdateCopyLayout.Folder)).Should().BeFalse("a copy holds the whole vault that was erased");
        }
        finally { CleanUp(dir); }
    }
}
