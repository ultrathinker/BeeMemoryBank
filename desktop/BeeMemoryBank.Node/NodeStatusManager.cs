using System.Text.Json;
using BeeMemoryBank.Hosting;

namespace BeeMemoryBank.Node;

/// <summary>
/// Represents the serialized overall status of the node orchestrator.
/// </summary>
public record NodeStatus(
    int Pid,
    string Status,
    DateTime StartupTimeUtc,
    IReadOnlyDictionary<string, ChildNodeStatus> Children
);

/// <summary>
/// Represents the status info of a specific child node process.
/// </summary>
public record ChildNodeStatus(
    int Pid,
    IReadOnlyList<string> Urls,
    string Version
);

/// <summary>
/// Represents the serialized lightweight runtime descriptor of the node.
/// </summary>
public record RuntimeDescriptor(
    int Pid,
    string? FrontUrl,
    string Version,
    string Mode
);

/// <summary>
/// Manages the orchestrator's state/status file.
/// </summary>
public class NodeStatusManager
{
    private static readonly JsonSerializerOptions JsonOpts = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true
    };

    public const string FailureFileName = "node.failure.txt";
    private const int MaxFailureReasonLength = 2000;

    private readonly string _statusFilePath;
    private readonly string _runtimeFilePath;
    private readonly string _failureFilePath;
    private readonly string? _frontUrl;
    private readonly string _version;
    private readonly string _mode;

    public NodeStatusManager(
        string dataDirectory,
        string? frontUrl = null,
        string? version = null,
        string mode = "production")
    {
        _statusFilePath = Path.Combine(dataDirectory, "node.status.json");
        _runtimeFilePath = Path.Combine(dataDirectory, ".runtime.json");
        _failureFilePath = Path.Combine(dataDirectory, FailureFileName);
        _frontUrl = frontUrl;
        // Default to the version this build actually is (repo VERSION via Directory.Build.props),
        // not a literal that goes stale on the next release.
        _version = version ?? BeeMemoryBank.Hosting.AssemblyVersion.Of(typeof(NodeStatusManager).Assembly);
        _mode = mode;
    }

    /// <summary>
    /// Writes the ready-state of all processes to node.status.json and .runtime.json.
    /// </summary>
    public void WriteStatus(IReadOnlyDictionary<string, ReadyFileInfo> childrenInfos)
    {
        var children = childrenInfos.ToDictionary(
            kvp => kvp.Key,
            kvp => new ChildNodeStatus(kvp.Value.Pid, kvp.Value.Urls, kvp.Value.Version)
        );

        var status = new NodeStatus(
            Pid: Environment.ProcessId,
            Status: "Ready",
            StartupTimeUtc: DateTime.UtcNow,
            Children: children
        );

        try
        {
            var json = JsonSerializer.Serialize(status, JsonOpts);
            File.WriteAllText(_statusFilePath, json);
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[NodeStatusManager] Failed to write status file: {ex.Message}");
        }

        try
        {
            var runtime = new RuntimeDescriptor(
                Pid: Environment.ProcessId,
                FrontUrl: _frontUrl,
                Version: _version,
                Mode: _mode
            );
            var runtimeJson = JsonSerializer.Serialize(runtime, JsonOpts);
            File.WriteAllText(_runtimeFilePath, runtimeJson);
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[NodeStatusManager] Failed to write runtime descriptor file: {ex.Message}");
        }
    }

    /// <summary>
    /// Deletes the status and runtime files upon clean shutdown.
    /// </summary>
    public void DeleteStatus()
    {
        try
        {
            if (File.Exists(_statusFilePath))
            {
                File.Delete(_statusFilePath);
            }
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[NodeStatusManager] Failed to delete status file: {ex.Message}");
        }

        try
        {
            if (File.Exists(_runtimeFilePath))
            {
                File.Delete(_runtimeFilePath);
            }
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[NodeStatusManager] Failed to delete runtime descriptor file: {ex.Message}");
        }
    }

    /// <summary>
    /// Writes the reason for a critical node stop so the desktop shell can display it.
    /// </summary>
    public void WriteFailure(string reason)
    {
        try
        {
            var trimmed = reason.Length > MaxFailureReasonLength
                ? reason[..MaxFailureReasonLength]
                : reason;
            File.WriteAllText(_failureFilePath, trimmed);
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[NodeStatusManager] Failed to write failure file: {ex.GetType().Name}");
        }
    }

    /// <summary>
    /// Removes any previous critical-failure reason file.
    /// </summary>
    public void DeleteFailure()
    {
        try
        {
            if (File.Exists(_failureFilePath))
            {
                File.Delete(_failureFilePath);
            }
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[NodeStatusManager] Failed to delete failure file: {ex.GetType().Name}");
        }
    }

    /// <summary>
    /// Reads the last critical-failure reason from <paramref name="dataDirectory"/>, or null if absent.
    /// </summary>
    public static string? ReadFailure(string dataDirectory)
    {
        try
        {
            var path = Path.Combine(dataDirectory, FailureFileName);
            if (!File.Exists(path)) return null;
            var text = File.ReadAllText(path).Trim();
            if (text.Length == 0) return null;
            return text.Length > MaxFailureReasonLength ? text[..MaxFailureReasonLength] : text;
        }
        catch
        {
            return null;
        }
    }
}
