using System.Diagnostics;

namespace BeeMemoryBank.Integration.Tests;

/// <summary>
/// The cases of the full node's container entrypoint (<c>tests/scripts/docker-entrypoint-test.sh</c>): who the node runs as, and what root
/// does with a data folder its user can put links into.
/// </summary>
public sealed class DockerEntrypointTests
{
    private sealed class LinuxUserFactAttribute : FactAttribute
    {
        public LinuxUserFactAttribute()
        {
            if (!OperatingSystem.IsLinux() || Environment.IsPrivilegedProcess)
                Skip = "The entrypoint is a Linux script, and its cases rest on permissions root ignores.";
        }
    }

    [LinuxUserFact]
    public async Task The_entrypoint_passes_its_cases()
    {
        var start = new ProcessStartInfo("bash") { RedirectStandardOutput = true, RedirectStandardError = true };
        start.ArgumentList.Add(Path.Combine(RepoRoot(), "tests", "scripts", "docker-entrypoint-test.sh"));
        using var script = Process.Start(start)!;
        var output = script.StandardOutput.ReadToEndAsync();
        var errors = script.StandardError.ReadToEndAsync();

        using var limit = new CancellationTokenSource(TimeSpan.FromMinutes(4));
        try { await script.WaitForExitAsync(limit.Token); }
        catch (OperationCanceledException)
        {
            script.Kill(entireProcessTree: true);
            await script.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(30));
            throw;
        }

        script.ExitCode.Should().Be(0, await output + await errors);
        (await output).Should().Contain("ENTRYPOINT TESTS PASSED");
    }

    private static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !File.Exists(Path.Combine(dir.FullName, "BeeMemoryBank.slnx"))) dir = dir.Parent;
        return dir?.FullName ?? throw new InvalidOperationException("Could not locate repo root from " + AppContext.BaseDirectory);
    }
}
