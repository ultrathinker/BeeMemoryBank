using BeeMemoryBank.Integration.Tests;

namespace BeeMemoryBank.BlindNode.Tests;

/// <summary>A working copy of a restore found by a blind node's start goes whole: the copy and SQLite's files beside it.</summary>
public sealed class BlindStagingSweepTests
{
    [Fact]
    public void The_start_removes_the_working_copy_of_a_restore_with_its_journal_files()
    {
        using var node = new BlindNodeFactory();
        Directory.CreateDirectory(node.DataPath);
        var staging = Path.Combine(node.DataPath, "beememorybank.db.standalone-staging");
        string[] files = [staging, staging + "-wal", staging + "-shm"];
        foreach (var file in files) File.WriteAllText(file, "left behind");

        _ = node.Services;

        files.Where(File.Exists).Should().BeEmpty();
    }
}
