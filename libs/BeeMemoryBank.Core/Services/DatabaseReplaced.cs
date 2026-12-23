using System.Text.Json;
using BeeMemoryBank.Core.Interfaces;
using Microsoft.Extensions.Logging;

namespace BeeMemoryBank.Core.Services;

/// <summary>
/// "The vault database was replaced, and what lives beside it has not caught up yet", kept as a file in the data folder: a restore writes it before it
/// replaces anything, and it goes only when every <see cref="IDatabaseReplacedHook"/> of the host has succeeded. A process that dies in between, or a
/// hook that fails, leaves it for the next start, which runs only the hooks that are not done. It holds the account ids the restore gave to someone
/// else (numbers, nothing more) and the names of the hooks done.
/// <para>
/// Those ids are written before the swap (<see cref="Expect"/>), under the node id the database has if the swap happens: they count once the node has
/// that id, so a process that dies right after the swap loses nothing, and a swap that did not happen names nobody.
/// </para>
/// </summary>
public static class DatabaseReplaced
{
    private const string FileName = "database-replaced.pending";

    private const string CannotBeWrittenOver =
        "The record of an earlier replacement of the database (database-replaced.pending) cannot be read, so it is not written over. " +
        "Restart the node and try again. Nothing was changed.";

    private sealed record Expected(Guid NodeId, List<long> Accounts);

    private sealed record State(List<long> Accounts, List<Expected> Waiting, List<string>? Done = null);

    /// <summary>
    /// Records the replacement; ids of a restore that was not followed through yet are kept beside the new ones. Returns what takes this record back
    /// (and nothing else), for a replacement that did not happen after all.
    /// </summary>
    public static Action Mark(string dataPath, IReadOnlyCollection<long>? replacedAccounts = null)
    {
        var (state, before) = ReadToWriteOver(dataPath);
        state.Accounts.AddRange((replacedAccounts ?? []).Except(state.Accounts).ToList());
        Write(dataPath, state with { Done = [] });   // another replacement: every hook has it to do
        return () => PutBack(dataPath, before);
    }

    /// <summary>
    /// A swap is about to happen, after which the node is <paramref name="newNodeId"/> and these account ids name somebody else.
    /// <paramref name="currentNodeId"/> is what the node is now: ids that waited for it are certain. Returns what takes this record back, for a swap
    /// that did not happen.
    /// </summary>
    public static Action Expect(string dataPath, Guid? currentNodeId, Guid newNodeId, IReadOnlyCollection<long> replacedAccounts)
    {
        var (state, before) = ReadToWriteOver(dataPath);
        Settle(state, currentNodeId);
        state.Waiting.Add(new Expected(newNodeId, [.. replacedAccounts]));
        Write(dataPath, state with { Done = [] });
        return () => PutBack(dataPath, before);
    }

    public static bool IsPending(string dataPath) => File.Exists(Path.Combine(dataPath, FileName));

    /// <summary>True while the hook of this name has a replacement to follow (also when the record cannot be read).</summary>
    public static bool IsOwed(string dataPath, string hook)
    {
        if (!IsPending(dataPath)) return false;
        try { return Parse(Text(dataPath))?.Done?.Contains(hook) != true; }
        catch (FileNotFoundException) { return false; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return true; }
    }

    /// <summary>
    /// Runs every hook that is not done, one failing does not stop the next. True when all succeeded and the mark is gone (or there was none). A mark
    /// that cannot be read right now stops nothing: the hooks run with no account named, the mark stays as it is, and the answer is false.
    /// </summary>
    public static async Task<bool> RunHooksAsync(string dataPath, Guid? currentNodeId, IEnumerable<IDatabaseReplacedHook> hooks, ILogger? logger = null,
        CancellationToken ct = default)
    {
        if (!IsPending(dataPath)) return true;
        var state = new State([], []);
        var held = false;
        try { state = Parse(Text(dataPath)) ?? state; }
        catch (FileNotFoundException) { return true; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            held = true;
            logger?.LogError("The mark of a replaced database cannot be read ({Failure}); the next start reads it again.", ex.GetType().Name);
        }

        // Kept as certain before the hooks run: a later restore gives the node another id.
        if (Settle(state, currentNodeId) && !held) Keep(dataPath, state, logger);
        var done = state.Done ?? [];
        var failed = false;
        foreach (var hook in hooks)
        {
            var name = hook.GetType().FullName!;
            if (done.Contains(name)) continue;
            try
            {
                await hook.AfterDatabaseReplacedAsync(state.Accounts, ct);
                done.Add(name);
                if (!held) Keep(dataPath, state with { Done = done }, logger);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                failed = true;
                logger?.LogError("A step that follows a replaced database failed ({Hook}: {Failure}); the next start runs it again.",
                    hook.GetType().Name, ex.GetType().Name);
            }
        }
        if (failed || held) return false;
        try { File.Delete(Path.Combine(dataPath, FileName)); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger?.LogWarning("The mark of a replaced database could not be removed ({Failure}).", ex.GetType().Name);
        }
        return true;
    }

    // A mark that can not be rewritten costs at most a second run of what is done already.
    private static void Keep(string dataPath, State state, ILogger? logger)
    {
        try { Write(dataPath, state); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger?.LogWarning("The mark of a replaced database could not be rewritten ({Failure}).", ex.GetType().Name);
        }
    }

    private static bool Settle(State state, Guid? nodeId)
    {
        var happened = state.Waiting.Where(w => w.NodeId == nodeId).ToList();
        foreach (var expected in happened)
        {
            state.Accounts.AddRange(expected.Accounts.Except(state.Accounts).ToList());
            state.Waiting.Remove(expected);
        }
        return happened.Count > 0;
    }

    // Shared so widely that reading never keeps a writer from replacing the file.
    private static string Text(string dataPath)
    {
        using var stream = new FileStream(Path.Combine(dataPath, FileName), FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }

    // Null: not a record (damaged).
    private static State? Parse(string text)
    {
        try { return JsonSerializer.Deserialize<State>(text) is { Accounts: not null, Waiting: not null } state ? state : null; }
        catch (JsonException) { return null; }
    }

    // What is there now, for a caller about to write over it: a record that cannot be read is not written over.
    private static (State State, string? Text) ReadToWriteOver(string dataPath)
    {
        if (!IsPending(dataPath)) return (new State([], []), null);
        try
        {
            var text = Text(dataPath);
            return Parse(text) is { } state ? (state, text) : throw new InvalidOperationException(CannotBeWrittenOver);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new InvalidOperationException(CannotBeWrittenOver, ex);
        }
    }

    private static void PutBack(string dataPath, string? before)
    {
        try
        {
            if (before is null) File.Delete(Path.Combine(dataPath, FileName));
            else Replace(dataPath, before);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // The record stays as written: what that costs is one more run of what follows a replacement.
        }
    }

    private static void Write(string dataPath, State state) => Replace(dataPath, JsonSerializer.Serialize(state));

    // Whole or not at all: a half-written mark would be read as none of this.
    private static void Replace(string dataPath, string text)
    {
        var path = Path.Combine(dataPath, FileName);
        File.WriteAllText(path + ".tmp", text);
        File.Move(path + ".tmp", path, overwrite: true);
    }
}
