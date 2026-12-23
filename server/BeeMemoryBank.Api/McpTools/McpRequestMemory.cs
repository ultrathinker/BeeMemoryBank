using System.Security.Cryptography;
using System.Text.Json;

namespace BeeMemoryBank.Api.McpTools;

/// <summary>
/// What makes a retried write harmless: the answer of a write that carried a requestId is kept for ten minutes, per caller and tool, and a
/// repeat gets it instead of writing again. A repeat that arrives while the first is still running waits for it. In memory only: a
/// restart forgets.
/// </summary>
internal sealed class McpRequestMemory
{
    private static readonly TimeSpan Kept = TimeSpan.FromMinutes(10);
    private const int MaxEntries = 10_000;
    private const int MaxIdLength = 200;

    private sealed record Entry(string Fingerprint, Task<(string Answer, bool Wrote)> Run, long StartedAt);

    private readonly Dictionary<(string Caller, string Tool, string Id), Entry> _entries = new();
    private readonly object _gate = new();

    public async Task<string> OnceAsync(
        string caller, string tool, string? requestId, object arguments, Func<Task<(string Answer, bool Wrote)>> write)
    {
        if (string.IsNullOrEmpty(requestId)) return (await write()).Answer;
        if (requestId.Length > MaxIdLength) return $"Error: requestId must be at most {MaxIdLength} characters.";

        var fingerprint = Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(arguments)));
        var key = (caller, tool, requestId);
        TaskCompletionSource<(string, bool)>? mine = null;
        Task<(string Answer, bool Wrote)> run;
        lock (_gate)
        {
            Forget(Environment.TickCount64 - (long)Kept.TotalMilliseconds);
            if (_entries.TryGetValue(key, out var seen))
            {
                if (seen.Fingerprint != fingerprint)
                    return "Error: this requestId was already used for a different request. Use a new requestId for a new write.";
                run = seen.Run;
            }
            else
            {
                mine = new(TaskCreationOptions.RunContinuationsAsynchronously);
                run = mine.Task;
                _entries[key] = new Entry(fingerprint, run, Environment.TickCount64);
            }
        }
        if (mine is null) return (await run).Answer;

        try
        {
            var result = await write();
            // A refusal wrote nothing, so the same id may be tried again once what stood in the way is gone.
            if (!result.Wrote) lock (_gate) _entries.Remove(key);
            mine.SetResult(result);
            return result.Answer;
        }
        catch (Exception ex)
        {
            lock (_gate) _entries.Remove(key);
            mine.SetException(ex);
            throw;
        }
    }

    // Drops what is older than the cut-off and, if there are still too many, the oldest; what is still running stays.
    private void Forget(long cutOff)
    {
        var done = _entries.Where(e => e.Value.Run.IsCompleted).OrderBy(e => e.Value.StartedAt).ToList();
        var over = _entries.Count - MaxEntries + 1;
        foreach (var (key, entry) in done)
        {
            if (entry.StartedAt >= cutOff && over <= 0) break;
            _entries.Remove(key);
            over--;
        }
    }
}
