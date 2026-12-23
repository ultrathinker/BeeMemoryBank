using System.Globalization;
using System.Text.RegularExpressions;

namespace BeeMemoryBank.AppPaths;

/// <summary>
/// Where the copies of the database a node takes before an update live inside its data folder, and what their files are called. One home for
/// the names: the code that writes them and the scanner that looks for unencrypted copies of the vault have to agree.
/// </summary>
public static partial class PreUpdateCopyLayout
{
    /// <summary>The folder of the copies, inside the data folder.</summary>
    public const string Folder = "pre-update";

    /// <summary>The prefix of a copy that is being written: it is not a copy until it has its final name.</summary>
    public const string PartialPrefix = ".partial-";

    /// <summary>The note that no copy was made, directly inside the data folder.</summary>
    public const string FailureFile = "pre-update-copy.failed.json";

    /// <summary>The name of a finished copy: when it was taken, and the schema it holds and the one it was taken for.</summary>
    public static string NameOf(DateTime takenUtc, int fromSchema, int toSchema) =>
        $"{takenUtc:yyyyMMdd'T'HHmmssfff'Z'}-schema-{fromSchema:000}-to-{toSchema:000}";

    /// <summary>
    /// True when the entry is a link (a symbolic link or a junction), whether or not its target exists. What makes, prunes and removes the
    /// copies asks it of every entry before it touches it: the check of a start cannot speak for a link made while the node runs.
    /// </summary>
    public static bool IsLink(string path) => LinkEntry.IsLink(path);

    /// <summary>True for the name of a finished copy.</summary>
    public static bool IsCopyName(string name) => CopyName().IsMatch(name);

    /// <summary>What <see cref="NameOf"/> wrote into the name of a finished copy.</summary>
    public static bool TryReadName(string name, out DateTime takenUtc, out int fromSchema, out int toSchema)
    {
        (takenUtc, fromSchema, toSchema) = (default, 0, 0);
        if (!IsCopyName(name)) return false;
        var parts = name.Split('-');
        return DateTime.TryParseExact(parts[0], "yyyyMMdd'T'HHmmssfff'Z'", CultureInfo.InvariantCulture,
                   DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out takenUtc)
            && int.TryParse(parts[2], CultureInfo.InvariantCulture, out fromSchema)
            && int.TryParse(parts[4], CultureInfo.InvariantCulture, out toSchema);
    }

    /// <summary>True for a path of a file directly inside a finished copy, or inside one being written.</summary>
    public static bool IsInACopy(string path)
    {
        var copy = Path.GetDirectoryName(path);
        var name = Path.GetFileName(copy);
        return name is not null && (IsCopyName(name) || name.StartsWith(PartialPrefix, StringComparison.Ordinal))
            && Path.GetFileName(Path.GetDirectoryName(copy)) == Folder;
    }

    /// <summary>
    /// True for the database of a copy (or of one being written), with its SQLite sidecars, given relative to the data folder with forward
    /// slashes. Nothing else in the folder of the copies counts: a file somebody put there is judged like any other file.
    /// </summary>
    public static bool IsCopiedDatabase(string relativePath)
    {
        var parts = relativePath.Split('/');
        return parts.Length == 3 && parts[0] == Folder
            && (IsCopyName(parts[1]) || parts[1].StartsWith(PartialPrefix, StringComparison.Ordinal))
            && CopiedDatabaseFile().IsMatch(parts[2]);
    }

    [GeneratedRegex(@"^\d{8}T\d{9}Z-schema-\d{3,}-to-\d{3,}$", RegexOptions.CultureInvariant)]
    private static partial Regex CopyName();

    [GeneratedRegex(@"^beememorybank\.db(-wal|-shm|-journal)?$", RegexOptions.CultureInvariant)]
    private static partial Regex CopiedDatabaseFile();
}
