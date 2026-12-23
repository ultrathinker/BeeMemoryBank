using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace BeeMemoryBank.AppPaths;

/// <summary>
/// What a folder looks like from the point of view of "can a profile live here".
/// </summary>
public enum VaultFolderState
{
    /// <summary>The folder does not exist yet.</summary>
    Missing,
    /// <summary>The folder exists and has nothing in it.</summary>
    Empty,
    /// <summary>The folder holds a vault: a readable <c>beememorybank.db</c> with a SQLite header, or the boot store of a sealed vault.</summary>
    Vault,
    /// <summary>The folder has files, but no vault database.</summary>
    Other,
    /// <summary>A database file is there and is busy or cannot be read: whether it is a vault cannot be told.</summary>
    Unreadable,
}

/// <summary>
/// Knowledge about the files inside a vault directory that more than one component needs:
/// which files are runtime-only and must never be carried to another location, and how to
/// recognise a folder that already holds a vault.
/// </summary>
public static class VaultFiles
{
    /// <summary>The main database file of a vault.</summary>
    public const string DatabaseFileName = "beememorybank.db";

    // Written by a running node and meaningless anywhere else: copying node.lock or a stale
    // status/runtime descriptor next to a vault could make the next start think a node is
    // already running there. network.settings.json is not runtime state but follows the same rule for another
    // reason: it records that THIS computer lets the network reach the node ("Devices on my network"), a choice
    // made for one machine and one network, so a vault carried to another computer must start closed there.
    private static readonly HashSet<string> TransientFileNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "node.lock",
        ".runtime.json",
        "node.status.json",
        "node.failure.txt",
        NetworkSettingsFileName,
        NetworkListenerStateFileName,
        // The person's answers about networks (LAN sync, docs/design/lan-peer-sync.md 6): about this computer's networks only.
        TrustedNetworksFileName,
        TrustedNetworksFileName + ".lock",
        // Derived from tbl_user and rewritten at the first unlock of the database it belongs to: a copied vault must not
        // carry a hint mirror of an older state (the name matches Storage's PasswordHintFile.FileName; a test pins that).
        PasswordHintMirrorFileName,
    };

    /// <summary>
    /// The per-profile "Devices on my network" setting, written by the node's network settings store
    /// (Infrastructure, which cannot reference this library: a test keeps the two spellings equal).
    /// </summary>
    public const string NetworkSettingsFileName = "network.settings.json";

    /// <summary>Whether the node's network listener is really up (runtime state the node writes and the Api's announcer reads); see <c>LanListenerState</c>.</summary>
    public const string NetworkListenerStateFileName = "network.listening.json";

    /// <summary>Which networks the person trusts for LAN sync on this computer; see <c>TrustedNetworkStore</c> (Infrastructure; a test keeps the spellings equal).</summary>
    public const string TrustedNetworksFileName = "network.trusted.json";

    /// <summary>
    /// The derived pre-unlock copy of the password hints (Storage's <c>PasswordHintFile</c>): beside the boot store, rebuilt
    /// from the database at every unlock, never carried by a vault copy or a backup.
    /// </summary>
    public const string PasswordHintMirrorFileName = "beememorybank.hints.json";

    /// <summary>True for files that are never carried with a vault (lock, status, runtime descriptor, *.ready, the network setting).</summary>
    public static bool IsTransient(string fileName)
    {
        return TransientFileNames.Contains(fileName)
            || fileName.EndsWith(".ready", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Classifies <paramref name="directory"/>. Never throws for an unreadable folder: it reports <see cref="VaultFolderState.Other"/>.</summary>
    public static VaultFolderState Inspect(string directory)
    {
        try
        {
            if (!Directory.Exists(directory)) return VaultFolderState.Missing;
            var database = Path.Combine(directory, DatabaseFileName);
            if (File.Exists(database))
            {
                var header = DatabaseFileReader.ReadHeader(database);
                if (header.State == DatabaseHeaderState.Sqlite) return VaultFolderState.Vault;
                if (header.State == DatabaseHeaderState.Unavailable) return VaultFolderState.Unreadable;
            }
            // A sealed vault has no SQLite header: its database is encrypted. Its boot store is the plain file that says so
            // (docs/design/step-b-spec.md 7.6): the SQLite magic and our application id.
            var boot = Path.Combine(directory, VaultStoreProbe.Boot);
            if (!LinkEntry.IsLink(boot) && File.Exists(boot))
            {
                var header = DatabaseFileReader.ReadHeader(boot);
                if (header.State == DatabaseHeaderState.Unavailable) return VaultFolderState.Unreadable;
                if (header is { State: DatabaseHeaderState.Sqlite, ApplicationId: VaultStoreProbe.BootApplicationId }) return VaultFolderState.Vault;
            }
            return Directory.EnumerateFileSystemEntries(directory).Any() ? VaultFolderState.Other : VaultFolderState.Empty;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return VaultFolderState.Other;
        }
    }

    /// <summary>
    /// True when a node currently holds <c>node.lock</c> in <paramref name="directory"/>. bmbd opens
    /// the file with <see cref="FileShare.None"/> for its whole lifetime, so failing to open it
    /// means somebody is using the vault right now.
    /// </summary>
    public static bool IsLockedByNode(string directory)
    {
        var lockPath = Path.Combine(directory, "node.lock");
        if (!File.Exists(lockPath)) return false;
        try
        {
            using var probe = new FileStream(lockPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
            return false;
        }
        catch (IOException)
        {
            return true;
        }
        catch (UnauthorizedAccessException)
        {
            return true;
        }
    }
}
