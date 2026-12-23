namespace BeeMemoryBank.Hosting;

/// <summary>
/// The sign of life of a process that is still starting: a file beside its ready file, written every few seconds until it is ready. A start
/// can take long (a migration that builds indexes over a large event log, a database that opens by itself) before anything listens; whoever
/// waits for the ready file keeps waiting while the sign is fresh, instead of killing a start that would have finished.
/// </summary>
public static class StartupHeartbeat
{
    /// <summary>How often the sign is written.</summary>
    public static readonly TimeSpan Period = TimeSpan.FromSeconds(2);

    /// <summary>A sign older than this says nothing any more: the process is gone or stuck.</summary>
    public static readonly TimeSpan FreshFor = TimeSpan.FromSeconds(15);

    /// <summary>The longest a start is waited for after it began, or after it last moved on, however fresh its sign is.</summary>
    public static readonly TimeSpan LongestStart = TimeSpan.FromMinutes(30);

    /// <summary>The file of the sign. It ends in <c>.ready</c> like the ready file, so it is never carried with a vault.</summary>
    public static string PathOf(string readyFilePath) =>
        (readyFilePath.EndsWith(".ready", StringComparison.OrdinalIgnoreCase) ? readyFilePath[..^".ready".Length] : readyFilePath)
        + ".starting.ready";

    /// <summary>Whether the process that was to write <paramref name="readyFilePath"/> has said lately that it is still starting.</summary>
    public static bool IsFresh(string readyFilePath)
    {
        try
        {
            var path = PathOf(readyFilePath);
            return File.Exists(path) && DateTime.UtcNow - File.GetLastWriteTimeUtc(path) < FreshFor;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>The file whose time says when the start was last seen to move on.</summary>
    public static string MovedPathOf(string readyFilePath) => PathOf(readyFilePath)[..^".ready".Length] + ".moved.ready";

    /// <summary>When the start was last seen to move on; null when nothing was recorded or the file cannot be asked.</summary>
    public static DateTime? MovedAt(string readyFilePath)
    {
        try
        {
            var path = MovedPathOf(readyFilePath);
            return File.Exists(path) ? File.GetLastWriteTimeUtc(path) : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>
    /// Whether a start that takes longer than usual is still waited for: it says it is still starting, and it began or last moved on
    /// less than <see cref="LongestStart"/> ago.
    /// </summary>
    public static bool StillWaitedFor(string readyFilePath, DateTime startedUtc)
    {
        var since = MovedAt(readyFilePath) is { } moved && moved > startedUtc ? moved : startedUtc;
        return DateTime.UtcNow - since < LongestStart && IsFresh(readyFilePath);
    }

    /// <summary>
    /// Writes the sign now and then every <see cref="Period"/> until the handle is disposed, which removes it. On a thread of its own: the
    /// start it speaks for may keep the thread pool busy.
    /// </summary>
    /// <param name="progress">A number that changes while the start gets on (the bytes of a copy that grows); each change is recorded as
    /// a move of the start (<see cref="MovedAt"/>). It is asked on the thread of the heartbeat.</param>
    public static IDisposable Start(string readyFilePath, Func<long>? progress = null) =>
        new Beat(PathOf(readyFilePath), MovedPathOf(readyFilePath), progress);

    private sealed class Beat : IDisposable
    {
        private readonly string _path;
        private readonly string _movedPath;
        private readonly Func<long>? _progress;
        private readonly ManualResetEventSlim _stop = new();
        private readonly Thread _thread;
        private long _seen;
        private int _disposed;

        public Beat(string path, string movedPath, Func<long>? progress)
        {
            _path = path;
            _movedPath = movedPath;
            _progress = progress;
            _seen = progress?.Invoke() ?? 0;
            Write(_path);
            _thread = new Thread(() =>
            {
                while (!_stop.Wait(Period))
                {
                    Write(_path);
                    if (_progress?.Invoke() is { } now && now != _seen)
                    {
                        _seen = now;
                        Write(_movedPath);
                    }
                }
            })
            { IsBackground = true, Name = "startup heartbeat" };
            _thread.Start();
        }

        private static void Write(string path)
        {
            try
            {
                if (Path.GetDirectoryName(path) is { Length: > 0 } directory) Directory.CreateDirectory(directory);
                File.WriteAllText(path, DateTime.UtcNow.ToString("O"));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Read by the waiter at the same moment, or not writable: the next beat tries again.
            }
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            _stop.Set();
            _thread.Join();
            _stop.Dispose();
            foreach (var path in new[] { _path, _movedPath })
            {
                try { File.Delete(path); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            }
        }
    }
}
