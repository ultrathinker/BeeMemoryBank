using BeeMemoryBank.AppPaths;
using BeeMemoryBank.Storage.Sealed;
using BeeMemoryBank.TestSupport;
using Reader = BeeMemoryBank.Storage.DatabaseFiles.DatabaseFileReader;
using AppPathsReader = BeeMemoryBank.AppPaths.DatabaseFileReader;

namespace BeeMemoryBank.Storage.Tests;

/// <summary>
/// A database file that cannot be read is answered "unavailable" after a bounded wait, in every place that used to read "no magic" as
/// "encrypted" or "not plain". The refused open is substituted, so the answers are the same on every system.
/// </summary>
public sealed class DatabaseUnavailableTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "bmb_unavail_" + Guid.NewGuid().ToString("N")[..10]);
    private string Database => Path.Combine(_dir, VaultStoreFiles.Database);

    public DatabaseUnavailableTests()
    {
        Directory.CreateDirectory(_dir);
        File.WriteAllBytes(Database, [.. "SQLite format 3\0"u8, .. new byte[4080]]);
    }

    public void Dispose()
    {
        Reader.TestOnly_OpenFault.Value = null;
        AppPathsReader.TestOnly_OpenFault.Value = null;
        try { Directory.Delete(_dir, true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    /// <summary>The first <paramref name="times"/> opens of <paramref name="path"/> fail, in Storage and in AppPaths.</summary>
    private static void Refuse(string path, int times = int.MaxValue)
    {
        var left = times;
        Func<string, Exception?> fault = asked => asked == path && left-- > 0 ? new IOException("The file is in use.", unchecked((int)0x80070020)) : null;
        Reader.TestOnly_OpenFault.Value = fault;
        AppPathsReader.TestOnly_OpenFault.Value = fault;
    }

    [Fact]
    public void The_diagnosis_refuses_by_name_and_never_says_encrypted_or_plain()
    {
        Refuse(Database);

        var got = VaultStoreFiles.Diagnose(_dir);

        got.Mode.Should().Be(VaultStoreMode.Broken);
        got.Reason.Should().Be("database_unavailable");
        got.Files.Should().Equal(VaultStoreFiles.Database);
        got.Detail.Should().Be("another program is using it");
        FluentActions.Invoking(() => VaultStoreFiles.DetectMode(_dir)).Should().Throw<IOException>("a folder that cannot be read has no mode");
        FluentActions.Invoking(() => VaultStoreFiles.HasSqliteMagic(Database)).Should().Throw<IOException>("never \"not SQLite\"");
    }

    [Fact]
    public void A_boot_store_that_cannot_be_read_is_not_called_somebody_elses()
    {
        var boot = Path.Combine(_dir, VaultStoreFiles.Boot);
        SealedCorpus.MakeBoot(boot);
        Refuse(boot);

        var got = VaultStoreFiles.Diagnose(_dir);

        got.Reason.Should().Be("database_unavailable");
        got.Files.Should().Equal(VaultStoreFiles.Boot);
    }

    [Fact]
    public void A_short_refusal_is_waited_out()
    {
        Refuse(Database, times: 3);

        VaultStoreFiles.Diagnose(_dir).Mode.Should().Be(VaultStoreMode.Plain);
    }

    [Fact]
    public void A_database_that_cannot_be_read_proves_no_sealed_pair_and_no_folder()
    {
        SealedCorpus.MakeBoot(Path.Combine(_dir, VaultStoreFiles.Boot));
        Refuse(Database);

        // A sealed pair lets the resolver wipe the replaced plain files: a database that was not read proves nothing of the kind.
        VaultStoreProbe.IsSealedPair(_dir).Should().BeFalse();
        VaultFiles.Inspect(_dir).Should().Be(VaultFolderState.Unreadable);
    }

    [UnixOnlyFact]
    public void A_live_database_replaced_by_another_file_is_read_as_the_new_one()
    {
        VaultStoreFiles.ReadHeader(Database).State.Should().Be(Storage.DatabaseFiles.DatabaseHeaderState.Sqlite);
        var other = Path.Combine(_dir, "other");
        File.WriteAllBytes(other, new byte[4096]);

        File.Move(other, Database, overwrite: true);

        VaultStoreFiles.ReadHeader(Database).State.Should().Be(Storage.DatabaseFiles.DatabaseHeaderState.NotSqlite);
    }

    [UnixOnlyFact]
    public void Two_streams_over_one_live_database_each_have_their_own_position()
    {
        using var first = AppPathsReader.OpenRead(Database);
        using var second = AppPathsReader.OpenRead(Database);
        var one = new byte[16];
        var two = new byte[16];

        first.ReadExactly(one);
        second.ReadExactly(two);

        one.Should().Equal(two);
    }

    [UnixOnlyFact]
    public void ReleaseUnlinked_drops_a_deleted_live_database_descriptor_at_once()
    {
        var tempDir = Path.Combine(_dir, "unlinked");
        Directory.CreateDirectory(tempDir);
        var db = Path.Combine(tempDir, VaultStoreFiles.Database);
        File.WriteAllBytes(db, [.. "SQLite format 3\0"u8, .. new byte[4080]]);
        VaultStoreFiles.ReleaseUnlinked();
        var before = Reader.TestOnly_KeptCount;

        VaultStoreFiles.ReadHeader(db).State.Should().Be(Storage.DatabaseFiles.DatabaseHeaderState.Sqlite);
        Reader.TestOnly_KeptCount.Should().BeGreaterThan(before);

        File.Delete(db);
        VaultStoreFiles.ReleaseUnlinked();

        Reader.TestOnly_KeptCount.Should().BeLessThanOrEqualTo(before);
    }

    [UnixOnlyFact]
    public void Hard_linked_files_without_live_names_never_evict_kept_descriptors_and_fail_closed_past_the_limit()
    {
        var hardDir = Path.Combine(_dir, "hardlinks");
        Directory.CreateDirectory(hardDir);

        // First, a non-live hard link to a live-named database file: its descriptor must never be closed while it still has a name.
        var live = Path.Combine(hardDir, VaultStoreFiles.Database);
        var alias = Path.Combine(hardDir, "alias-to-live.bin");
        File.WriteAllBytes(live, [.. "SQLite format 3\0"u8, .. new byte[4080]]);
        TestLinks.CreateHardLink(live, alias);
        using (var s = AppPathsReader.OpenRead(alias)) _ = s.ReadByte();
        AppPathsReader.TestOnly_IsKept(alias).Should().BeTrue();

        // Fill up to the cap with other non-live hard-linked pairs (accounting for anything kept by earlier tests in this process).
        var i = 0;
        while (AppPathsReader.TestOnly_KeptHardLinkCount < 64 && i < 200)
        {
            var a = Path.Combine(hardDir, $"a-{i}.bin");
            var b = Path.Combine(hardDir, $"b-{i}.bin");
            File.WriteAllBytes(a, new byte[64]);
            TestLinks.CreateHardLink(a, b);
            using var s = AppPathsReader.OpenRead(a);
            _ = s.ReadByte();
            i++;
        }

        // One more distinct non-live hard link must fail closed with IOException, never evicting the earlier named inode or falling back to FileStream.
        var extraA = Path.Combine(hardDir, "extra-a.bin");
        var extraB = Path.Combine(hardDir, "extra-b.bin");
        File.WriteAllBytes(extraA, new byte[64]);
        TestLinks.CreateHardLink(extraA, extraB);

        FluentActions.Invoking(() => { using var _ = AppPathsReader.OpenRead(extraA); })
            .Should().Throw<IOException>("opening past the kept hard-link limit must fail closed rather than closing a named descriptor or using a plain open");
        AppPathsReader.TestOnly_IsKept(alias).Should().BeTrue("a kept descriptor for a file that still has a name must never be closed");
        AppPathsReader.TestOnly_KeptHardLinkCount.Should().BeLessThanOrEqualTo(64);

        // It is no busy file: it is not waited for, and the answer says what it is.
        var watch = System.Diagnostics.Stopwatch.StartNew();
        var header = AppPathsReader.ReadHeader(extraA);
        watch.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(1), "waiting does not lower the number of descriptors held");
        header.State.Should().Be(BeeMemoryBank.AppPaths.DatabaseHeaderState.Unavailable);
        header.Reason.Should().Contain("too many hard-linked files");
        var findings = PlainVaultCopyScanner.Scan(hardDir, PlainScanMode.Sealed);
        findings.Should().Contain(f => f.RelativePath == "extra-a.bin" && f.Kind == PlainCopyKinds.Unreadable);
    }
}
