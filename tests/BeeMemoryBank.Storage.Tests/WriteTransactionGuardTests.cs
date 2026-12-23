using System.Text.RegularExpressions;
using BeeMemoryBank.Storage.Sqlite;

namespace BeeMemoryBank.Storage.Tests;

/// <summary>
/// Every write transaction is opened through <see cref="SqliteTransactions.BeginWriteTransaction(Microsoft.Data.Sqlite.SqliteConnection)"/>,
/// which reads the schema first (see that type). A new direct one fails here.
/// </summary>
public class WriteTransactionGuardTests
{
    private const string Helper = "libs/BeeMemoryBank.Storage/Sqlite/SqliteTransactions.cs";

    [Fact]
    public void NoProductionCode_OpensAWriteTransactionByHand()
    {
        var failures = new List<string>();
        var scanned = 0;
        var opened = new Regex(@"\.\s*BeginTransaction(Async)?\s*\(");
        var byStatement = new Regex("\"BEGIN (IMMEDIATE|EXCLUSIVE|TRANSACTION)?[;\"]");

        foreach (var file in ProductionFiles())
        {
            scanned++;
            var relative = Path.GetRelativePath(RepoRoot(), file).Replace('\\', '/');
            if (relative == Helper) continue;
            var lines = File.ReadAllLines(file);
            for (var i = 0; i < lines.Length; i++)
            {
                if (lines[i].TrimStart().StartsWith("//", StringComparison.Ordinal)) continue;
                if (opened.IsMatch(lines[i])) failures.Add($"{relative}:{i + 1} opens a transaction directly");
                // A statement that begins one must be followed by the schema read.
                if (byStatement.IsMatch(lines[i])
                    && !lines.Skip(i).Take(6).Any(l => l.Contains(nameof(SqliteTransactions.ReadSchemaSql), StringComparison.Ordinal)))
                    failures.Add($"{relative}:{i + 1} begins a transaction by statement without reading the schema");
            }
        }

        scanned.Should().BeGreaterThan(100, "the scan must find the sources");
        failures.Should().BeEmpty("use BeginWriteTransaction()");
    }

    private static IEnumerable<string> ProductionFiles() =>
        new[] { "libs", "server", "desktop", "mobile" }
            .Select(root => Path.Combine(RepoRoot(), root))
            .Where(Directory.Exists)
            .SelectMany(dir => Directory.EnumerateFiles(dir, "*.cs", SearchOption.AllDirectories))
            .Where(f => !f.Replace('\\', '/').Contains("/bin/") && !f.Replace('\\', '/').Contains("/obj/"));

    private static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !File.Exists(Path.Combine(dir.FullName, "BeeMemoryBank.slnx"))) dir = dir.Parent;
        return dir?.FullName ?? throw new InvalidOperationException("Repository root not found.");
    }
}
