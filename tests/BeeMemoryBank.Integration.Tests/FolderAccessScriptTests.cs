using System.Diagnostics;
using System.Text.Json;
using Xunit;

namespace BeeMemoryBank.Integration.Tests;

/// <summary>
/// What the script of the folder access dialog DOES, run on its own by <c>JsHarness/folder-access-harness.js</c> (node, no packages): it warns
/// before a person is left with nothing to see, and only then, and offers only what a rule of a folder that is gone allows.
/// </summary>
public class FolderAccessScriptTests
{
    [BusyHelperBehaviorTests.NodeTheory]
    [InlineData("removing_ones_own_deny_is_not_called_the_last_allow")]
    [InlineData("removing_ones_only_allow_asks_first")]
    [InlineData("a_rule_of_a_folder_that_is_gone_has_no_read_only_switch")]
    public void TheDialogWarnsAndOffersWhatIsTrue(string scenario)
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "BeeMemoryBank.slnx")))
            dir = dir.Parent;
        Assert.NotNull(dir);

        var info = new ProcessStartInfo("node") { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true };
        info.ArgumentList.Add(Path.Combine(dir.FullName, "tests", "BeeMemoryBank.Integration.Tests", "JsHarness", "folder-access-harness.js"));
        info.ArgumentList.Add(Path.Combine(dir.FullName, "server", "BeeMemoryBank.Web", "wwwroot", "js", "pages", "folder-access.js"));
        info.ArgumentList.Add(scenario);
        using var p = Process.Start(info) ?? throw new InvalidOperationException("node did not start");
        var output = p.StandardOutput.ReadToEndAsync();
        var error = p.StandardError.ReadToEndAsync();
        if (!p.WaitForExit(30000)) { p.Kill(entireProcessTree: true); p.WaitForExit(5000); throw new TimeoutException($"the scenario {scenario} did not end"); }
        var line = output.Result.Trim().Split('\n').LastOrDefault() ?? "";
        Assert.True(line.StartsWith('{'), $"the harness said: '{output.Result}' / '{error.Result}'");

        var result = JsonSerializer.Deserialize<JsonElement>(line);
        Assert.True(result.GetProperty("ok").GetBoolean(), result.GetProperty("detail").GetString());
    }
}
