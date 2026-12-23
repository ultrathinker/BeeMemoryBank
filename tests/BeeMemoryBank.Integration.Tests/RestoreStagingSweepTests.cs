using BeeMemoryBank.Api.Startup;

namespace BeeMemoryBank.Integration.Tests;

/// <summary>A restore that was interrupted leaves its working copy of the database, with SQLite's files beside it: the next start removes all of them.</summary>
[Collection(HeavyOperationCollection.Name)]
public sealed class RestoreStagingSweepTests
{
    [Fact]
    public async Task The_start_removes_the_working_copy_of_a_restore_with_its_journal_files()
    {
        using var factory = new BmbWebApplicationFactory();
        using var client = factory.CreateClient();
        await factory.InitializeEncryptedNodeAsync(password: "stagingSweepPassword");
        var staging = Path.Combine(factory.DataPath, "beememorybank.db.standalone-staging");
        string[] files = [staging, staging + "-wal", staging + "-shm"];
        foreach (var file in files) File.WriteAllText(file, "left behind");

        await ApiStartWork.RunCrashSweepsAsync(factory.Services, factory.DataPath, sweepSnapshotStaging: true);

        files.Where(File.Exists).Should().BeEmpty();
    }
}
