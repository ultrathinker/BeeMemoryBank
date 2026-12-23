using BeeMemoryBank.Hosting;

namespace BeeMemoryBank.Node.Tests;

/// <summary>
/// The sign of a start that takes long: the waiting side goes by it, and its limit counts from the last time the start was seen to move on,
/// so that a copy of a large database that keeps growing is not cut off.
/// </summary>
public sealed class StartupHeartbeatTests
{
    private static string ReadyFile() => Path.Combine(Path.GetTempPath(), "bmb_beat_" + Guid.NewGuid().ToString("N"), "api.ready");

    private static void Touch(string path, TimeSpan age)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        if (!File.Exists(path)) File.WriteAllText(path, "sign");
        File.SetLastWriteTimeUtc(path, DateTime.UtcNow - age);
    }

    [Fact]
    public void The_limit_of_a_long_start_counts_from_its_last_move()
    {
        var ready = ReadyFile();
        var long_ago = StartupHeartbeat.LongestStart + TimeSpan.FromMinutes(1);
        var started = DateTime.UtcNow - long_ago;
        Touch(StartupHeartbeat.PathOf(ready), TimeSpan.Zero);

        StartupHeartbeat.StillWaitedFor(ready, started).Should().BeFalse("nothing has moved since a start that is too old");

        Touch(StartupHeartbeat.MovedPathOf(ready), TimeSpan.FromMinutes(1));
        StartupHeartbeat.StillWaitedFor(ready, started).Should().BeTrue("it moved a minute ago");

        Touch(StartupHeartbeat.MovedPathOf(ready), long_ago);
        StartupHeartbeat.StillWaitedFor(ready, started).Should().BeFalse("it has stood still too long");

        Touch(StartupHeartbeat.MovedPathOf(ready), TimeSpan.FromMinutes(1));
        Touch(StartupHeartbeat.PathOf(ready), StartupHeartbeat.FreshFor + TimeSpan.FromSeconds(5));
        StartupHeartbeat.StillWaitedFor(ready, started).Should().BeFalse("a process that says nothing any more is not waited for");
    }

    [Fact]
    public async Task A_move_is_recorded_while_the_progress_changes_and_not_while_it_stands()
    {
        var ready = ReadyFile();
        long bytes = 0;
        var growing = true;
        var moved = StartupHeartbeat.MovedPathOf(ready);
        using (StartupHeartbeat.Start(ready, () => Volatile.Read(ref growing) ? Interlocked.Increment(ref bytes) : Interlocked.Read(ref bytes)))
        {
            using var patience = new CancellationTokenSource(StartupHeartbeat.Period * 5);
            while (!File.Exists(moved)) await Task.Delay(100, patience.Token);
            StartupHeartbeat.MovedAt(ready).Should().BeCloseTo(DateTime.UtcNow, StartupHeartbeat.Period * 2);

            Volatile.Write(ref growing, false);
            await Task.Delay(StartupHeartbeat.Period * 1.5);
            var last = StartupHeartbeat.MovedAt(ready);
            await Task.Delay(StartupHeartbeat.Period * 2);
            StartupHeartbeat.MovedAt(ready).Should().Be(last, "nothing moved");
            StartupHeartbeat.IsFresh(ready).Should().BeTrue("the process still says it is starting");
        }

        File.Exists(StartupHeartbeat.PathOf(ready)).Should().BeFalse();
        File.Exists(moved).Should().BeFalse("the signs end together");
    }
}
