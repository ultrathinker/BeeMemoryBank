using System.Diagnostics;
using System.Text.RegularExpressions;
using BeeMemoryBank.Hosting;

namespace BeeMemoryBank.Node;

/// <summary>
/// Orchestrator component that manages the lifecycle of multiple child processes,
/// waits for their ready-file notifications, monitors their health, performs backoff restarts,
/// and maintains data directory locking and status reports.
/// </summary>
public class NodeOrchestrator : IDisposable
{
    private readonly string _dataDirectory;
    private readonly IReadOnlyList<ChildProcessConfig> _configs;
    private readonly List<MonitoredChild> _children = new();
    private NodeStatusManager _statusManager;
    private string? _frontUrl;
    private readonly Func<int, TimeSpan> _backoffPolicy;
    private readonly object _lock = new();

    private DirectoryLock? _directoryLock;
    private CancellationTokenSource? _lifecycleCts;
    private readonly List<Task> _childTasks = new();
    private bool _isStopping;
    private bool _hasFailed;
    private WindowsJobObject? _jobObject;

    public event Action? OnAllReady;
    public event Action<string>? OnCriticalFailure;

    public bool AllReady { get; private set; }
    public bool HasFailed => _hasFailed;

    public IReadOnlyDictionary<string, ReadyFileInfo> ReadyChildren
    {
        get
        {
            lock (_lock)
            {
                return _children
                    .Where(c => c.ReadyInfo != null)
                    .ToDictionary(c => c.Config.ApplicationName, c => c.ReadyInfo!);
            }
        }
    }

    public NodeOrchestrator(string dataDirectory, IReadOnlyList<ChildProcessConfig> configs)
        : this(dataDirectory, configs, null)
    {
    }

    public NodeOrchestrator(
        string dataDirectory, 
        IReadOnlyList<ChildProcessConfig> configs, 
        Func<int, TimeSpan>? backoffPolicy)
    {
        _dataDirectory = dataDirectory ?? throw new ArgumentNullException(nameof(dataDirectory));
        _configs = configs ?? throw new ArgumentNullException(nameof(configs));
        _statusManager = new NodeStatusManager(dataDirectory);
        _backoffPolicy = backoffPolicy ?? (attempt => TimeSpan.FromSeconds(Math.Min(Math.Pow(2, attempt - 1), 16)));
    }

    /// <summary>
    /// Starts the directory locking, starts children, and waits for them to become ready.
    /// Throws InvalidOperationException if the lock cannot be acquired or if startup fails.
    /// </summary>
    public async Task StartAsync(CancellationToken cancellationToken)
    {
        lock (_lock)
        {
            if (_lifecycleCts != null)
            {
                throw new InvalidOperationException("Orchestrator has already been started.");
            }
            _lifecycleCts = new CancellationTokenSource();
            _isStopping = false;
            _hasFailed = false;
            AllReady = false;
            _statusManager.DeleteFailure();

            if (OperatingSystem.IsWindows())
            {
                _jobObject = new WindowsJobObject();
            }
        }

        try
        {
            // Acquire directory lock (holds an exclusive file lock on node.lock)
            _directoryLock = DirectoryLock.Acquire(_dataDirectory);
        }
        catch
        {
            // Setup failed before orchestration ever started; roll back so a later
            // retry isn't permanently blocked by the "already started" guard above.
            lock (_lock)
            {
                _lifecycleCts.Dispose();
                _lifecycleCts = null;
            }
            throw;
        }

        lock (_lock)
        {
            // Prepare monitored children
            foreach (var config in _configs)
            {
                _children.Add(new MonitoredChild(config));
            }
        }

        // Start lifecycle tasks
        foreach (var child in _children)
        {
            var task = RunChildLifecycleObservedAsync(child, _lifecycleCts.Token);
            lock (_lock)
            {
                _childTasks.Add(task);
            }
        }

        // With zero children, no per-child lifecycle loop will ever run to report readiness,
        // so the "all ready" check must be triggered here instead or it would never resolve.
        CheckAndPublishOverallStatus();

        // Wait until all children are ready, or orchestration fails/cancels
        await WaitForAllReadyOrFailureAsync(cancellationToken);
    }

