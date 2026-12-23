using System.Formats.Tar;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using BeeMemoryBank.Api.Models;
using BeeMemoryBank.Core.Interfaces;
using BeeMemoryBank.Core.IO;
using BeeMemoryBank.Core.Models;
using BeeMemoryBank.Crypto;
using BeeMemoryBank.Storage.Sqlite;
using BeeMemoryBank.Sync.Metadata;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;

namespace BeeMemoryBank.Api.Services;

public partial class SnapshotService
{
    private const string DbFileName = "beememorybank.db";
    private const string ManifestFileName = "manifest.json";

    private readonly string _dataPath;
    private readonly DbConnectionFactory _connFactory;
    private readonly INodeIdentityRepository? _nodeRepo;
    private readonly ILamportClock? _clock;
    private readonly ILogger<SnapshotService>? _logger;
    private readonly IRestoreReplayShieldRepository? _replayShieldRepo;
    private readonly IWhitelistRepository? _whitelistRepo;
    // The key-dependent steps (signing with the identity key, encrypting / decrypting the snapshot database). A full node passes
    // SessionSnapshotKeyOperations (master DEK); a blind node passes a signer that only has its external v=2 key (plan 3.5) and
    // refuses the rest. Null = no key capability at all (test scaffolding): nothing is encrypted and only a key-free identity signs.
    private readonly ISnapshotKeyOperations? _keys;
    private readonly ISyncProtocolPolicy? _protocolPolicy;
    private readonly IVaultGate? _vaultGate;

    public string SnapshotsDir => Path.Combine(_dataPath, "snapshots");

    /// <summary>The node's data folder: where its working copies of a join or a restore are made (<see cref="SnapshotStaging"/>).</summary>
    public string DataPath => _dataPath;

    /// <summary>
    /// Run after a restore replaced the database and before it is reported (release 2.12.0): the host closes the accounts the tombstones of removed
    /// people name (plan R1) and brings what lives beside the database in line (<see cref="DatabaseReplaced"/>). Best effort: a failure is logged,
    /// reported as a warning of the restore and run again at the next start.
    /// </summary>
    public Func<Task>? AfterRestoreAsync { get; init; }

    /// <summary>Tests only: runs right after a restore has replaced the content, so that a test can make what follows fail.</summary>
    internal Action? AfterCommit { get; set; }

    /// <summary>Tests only: runs right before a network restore commits.</summary>
    internal Action? BeforeCommit { get; set; }

    /// <summary>False when the work after the restore failed (the restore itself stands).</summary>
    private async Task<bool> RunAfterRestoreAsync()
    {
        if (AfterRestoreAsync is null) return true;
        try
        {
            await AfterRestoreAsync();
            return true;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger?.LogError("The work that follows a restore did not finish ({Failure}); the next start tries again.", ex.GetType().Name);
            return false;
        }
    }

    /// <summary>What a restore says when a step after the content was replaced failed: the restore stands.</summary>
    internal const string AfterSwapWarning = "A step after the content was replaced did not work. Restart the node; see its log if something looks wrong.";

    /// <summary>What a restore that replaced the database says when its follow-up work did not finish.</summary>
    internal const string AfterRestoreWarning = "Some of the clean-up after the restore did not finish. The node tries it again at the next start.";

    public SnapshotService(string dataPath, DbConnectionFactory connFactory,
        INodeIdentityRepository? nodeRepo = null, ILamportClock? clock = null,
        ILogger<SnapshotService>? logger = null,
        IRestoreReplayShieldRepository? replayShieldRepo = null,
        IWhitelistRepository? whitelistRepo = null,
        ISnapshotKeyOperations? keys = null,
        ISyncProtocolPolicy? protocolPolicy = null,
        IVaultGate? vaultGate = null)
    {
        _dataPath = dataPath;
        _connFactory = connFactory;
        _nodeRepo = nodeRepo;
        _clock = clock;
        _logger = logger;
        _replayShieldRepo = replayShieldRepo;
        _whitelistRepo = whitelistRepo;
        _keys = keys;
        _protocolPolicy = protocolPolicy;
        _vaultGate = vaultGate;
    }

