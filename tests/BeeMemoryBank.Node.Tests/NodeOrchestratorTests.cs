using System.Diagnostics;
using System.Text.Json;
using BeeMemoryBank.AppPaths;
using BeeMemoryBank.Hosting;

namespace BeeMemoryBank.Node.Tests;

public class NodeOrchestratorTests : IDisposable
{
    private readonly string _testDataDir;
    private readonly string _stubDllPath;

    public NodeOrchestratorTests()
    {
        _testDataDir = Path.Combine(Path.GetTempPath(), "bmb-node-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_testDataDir);

        _stubDllPath = Path.Combine(AppContext.BaseDirectory, "BeeMemoryBank.Node.Tests.StubProcess.dll");
        if (!File.Exists(_stubDllPath))
        {
            throw new FileNotFoundException($"Stub process DLL not found at: {_stubDllPath}. Ensure the test project compiles and references it.");
        }
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_testDataDir))
            {
                Directory.Delete(_testDataDir, recursive: true);
            }
        }
        catch
        {
            // Ignore cleanup errors in tests
        }
    }

    [Fact]
    public async Task DirectoryLock_Exclusive_ShouldPreventDoubleStartup()
    {
        // Arrange
        var configs = new List<ChildProcessConfig>(); // Empty is fine for lock test
        using var orchestrator1 = new NodeOrchestrator(_testDataDir, configs);
        using var orchestrator2 = new NodeOrchestrator(_testDataDir, configs);

        // Act & Assert
        // 1. First instance starts and locks the directory
        await orchestrator1.StartAsync(CancellationToken.None);
        orchestrator1.AllReady.Should().BeTrue();

        // 2. Second instance fails to start because lock is held
        var startFunc = () => orchestrator2.StartAsync(CancellationToken.None);
        await startFunc.Should().ThrowAsync<InvalidOperationException>()
            .WithMessage("*lock*");

        // 3. Stop first instance to release lock
        await orchestrator1.StopAsync();

        // 4. Second instance can now start successfully
        await orchestrator2.StartAsync(CancellationToken.None);
        orchestrator2.AllReady.Should().BeTrue();

        await orchestrator2.StopAsync();
    }

    [Fact]
    public async Task Orchestrator_passes_its_held_node_lock_identity_to_a_child()
    {
        var readyFile = Path.Combine(_testDataDir, "proof.ready");
        var proofFile = Path.Combine(_testDataDir, "proof.json");
        var config = new ChildProcessConfig(
            ApplicationName: "Api",
            ExecutablePath: "dotnet",
            WorkingDirectory: AppContext.BaseDirectory,
            ReadyFilePath: readyFile,
            Arguments: $"\"{_stubDllPath}\" --ready-file \"{readyFile}\" --write-held-lock-proof \"{proofFile}\"");
        using var orchestrator = new NodeOrchestrator(_testDataDir, [config]);

        await orchestrator.StartAsync(CancellationToken.None);

        var proofs = JsonSerializer.Deserialize<HeldLockProof[]>(File.ReadAllText(proofFile));
        var identity = FileIdentity.TryGet(Path.Combine(_testDataDir, "node.lock"));
        proofs.Should().ContainSingle();
        identity.Should().NotBeNull();
        proofs![0].Path.Should().Be(Path.Combine(_testDataDir, "node.lock"));
        proofs[0].Volume.Should().Be(identity!.Value.Volume);
        proofs[0].Index.Should().Be(identity.Value.Index);

        await orchestrator.StopAsync();
    }

    [Fact]
    public async Task Orchestrator_NormalStartupAndShutdown()
    {
        // Arrange
        var readyFile1 = Path.Combine(_testDataDir, "app1.ready");
        var readyFile2 = Path.Combine(_testDataDir, "app2.ready");

        var config1 = new ChildProcessConfig(
            ApplicationName: "App1",
            ExecutablePath: "dotnet",
            WorkingDirectory: AppContext.BaseDirectory,
            ReadyFilePath: readyFile1,
            Arguments: $"\"{_stubDllPath}\" --ready-file \"{readyFile1}\" --app-name App1 --urls http://127.0.0.1:9091"
        );

        var config2 = new ChildProcessConfig(
            ApplicationName: "App2",
            ExecutablePath: "dotnet",
            WorkingDirectory: AppContext.BaseDirectory,
            ReadyFilePath: readyFile2,
            Arguments: $"\"{_stubDllPath}\" --ready-file \"{readyFile2}\" --app-name App2 --urls http://127.0.0.1:9092"
        );

        using var orchestrator = new NodeOrchestrator(_testDataDir, new[] { config1, config2 });

        // Act & Assert
        // 1. Start and verify readiness
        await orchestrator.StartAsync(CancellationToken.None);
        orchestrator.AllReady.Should().BeTrue();

        // 2. Verify status file
        var statusPath = Path.Combine(_testDataDir, "node.status.json");
        File.Exists(statusPath).Should().BeTrue();

        var statusJson = File.ReadAllText(statusPath);
        var status = JsonSerializer.Deserialize<NodeStatus>(statusJson, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        status.Should().NotBeNull();
        status!.Status.Should().Be("Ready");
        status.Children.Should().HaveCount(2);
        status.Children.Should().ContainKey("App1");
        status.Children.Should().ContainKey("App2");
        status.Children["App1"].Urls.Should().ContainSingle().Which.Should().Be("http://127.0.0.1:9091");

        // 3. Stop and verify files are cleaned up and processes are stopped
        await orchestrator.StopAsync();
        File.Exists(statusPath).Should().BeFalse();
        File.Exists(Path.Combine(_testDataDir, "node.lock")).Should().BeFalse();
    }

    [Fact]
    public async Task Orchestrator_ShouldRestartChild_OnUnexpectedExit()
    {
        // Arrange
        var readyFile = Path.Combine(_testDataDir, "restartapp.ready");
        var config = new ChildProcessConfig(
            ApplicationName: "RestartApp",
            ExecutablePath: "dotnet",
            WorkingDirectory: AppContext.BaseDirectory,
            ReadyFilePath: readyFile,
            Arguments: $"\"{_stubDllPath}\" --ready-file \"{readyFile}\" --app-name RestartApp --urls http://127.0.0.1:9093"
        );

        // Fast backoff for testing
        using var orchestrator = new NodeOrchestrator(_testDataDir, new[] { config }, _ => TimeSpan.FromMilliseconds(50));

        // Act & Assert
        await orchestrator.StartAsync(CancellationToken.None);
        orchestrator.AllReady.Should().BeTrue();

        // Read initial PID
        var readResult = ReadyFileManager.Read(readyFile);
        readResult.Success.Should().BeTrue();
        int initialPid = readResult.Info!.Pid;

        // Kill the child process
        using (var procToKill = Process.GetProcessById(initialPid))
        {
            procToKill.Kill(entireProcessTree: true);
        }

        // Wait for the orchestrator to detect exit, back off, and restart it.
        // We poll the ready file until the PID changes.
        var stopwatch = Stopwatch.StartNew();
        int newPid = 0;
        while (stopwatch.Elapsed < TimeSpan.FromSeconds(10))
        {
            var currentResult = ReadyFileManager.Read(readyFile);
            if (currentResult.Success && currentResult.Info != null && currentResult.Info.Pid != initialPid)
            {
                newPid = currentResult.Info.Pid;
                break;
            }
            await Task.Delay(100);
        }

        newPid.Should().NotBe(0, "The child process should have been restarted with a new PID.");
        newPid.Should().NotBe(initialPid);

        await orchestrator.StopAsync();
    }

    /// <summary>A child that is alive and says it is still starting (a long migration before it listens) is waited for, not killed.</summary>
    [Fact]
    public async Task Orchestrator_WaitsForAChildThatIsStillStarting()
    {
        var readyFile = Path.Combine(_testDataDir, "slow.ready");
        var config = new ChildProcessConfig(
            ApplicationName: "Api",
            ExecutablePath: "dotnet",
            WorkingDirectory: AppContext.BaseDirectory,
            ReadyFilePath: readyFile,
            Arguments: $"\"{_stubDllPath}\" --ready-file \"{readyFile}\" --start-delay-ms 40000 --heartbeat");
        using var orchestrator = new NodeOrchestrator(_testDataDir, [config], _ => TimeSpan.FromMilliseconds(50));

        await orchestrator.StartAsync(CancellationToken.None);

        orchestrator.AllReady.Should().BeTrue();
        orchestrator.HasFailed.Should().BeFalse();
        await orchestrator.StopAsync();
    }

    [Fact]
    public async Task Orchestrator_ShouldFail_AfterFiveCrashes()
    {
        // Arrange
        var readyFile = Path.Combine(_testDataDir, "crashingapp.ready");
        var config = new ChildProcessConfig(
            ApplicationName: "CrashingApp",
            ExecutablePath: "dotnet",
            WorkingDirectory: AppContext.BaseDirectory,
            ReadyFilePath: readyFile,
            Arguments: $"\"{_stubDllPath}\" --crash-immediately"
        );

        // Fast backoff for testing (50ms per attempt)
        using var orchestrator = new NodeOrchestrator(_testDataDir, new[] { config }, _ => TimeSpan.FromMilliseconds(50));

        bool criticalFailureTriggered = false;
        orchestrator.OnCriticalFailure += _ => criticalFailureTriggered = true;

        // Act & Assert
        var startFunc = () => orchestrator.StartAsync(CancellationToken.None);
        await startFunc.Should().ThrowAsync<InvalidOperationException>();

        orchestrator.HasFailed.Should().BeTrue();
        criticalFailureTriggered.Should().BeTrue();

        await orchestrator.StopAsync();
    }

    [Theory]
    [InlineData("--urls http://127.0.0.1:0", "http://127.0.0.1:51234", "--urls http://127.0.0.1:51234")]
    [InlineData("--urls=\"http://127.0.0.1:0\" --serve-http", "http://127.0.0.1:51234", "--urls=http://127.0.0.1:51234 --serve-http")]
    [InlineData("--app Api --urls 'http://127.0.0.1:0' --flag", "http://127.0.0.1:51234", "--app Api --urls http://127.0.0.1:51234 --flag")]
    [InlineData("--my-urls http://127.0.0.1:0 --urls-file foo.txt", "http://127.0.0.1:51234", "--my-urls http://127.0.0.1:0 --urls-file foo.txt")]
    [InlineData("--urls http://127.0.0.1:0", "http://127.0.0.1:51234;https://127.0.0.1:51235", "--urls \"http://127.0.0.1:51234;https://127.0.0.1:51235\"")]
    public void PinUrlsInArguments_ReplacesAllUrlsForms_AndLeavesOtherArgsUntouched(string input, string pinned, string expected)
    {
        var urls = pinned.Split(';');
        NodeOrchestrator.PinUrlsInArguments(input, urls).Should().Be(expected);
    }

    [Fact]
    public async Task Orchestrator_ChildWithUrlsArgOnPortZero_PinsArgumentsOnRestart()
    {
        var readyFile = Path.Combine(_testDataDir, "argspin.ready");
        var config = new ChildProcessConfig(
            ApplicationName: "ArgsPinApp",
            ExecutablePath: "dotnet",
            WorkingDirectory: AppContext.BaseDirectory,
            ReadyFilePath: readyFile,
            Arguments: $"\"{_stubDllPath}\" --ready-file \"{readyFile}\" --app-name ArgsPinApp --urls http://127.0.0.1:0 --serve-http"
        );

        using var orchestrator = new NodeOrchestrator(_testDataDir, [config], _ => TimeSpan.FromMilliseconds(50));
        await orchestrator.StartAsync(CancellationToken.None);

        var first = orchestrator.ReadyChildren["ArgsPinApp"];
        var pinnedUrl = first.Urls.Should().ContainSingle().Subject;

        using (var proc = Process.GetProcessById(first.Pid))
        {
            proc.Kill(entireProcessTree: true);
            await proc.WaitForExitAsync(new CancellationTokenSource(TimeSpan.FromSeconds(5)).Token);
        }

        var sw = Stopwatch.StartNew();
        ReadyFileInfo? restarted = null;
        while (sw.Elapsed < TimeSpan.FromSeconds(10))
        {
            var read = ReadyFileManager.Read(readyFile);
            if (read.Success && read.Info != null && read.Info.Pid != first.Pid)
            {
                restarted = read.Info;
                break;
            }
            await Task.Delay(100);
        }

        restarted.Should().NotBeNull("the child should restart");
        restarted!.Urls.Should().ContainSingle().Which.Should().Be(pinnedUrl,
            "--urls in child Arguments must be pinned on restart");

        await orchestrator.StopAsync();
    }

    [Fact]
    public async Task Orchestrator_RestartReturnsDifferentUrl_FailsWithoutReady_AndConcurrentStopSucceeds()
    {
        var readyFile = Path.Combine(_testDataDir, "mismatch.ready");
        var urlsFile = Path.Combine(_testDataDir, "mismatch.urls");
        await File.WriteAllTextAsync(urlsFile, "http://127.0.0.1:19101");

        var config = new ChildProcessConfig(
            ApplicationName: "MismatchApp",
            ExecutablePath: "dotnet",
            WorkingDirectory: AppContext.BaseDirectory,
            ReadyFilePath: readyFile,
            Arguments: $"\"{_stubDllPath}\" --ready-file \"{readyFile}\" --app-name MismatchApp --urls-file \"{urlsFile}\""
        );

        using var orchestrator = new NodeOrchestrator(_testDataDir, [config], _ => TimeSpan.FromMilliseconds(50));
        var critical = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        Task? stopFromCallback = null;
        orchestrator.OnCriticalFailure += reason =>
        {
            stopFromCallback = orchestrator.StopAsync();
            critical.TrySetResult(reason);
        };

        await orchestrator.StartAsync(CancellationToken.None);
        var firstPid = orchestrator.ReadyChildren["MismatchApp"].Pid;

        // Change URL before the restart happens so the child reports a different URL than pinned.
        await File.WriteAllTextAsync(urlsFile, "http://127.0.0.1:19102");
        using (var proc = Process.GetProcessById(firstPid))
        {
            proc.Kill(entireProcessTree: true);
            await proc.WaitForExitAsync(new CancellationTokenSource(TimeSpan.FromSeconds(5)).Token);
        }

        var done = await Task.WhenAny(critical.Task, Task.Delay(TimeSpan.FromSeconds(10)));
        done.Should().Be(critical.Task);

        var reason = await critical.Task;
        reason.Should().Contain("19101").And.Contain("19102");
        stopFromCallback.Should().NotBeNull();
        await stopFromCallback!;
        orchestrator.HasFailed.Should().BeTrue();
        File.Exists(Path.Combine(_testDataDir, "node.status.json")).Should().BeFalse();
        NodeStatusManager.ReadFailure(_testDataDir).Should().Contain("19102");
    }

    [Fact]
    public void FormatUnexpectedLifecycleFailure_OmitsExceptionMessageAndKeepsTypeName()
    {
        var ex = new IOException(@"C:\Users\owner\secret-profile\private.key denied");

        var text = NodeOrchestrator.FormatUnexpectedLifecycleFailure("Api", ex);

        text.Should().Contain("Api").And.Contain(nameof(IOException));
        text.Should().NotContain("secret-profile").And.NotContain("private.key").And.NotContain("denied");
    }
}