    public async Task WaitForAllReadyOrFailureAsync(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            lock (_lock)
            {
                if (_hasFailed)
                {
                    throw new InvalidOperationException("Orchestrator failed to start one or more child processes.");
                }
                if (AllReady)
                {
                    return;
                }
                // StopAsync() unconditionally sets AllReady = false as part of shutting down,
                // and nothing ever sets it back to true once _isStopping is set - if Stop was
                // triggered concurrently (e.g. stdin EOF arriving essentially simultaneously
                // with readiness, before this loop's next poll observes AllReady briefly being
                // true), this loop would otherwise spin forever waiting for a condition that can
                // structurally never become true again, since `cancellationToken` here is
                // frequently CancellationToken.None (never itself cancelled) and _isStopping
                // doesn't set _hasFailed. Observed live: the whole process hanging indefinitely
                // after StopAsync had already logged "Stopped successfully".
                if (_isStopping)
                {
                    throw new OperationCanceledException("Orchestrator is stopping.");
                }
            }
            await Task.Delay(100, cancellationToken);
        }
        cancellationToken.ThrowIfCancellationRequested();
    }

    public void StartAdditionalChild(ChildProcessConfig config)
    {
        MonitoredChild child;
        CancellationToken token;

        lock (_lock)
        {
            if (_lifecycleCts == null || _lifecycleCts.IsCancellationRequested)
            {
                throw new InvalidOperationException("Orchestrator is not running.");
            }

            child = new MonitoredChild(config);
            _children.Add(child);
            AllReady = false;

            // Delete the status file since not all children are ready now
            _statusManager.DeleteStatus();
            
            token = _lifecycleCts.Token;
        }

        var task = RunChildLifecycleObservedAsync(child, token);

        lock (_lock)
        {
            _childTasks.Add(task);
        }
    }

    /// <summary>
    /// Wraps <see cref="RunChildLifecycleAsync"/> so an unexpected exception (anything other than
    /// cancellation) is reported via <see cref="TriggerCriticalFailure"/> instead of silently
    /// vanishing. Previously this was handled centrally by a single <c>Task.WhenAll</c> wrapper
    /// around every child's task; that wrapper was removed when children started being added
    /// individually (StartAdditionalChild), which silently dropped this fault-handling — a fault
    /// before readiness would leave <see cref="_hasFailed"/> false forever and
    /// <see cref="WaitForAllReadyOrFailureAsync"/> would poll indefinitely.
    /// </summary>
    private async Task RunChildLifecycleObservedAsync(MonitoredChild child, CancellationToken stoppingToken)
    {
        try
        {
            await RunChildLifecycleAsync(child, stoppingToken);
        }
        catch (OperationCanceledException)
        {
            // Normal shutdown or abort.
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[Orchestrator] [{child.Config.ApplicationName}] Lifecycle task failed unexpectedly: {ex}");
            TriggerCriticalFailure(FormatUnexpectedLifecycleFailure(child.Config.ApplicationName, ex));
        }
    }

    public static string FormatUnexpectedLifecycleFailure(string applicationName, Exception ex) =>
        $"Child '{applicationName}' lifecycle task failed unexpectedly: {ex.GetType().Name}";

    private async Task RunChildLifecycleAsync(MonitoredChild child, CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            // Delete existing ready file to avoid reading stale data from previous run
            DeleteReadyFileSilently(child.Config.ReadyFilePath);
            DeleteReadyFileSilently(StartupHeartbeat.PathOf(child.Config.ReadyFilePath));
            DeleteReadyFileSilently(StartupHeartbeat.MovedPathOf(child.Config.ReadyFilePath));

            Console.WriteLine($"[Orchestrator] [{child.Config.ApplicationName}] Starting: {child.Config.ExecutablePath} {child.Config.Arguments}");
            var psi = new ProcessStartInfo
            {
                FileName = child.Config.ExecutablePath,
                Arguments = child.Config.Arguments ?? string.Empty,
                WorkingDirectory = child.Config.WorkingDirectory,
                RedirectStandardInput = true, // Redirect stdin to enable signaling clean shutdown by closing it
                UseShellExecute = false,
                CreateNoWindow = true
            };

            if (child.Config.EnvironmentVariables != null)
            {
                foreach (var (key, val) in child.Config.EnvironmentVariables)
                {
                    psi.EnvironmentVariables[key] = val;
                }
            }
            psi.EnvironmentVariables.Remove(BeeMemoryBank.AppPaths.HeldLockProofs.EnvironmentVariable);
            var lockProof = BeeMemoryBank.AppPaths.HeldLockProofs.ForChildEnvironment(_directoryLock?.Proof);
            if (lockProof is not null)
                psi.EnvironmentVariables[BeeMemoryBank.AppPaths.HeldLockProofs.EnvironmentVariable] = lockProof;

            Process process;
            try
            {
                process = Process.Start(psi) ?? throw new InvalidOperationException("Process.Start returned null.");
                if (OperatingSystem.IsWindows() && _jobObject != null)
                {
                    _jobObject.AssignProcess(process);
                }
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"[Orchestrator] [{child.Config.ApplicationName}] Failed to start: {ex.Message}");
                await HandleChildFailureAsync(child, stoppingToken);
                continue;
            }

            child.CurrentProcess = process;
            child.ReadyInfo = null;

            // Wait for either the ready-file or the process exiting
            var readyTask = WaitForReadyFileAsync(child, stoppingToken);
            var exitTask = WaitForExitAsync(process, stoppingToken);

            var completedTask = await Task.WhenAny(readyTask, exitTask);

            if (completedTask == readyTask && readyTask.Result != null)
            {
                var readyInfo = readyTask.Result;
                if (child.PinnedUrls != null && !UrlsMatch(child.PinnedUrls, readyInfo.Urls))
                {
                    var msg = $"[{child.Config.ApplicationName}] Restarted on unexpected URL(s) " +
                              $"[{string.Join(", ", readyInfo.Urls)}] instead of pinned " +
                              $"[{string.Join(", ", child.PinnedUrls)}]. Stopping node.";
                    Console.Error.WriteLine($"[Orchestrator] {msg}");
                    // Clear references before triggering StopAsync or disposing the handle so a
                    // concurrent StopAsync cannot touch the Process while ReapProcessAsync disposes it.
                    child.CurrentProcess = null;
                    child.ReadyInfo = null;
                    TriggerCriticalFailure(msg);
                    await ReapProcessAsync(process, stoppingToken);
                    break;
                }

                if (child.PinnedUrls == null && readyInfo.Urls.Count > 0)
                {
                    child.PinnedUrls = readyInfo.Urls.ToList();
                    child.Config = PinUrls(child.Config, child.PinnedUrls);
                }

                child.ReadyInfo = readyInfo;
                Console.WriteLine($"[Orchestrator] [{child.Config.ApplicationName}] Process ready (PID {child.ReadyInfo.Pid}). URLs: {string.Join(", ", child.ReadyInfo.Urls)}");
                
                CheckAndPublishOverallStatus();
                ScheduleFailureReset(child);

                // Now wait for exit
                await exitTask;
            }

            child.CancelFailureReset();

            // Clean up process resources.
            //
            // Reaching here does NOT imply the child is gone: WaitForExitAsync above swallows
            // OperationCanceledException, and the ready-file wait can return null, so both paths
            // can land here with the process still running. Kill() only SIGNALS — on Linux/macOS
            // SIGKILL delivery is asynchronous (unlike Windows' near-synchronous TerminateProcess),
            // so Dispose() would otherwise land while the tree is still dying and the child would
            // never be reaped. AGENTS.md calls this pattern out; it caused three CI-only failures
            // elsewhere before it was applied consistently.
            //
            // The wait is skipped during shutdown, and deliberately so. StopAsync below already
            // does its own Kill-plus-bounded-wait for every child, so waiting again here is pure
            // duplication — and harmful duplication: this loop runs inside the host's shutdown
            // budget (5s by default), so a second 5s wait can consume the whole of it and the
            // status/runtime files never get cleaned up, which is exactly what
            // E2E_GracefulStop_ViaStdinLifeline asserts. Two seconds is also plenty for a
            // just-SIGKILLed process; this is a reaping window, not a graceful-exit wait.
            try
            {
                if (!process.HasExited)
                {
                    process.Kill(entireProcessTree: true);
                    if (!stoppingToken.IsCancellationRequested)
                    {
                        using var reapCts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                        await process.WaitForExitAsync(reapCts.Token).ConfigureAwait(false);
                    }
                }
            }
            catch { }
            finally
            {
                process.Dispose();
            }

            child.CurrentProcess = null;
            child.ReadyInfo = null;

            // Check if we are stopping or if the process crashed unexpectedly
            bool stopping;
            lock (_lock)
            {
                stopping = _isStopping;
                if (AllReady)
                {
                    AllReady = false;
                    _statusManager.DeleteStatus();
                }
            }

            if (stopping || stoppingToken.IsCancellationRequested)
            {
                break;
            }

            Console.Error.WriteLine($"[Orchestrator] [{child.Config.ApplicationName}] Process exited unexpectedly.");
            await HandleChildFailureAsync(child, stoppingToken);
        }
    }

    private async Task<ReadyFileInfo?> WaitForReadyFileAsync(MonitoredChild child, CancellationToken stoppingToken)
    {
        var timeout = TimeSpan.FromSeconds(30);
        var startTime = DateTime.UtcNow;

        // Past the timeout only a child that says it is still starting is waited for, and not one that has stood still too long (StartupHeartbeat).
        while (!stoppingToken.IsCancellationRequested
               && (DateTime.UtcNow - startTime < timeout || StartupHeartbeat.StillWaitedFor(child.Config.ReadyFilePath, startTime)))
        {
            if (child.CurrentProcess?.HasExited == true)
            {
                return null;
            }

            var result = ReadyFileManager.Read(child.Config.ReadyFilePath);
            if (result.Success && result.Info != null)
            {
                return result.Info;
            }

            try
            {
                await Task.Delay(200, stoppingToken);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }

        // It may have become ready between the last look at the file and the last look at the sign of life.
        if (!stoppingToken.IsCancellationRequested
            && ReadyFileManager.Read(child.Config.ReadyFilePath) is { Success: true, Info: { } late })
            return late;

        if (!stoppingToken.IsCancellationRequested && child.CurrentProcess?.HasExited == false)
        {
            Console.Error.WriteLine($"[Orchestrator] [{child.Config.ApplicationName}] Ready file wait timed out.");
        }
        return null;
    }

    private async Task WaitForExitAsync(Process process, CancellationToken stoppingToken)
    {
        try
        {
            await process.WaitForExitAsync(stoppingToken);
        }
        catch (OperationCanceledException)
        {
            // Ignored on cancellation
        }
    }

    private async Task HandleChildFailureAsync(MonitoredChild child, CancellationToken stoppingToken)
    {
        child.ConsecutiveFailures++;
        if (child.ConsecutiveFailures > 5)
        {
            var msg = child.PinnedUrls is { Count: > 0 }
                ? $"[{child.Config.ApplicationName}] Failed 5 consecutive times to start or stay running on pinned URL(s) {string.Join(", ", child.PinnedUrls)} (the port may be in use). Transitioning to Failed state."
                : $"[{child.Config.ApplicationName}] Failed 5 consecutive times to start or stay running. Transitioning to Failed state.";
            Console.Error.WriteLine($"[Orchestrator] {msg}");
            TriggerCriticalFailure(msg);
            throw new OperationCanceledException(msg);
        }

        var delay = _backoffPolicy(child.ConsecutiveFailures);

        Console.WriteLine($"[Orchestrator] [{child.Config.ApplicationName}] Restarting in {delay.TotalSeconds}s (attempt {child.ConsecutiveFailures}/5).");
        try
        {
            await Task.Delay(delay, stoppingToken);
        }
        catch (OperationCanceledException)
        {
            // Suppress
        }
    }

    private void ScheduleFailureReset(MonitoredChild child)
    {
        child.CancelFailureReset();
        child.SuccessResetCts = new CancellationTokenSource();
        var token = child.SuccessResetCts.Token;

        Task.Run(async () =>
        {
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(30), token);
                if (!token.IsCancellationRequested)
                {
                    child.ConsecutiveFailures = 0;
                    Console.WriteLine($"[Orchestrator] [{child.Config.ApplicationName}] Running stably for 30s, reset consecutive failure count.");
                }
            }
            catch (OperationCanceledException)
            {
            }
        }, token);
    }

    private void CheckAndPublishOverallStatus()
    {
        lock (_lock)
        {
            if (_isStopping || _hasFailed || AllReady) return;

            if (_children.All(c => c.ReadyInfo != null))
            {
                AllReady = true;
                var dict = _children.ToDictionary(c => c.Config.ApplicationName, c => c.ReadyInfo!);
                _statusManager.WriteStatus(dict);
                Console.WriteLine("[Orchestrator] All processes are READY. Status file written.");
                OnAllReady?.Invoke();
            }
        }
    }

    private void TriggerCriticalFailure(string reason)
    {
        lock (_lock)
        {
            if (_hasFailed) return;
            _hasFailed = true;
        }

        _statusManager.WriteFailure(reason);

        try
        {
            OnCriticalFailure?.Invoke(reason);
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[Orchestrator] Error invoking OnCriticalFailure: {ex.Message}");
        }

        // Stop other processes asynchronously
        Task.Run(() => StopAsync());
    }

    /// <summary>
    /// Updates the front URL in the status and runtime files by re-writing them.
    /// </summary>
    public void UpdateFrontUrl(string frontUrl)
    {
        lock (_lock)
        {
            // Do not resurrect the status file during shutdown. This runs late in startup — after
            // the front binds, and after a firewall call that can take seconds — so a stop
            // requested in between arrives first, StopAsync deletes the status and runtime files,
            // and this write then puts node.status.json back on disk. A stale status file tells
            // every reader the node is up when it is gone; the E2E graceful-stop test caught it as
            // an intermittent failure, roughly one run in three.
            //
            // Same guard the status publisher uses, for the same reason (see
            // CheckAndPublishOverallStatus), and it has to be inside this lock: _isStopping is set
            // under it.
            if (_isStopping) return;

            _frontUrl = frontUrl;
            _statusManager = new NodeStatusManager(_dataDirectory, _frontUrl);
            var readyDict = _children
                .Where(c => c.ReadyInfo != null)
                .ToDictionary(c => c.Config.ApplicationName, c => c.ReadyInfo!);
            _statusManager.WriteStatus(readyDict);
        }
    }

    /// <summary>
    /// Clean shutdown: signals all child processes to stop by closing their stdin,
    /// waits for them to stop, kills them if they timeout, and cleans status/locks.
    /// </summary>
    public async Task StopAsync()
    {
        CancellationTokenSource? cts;
        lock (_lock)
        {
            if (_isStopping) return;
            _isStopping = true;
            AllReady = false;
            cts = _lifecycleCts;
        }

        Console.WriteLine("[Orchestrator] Stopping all managed child processes...");

        List<MonitoredChild> childrenSnapshot;
        lock (_lock)
        {
            childrenSnapshot = _children.ToList();
        }

        var stopTasks = childrenSnapshot.Select(async child =>
        {
            var proc = child.CurrentProcess;
            child.CurrentProcess = null;
            if (proc == null) return;

            try
            {
                if (proc.HasExited) return;

                Console.WriteLine($"[Orchestrator] [{child.Config.ApplicationName}] Closing standard input...");
                try
                {
                    proc.StandardInput.Close();
                }
                catch { }

                var waitTask = proc.WaitForExitAsync();
                var timeoutTask = Task.Delay(TimeSpan.FromSeconds(5));

                if (await Task.WhenAny(waitTask, timeoutTask) == timeoutTask)
                {
                    Console.WriteLine($"[Orchestrator] [{child.Config.ApplicationName}] Did not exit within 5s. Killing process tree...");
                    try
                    {
                        proc.Kill(entireProcessTree: true);
                        // Kill() signals but doesn't wait for it to take effect - see the matching
                        // comment in BeeMemoryBank.Desktop's NodeLifecycleService.StopCoreAsync for
                        // why this matters on Unix (async SIGKILL delivery/reaping) even though it's
                        // a no-op window on Windows.
                        await proc.WaitForExitAsync(new CancellationTokenSource(TimeSpan.FromSeconds(5)).Token)
                            .ConfigureAwait(false);
                    }
                    catch { }
                }
            }
            catch (ObjectDisposedException)
            {
                // Already reaped and disposed by the child lifecycle loop.
            }
            catch (InvalidOperationException)
            {
                // Process already exited or has no associated handle.
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"[Orchestrator] [{child.Config.ApplicationName}] Error stopping child process: {ex.GetType().Name}");
            }
            finally
            {
                try
                {
                    proc.Dispose();
                }
                catch { }
            }
        }).ToList();

        await Task.WhenAll(stopTasks);

        // Cancel lifecycle monitoring only AFTER children have been asked to exit gracefully
        // (and force-killed above if they didn't within the timeout) - cancelling this token
        // any earlier races the per-child lifecycle loop's own WaitForExitAsync(stoppingToken):
        // that call would observe the cancellation and immediately hard-Kill() the child itself,
        // before the stdin-close-then-wait sequence above ever got a chance to run, defeating
        // graceful shutdown essentially at random depending on which task got scheduled first.
        // Any child still waiting on its OWN ready-file poll (not yet
        // running) still needs this cancellation to unblock promptly, so it isn't dropped -
        // just deferred until it can no longer race the graceful path above.
        if (cts != null)
        {
            cts.Cancel();
        }

        List<Task> childTasksCopy;
        lock (_lock)
        {
            childTasksCopy = _childTasks.ToList();
        }
        try
        {
            await Task.WhenAll(childTasksCopy);
        }
        catch { }

        // Clean files
        _statusManager.DeleteStatus();
        if (!_hasFailed)
        {
            _statusManager.DeleteFailure();
        }

        if (_directoryLock != null)
        {
            _directoryLock.Dispose();
            _directoryLock = null;
        }

        if (_jobObject != null)
        {
            _jobObject.Dispose();
            _jobObject = null;
        }

        Console.WriteLine("[Orchestrator] Stopped successfully.");
    }

    private static void DeleteReadyFileSilently(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch { }
    }

    public void Dispose()
    {
        try
        {
            StopAsync().GetAwaiter().GetResult();
        }
        finally
        {
            _lifecycleCts?.Dispose();
            if (_jobObject != null)
            {
                _jobObject.Dispose();
                _jobObject = null;
            }
        }
    }

    private static readonly Regex UrlsArgRegex = new(
        @"(?<prefix>(?:^|\s)--urls(?:\s+|=))(?<val>""[^""]*""|'[^']*'|[^\s]+)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    public static string? PinUrlsInArguments(string? arguments, IReadOnlyList<string> urls)
    {
        if (string.IsNullOrEmpty(arguments) || urls.Count == 0)
            return arguments;

        var joined = string.Join(";", urls);
        var formatted = joined.Contains(';') || joined.Contains(' ') ? $"\"{joined}\"" : joined;
        return UrlsArgRegex.Replace(arguments, match => $"{match.Groups["prefix"].Value}{formatted}");
    }

    private static ChildProcessConfig PinUrls(ChildProcessConfig config, IReadOnlyList<string> urls)
    {
        var env = config.EnvironmentVariables != null
            ? new Dictionary<string, string>(config.EnvironmentVariables, StringComparer.Ordinal)
            : new Dictionary<string, string>(StringComparer.Ordinal);
        env["ASPNETCORE_URLS"] = string.Join(";", urls);
        var args = PinUrlsInArguments(config.Arguments, urls);
        return config with { EnvironmentVariables = env, Arguments = args };
    }

    private static bool UrlsMatch(IReadOnlyList<string> expected, IReadOnlyList<string> actual)
    {
        var e = expected.Select(NormalizeUrl).OrderBy(u => u, StringComparer.OrdinalIgnoreCase).ToList();
        var a = actual.Select(NormalizeUrl).OrderBy(u => u, StringComparer.OrdinalIgnoreCase).ToList();
        return e.SequenceEqual(a, StringComparer.OrdinalIgnoreCase);

        static string NormalizeUrl(string url) => url.Trim().TrimEnd('/');
    }

    private static async Task ReapProcessAsync(Process process, CancellationToken stoppingToken)
    {
        try
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
                if (!stoppingToken.IsCancellationRequested)
                {
                    using var reapCts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                    await process.WaitForExitAsync(reapCts.Token).ConfigureAwait(false);
                }
            }
        }
        catch { }
        finally
        {
            process.Dispose();
        }
    }

    private class MonitoredChild
    {
        public ChildProcessConfig Config { get; set; }
        public IReadOnlyList<string>? PinnedUrls { get; set; }
        public Process? CurrentProcess { get; set; }
        public int ConsecutiveFailures { get; set; }
        public ReadyFileInfo? ReadyInfo { get; set; }
        public CancellationTokenSource? SuccessResetCts { get; set; }

        public MonitoredChild(ChildProcessConfig config)
        {
            Config = config;
        }

        public void CancelFailureReset()
        {
            if (SuccessResetCts != null)
            {
                try
                {
                    SuccessResetCts.Cancel();
                }
                catch { }
                SuccessResetCts.Dispose();
                SuccessResetCts = null;
            }
        }
    }
}