    private async Task CleanupStagingOrFailAsync(string directory)
    {
        if (SnapshotStaging.TryCleanupDirectory(directory)) return;

        _logger?.LogError("Could not remove clear vault staging directory {StagingDirectory}; node repair is required.", directory);
        if (_connFactory.IsSealed && _vaultGate is not null)
            await _vaultGate.CloseAsync("clear staging cleanup failed");
        throw new IOException("The clear restore staging files could not be removed. The restore requires repair and was not reported as successful.");
    }

    public List<SnapshotInfo> List()
    {
        Directory.CreateDirectory(SnapshotsDir);
        return Directory.GetFiles(SnapshotsDir, "*.tar.gz")
            .Select(f => new SnapshotInfo(
                Path.GetFileName(f),
                new FileInfo(f).Length,
                File.GetLastWriteTimeUtc(f)))
            .OrderByDescending(s => s.CreatedAt)
            .ToList();
    }

    public int PruneOldSnapshots(int keepCount = 2)
    {
        Directory.CreateDirectory(SnapshotsDir);
        var files = Directory.GetFiles(SnapshotsDir, "*.tar.gz")
            .Select(f => new FileInfo(f))
            .OrderByDescending(f => f.LastWriteTimeUtc)
            .ToList();

        if (files.Count <= keepCount) return 0;

        int deleted = 0;
        foreach (var fi in files.Skip(keepCount))
        {
            File.Delete(fi.FullName);
            var sigPath = $"{fi.FullName}.sig";
            if (File.Exists(sigPath))
                File.Delete(sigPath);
            deleted++;
        }

        return deleted;
    }

    public bool Delete(string fileName)
    {
        var safeName = Path.GetFileName(fileName);
        if (!safeName.EndsWith(".tar.gz", StringComparison.OrdinalIgnoreCase)) return false;

        var filePath = Path.Combine(SnapshotsDir, safeName);
        if (!File.Exists(filePath)) return false;

        File.Delete(filePath);
        var sigPath = $"{filePath}.sig";
        if (File.Exists(sigPath))
            File.Delete(sigPath);

        return true;
    }

    public string GetSnapshotPath(string fileName)
    {
        var safeName = Path.GetFileName(fileName);
        if (!safeName.EndsWith(".tar.gz", StringComparison.OrdinalIgnoreCase) && !safeName.EndsWith(".bin", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("Invalid snapshot file name");
        var filePath = Path.Combine(SnapshotsDir, safeName);
        if (!File.Exists(filePath))
            throw new FileNotFoundException($"Snapshot {safeName} not found");
        return filePath;
    }

    public string? FindSnapshotFileById(Guid id)
    {
        Directory.CreateDirectory(SnapshotsDir);
        // Match the exact filename suffix `-<id:N>.<ext>` to avoid substring collisions on
        // arbitrary filenames in the directory. SaveUploadedAsync names files
        // `imported-<originator>-<id:N>.bin`; CreateAsync uses `bmb-snapshot-<timestamp>.tar.gz`
        // (timestamps never contain a 32-hex GUID by construction).
        var idStr = id.ToString("N");
        var rootedDir = Path.GetFullPath(SnapshotsDir);
        foreach (var file in Directory.GetFiles(SnapshotsDir))
        {
            var name = Path.GetFileNameWithoutExtension(file);
            if (!name.EndsWith("-" + idStr, StringComparison.OrdinalIgnoreCase)) continue;
            // Defensive: ensure resolved path is inside SnapshotsDir.
            var resolved = Path.GetFullPath(file);
            if (!resolved.StartsWith(rootedDir + Path.DirectorySeparatorChar, StringComparison.Ordinal)
                && resolved != rootedDir) continue;
            return file;
        }
        return null;
    }
}
