using System.Runtime.InteropServices;

namespace BeeMemoryBank.Cli;

/// <summary>
/// The full node's container runs the node as an unprivileged user, while <c>docker exec</c> enters it as root: a command run that way would
/// leave files in the data folder that the node cannot read or write. So a command that starts as root gives up root for the node's user. The
/// entrypoint writes that user to <c>/run/bmb/run-as</c> (a folder only root writes); where it wrote nothing (a container with its own
/// <c>user:</c>, a read-only root file system) the full node's image says to go on as the owner of the data folder. Outside the container
/// neither is there.
/// </summary>
internal static class ContainerUser
{
    private const string RunAsFile = "/run/bmb/run-as";
    private const string AsDataOwner = "BMB_CLI_AS_DATA_OWNER";

    public static void Apply()
    {
        if (!OperatingSystem.IsLinux() || geteuid() != 0) return;
        var runAs = File.Exists(RunAsFile) ? File.ReadAllText(RunAsFile) : null;
        var dataPath = Environment.GetEnvironmentVariable("BMB_DATA_PATH") ?? "/app/data";
        try
        {
            if (Target(runAs, Environment.GetEnvironmentVariable(AsDataOwner) == "1", () => OwnerOf(dataPath)) is not { } user) return;
            // The group first: once the user is dropped it can no longer be changed. A failure stops the command rather than go on as root.
            if (setgroups(0, IntPtr.Zero) != 0 || setgid(user.Gid) != 0 || setuid(user.Uid) != 0)
                throw new InvalidOperationException();
            var appUser = Environment.GetEnvironmentVariable("APP_UID") ?? "1654";
            Environment.SetEnvironmentVariable("HOME", user.Uid.ToString() == appUser ? "/home/app" : "/");
        }
        catch (Exception ex) when (ex is FormatException or InvalidOperationException or IOException or UnauthorizedAccessException)
        {
            Console.Error.WriteLine("Could not switch to the node's user. Run the command with: docker exec --user <the node's user> …");
            Environment.Exit(1);
        }
    }

    /// <summary>Whom a command started as root goes on as; null: it stays root. Throws <see cref="FormatException"/> for a damaged file.</summary>
    internal static (uint Uid, uint Gid)? Target(string? runAs, bool inNodeImage, Func<(uint Uid, uint Gid)?> dataOwner)
    {
        if (runAs is null)
            return inNodeImage && dataOwner() is { Uid: not 0 } owner ? owner : null;
        var parts = runAs.Trim().Split(':');
        if (parts.Length != 2 || !uint.TryParse(parts[0], out var uid) || !uint.TryParse(parts[1], out var gid))
            throw new FormatException("The file that names the node's user is damaged.");
        return uid == 0 ? null : (uid, gid);
    }

    /// <summary>The owner of a folder; null when it cannot be asked. <c>struct statx</c> is the same on every architecture, unlike <c>struct stat</c>.</summary>
    internal static (uint Uid, uint Gid)? OwnerOf(string path)
    {
        const int FromWorkingDirectory = -100;
        const uint UidAndGid = 0x8 | 0x10;
        var answer = new byte[256];
        if (statx(FromWorkingDirectory, path, 0, UidAndGid, answer) != 0) return null;
        return (BitConverter.ToUInt32(answer, 20), BitConverter.ToUInt32(answer, 24));
    }

    [DllImport("libc")]
    private static extern int statx(int directory, [MarshalAs(UnmanagedType.LPUTF8Str)] string path, int flags, uint mask, [Out] byte[] answer);

    [DllImport("libc")]
    private static extern uint geteuid();

    [DllImport("libc")]
    private static extern int setgroups(nuint size, IntPtr list);

    [DllImport("libc")]
    private static extern int setgid(uint gid);

    [DllImport("libc")]
    private static extern int setuid(uint uid);
}
