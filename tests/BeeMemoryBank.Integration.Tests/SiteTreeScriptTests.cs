using System.Diagnostics;
using System.Text.Json;
using Xunit;

namespace BeeMemoryBank.Integration.Tests;

/// <summary>
/// Verifies <c>site-tree.js</c> and <c>site-search.js</c> via <c>JsHarness/site-tree-harness.js</c>
/// (node, no packages): paths containing selector metacharacters (quotes, backslashes, brackets)
/// and corrupted <c>localStorage</c> entries must not break the sidebar tree.
/// </summary>
public class SiteTreeScriptTests
{
    private static readonly string RepoRoot = FindRepoRoot();
    private static readonly string JsDir = Path.Combine(RepoRoot, "server", "BeeMemoryBank.Web", "wwwroot", "js");
    private static readonly string Harness = Path.Combine(RepoRoot, "tests", "BeeMemoryBank.Integration.Tests", "JsHarness", "site-tree-harness.js");

    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "BeeMemoryBank.slnx")) || File.Exists(Path.Combine(dir.FullName, "BeeMemoryBank.sln"))) return dir.FullName;
            dir = dir.Parent;
        }
        throw new InvalidOperationException("Could not locate repo root from " + AppContext.BaseDirectory);
    }

    private static (bool Ok, string Detail) RunScenario(string scenario)
    {
        var info = new ProcessStartInfo("node") { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true };
        info.ArgumentList.Add(Harness);
        info.ArgumentList.Add(JsDir);
        info.ArgumentList.Add(scenario);
        using var p = Process.Start(info) ?? throw new InvalidOperationException("node did not start");
        var output = p.StandardOutput.ReadToEndAsync();
        var error = p.StandardError.ReadToEndAsync();
        if (!p.WaitForExit(30000)) { p.Kill(entireProcessTree: true); p.WaitForExit(5000); throw new TimeoutException($"the scenario {scenario} did not end"); }
        var line = output.Result.Trim().Split('\n').LastOrDefault();
        if (line is null || !line.StartsWith('{'))
            throw new InvalidOperationException($"the harness said: '{output.Result}' / '{error.Result}'");
        var result = JsonSerializer.Deserialize<JsonElement>(line);
        return (result.GetProperty("ok").GetBoolean(), result.GetProperty("detail").GetString() ?? "");
    }

    [BusyHelperBehaviorTests.NodeTheory]
    [InlineData("folder_with_quotes_in_path_loads_and_toggles_without_error")]
    [InlineData("corrupted_local_storage_does_not_break_tree")]
    [InlineData("site_search_locate_in_tree_handles_special_chars_in_path")]
    [InlineData("highlight_active_item_handles_special_chars_in_query_params")]
    public void TreeAndSearchScriptsHandleSpecialPathsAndBadStorage(string scenario)
    {
        var (ok, detail) = RunScenario(scenario);
        Assert.True(ok, detail);
    }
}
