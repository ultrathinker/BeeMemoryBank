using System.Text.RegularExpressions;

namespace BeeMemoryBank.Storage.Tests;

/// <summary>
/// tbl_article.index_pending and embedding_pending stay in the schema for the snapshots that reach a node of an older release,
/// and stay 1. What is indexed and embedded is in tbl_search_state: code that reads the old flags would believe nothing is, or
/// everything.
/// </summary>
public class OldSearchFlagsTests
{
    private static readonly Regex OldFlag = new(@"\b(index_pending|embedding_pending)\b", RegexOptions.Compiled);

    // The one place that names them: the list of columns a snapshot import leaves alone.
    private static readonly string[] Allowed = ["SnapshotTableImport.cs"];

    [Fact]
    public void NoCodeReadsOrWritesTheOldSearchFlags()
    {
        var root = RepoRoot();
        var excluded = new[] { "bin", "obj" };
        var offenders =
            from top in new[] { "libs", "server", "desktop", "mobile", "tools" }
            from file in Directory.EnumerateFiles(Path.Combine(root, top), "*.cs", SearchOption.AllDirectories)
            where !Path.GetRelativePath(root, file).Split(Path.DirectorySeparatorChar).Any(excluded.Contains)
            // Excluded from compilation: the dead copy of the embedding processor.
            where !file.EndsWith(Path.Combine("BeeMemoryBank.Sync", "PendingEmbeddingProcessor.cs"), StringComparison.Ordinal)
            where !Allowed.Contains(Path.GetFileName(file))
            from line in File.ReadLines(file)
            where !line.TrimStart().StartsWith("//", StringComparison.Ordinal) && OldFlag.IsMatch(line)
            select $"{Path.GetRelativePath(root, file)}: {line.Trim()}";

        offenders.Should().BeEmpty("the search state is in tbl_search_state (ISearchStateRepository)");
    }

    private static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "BeeMemoryBank.slnx")))
            dir = dir.Parent;
        dir.Should().NotBeNull("the tests run from inside the repository");
        return dir!.FullName;
    }
}
