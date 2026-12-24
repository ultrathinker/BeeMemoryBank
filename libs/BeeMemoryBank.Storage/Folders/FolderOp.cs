using BeeMemoryBank.Core.Models;

namespace BeeMemoryBank.Storage.Folders;

internal enum FolderOpKind
{
    Create,
    /// <summary>A rename or a move, see <see cref="RelocateKind"/>.</summary>
    Relocate,
    Delete,
    /// <summary>An article written into a folder.</summary>
    Write,
    /// <summary>An article deletion that names the folder it saw.</summary>
    Lookup,
    /// <summary>A folder deleted for good.</summary>
    Purge,
    /// <summary>A folder row as it stood before the history was kept: its path and state at the row's version.</summary>
    Row,
}

internal enum RelocateKind
{
    /// <summary>The whole path is set: the event does not say which of the two was done (release 2.13 and older).</summary>
    Path,
    /// <summary>The name only; the folder stays under the parent it has.</summary>
    Rename,
    /// <summary>The parent only; the folder keeps its name.</summary>
    Move,
}

/// <summary>
/// One thing known about folders, as its author saw it: the ids and the paths are theirs. Paths are canonical, the root is
/// "/". Two equal records are one operation.
/// </summary>
internal sealed record FolderOp
{
    public required FolderOpKind Kind { get; init; }
    public required RowVersion Version { get; init; }
    public Guid? FolderId { get; init; }

    /// <summary>The second id of a folder taken over from before the history: the same on every node that had it at that path.</summary>
    public Guid? Key { get; init; }

    private readonly string _path = "/";
    private readonly string? _newPath;

    public string Path { get => _path; init => _path = Canonical(value); }
    public string? NewPath { get => _newPath; init => _newPath = value == null ? null : Canonical(value); }

    /// <summary>A slash too many, as an old row or event may carry it, names the same folder.</summary>
    public static string Canonical(string path) =>
        path.Contains("//", StringComparison.Ordinal) || path.Length > 1 && path[^1] == '/'
            ? "/" + string.Join('/', path.Split('/', StringSplitOptions.RemoveEmptyEntries))
            : path;
    public RelocateKind How { get; init; }
    public Guid? ArticleId { get; init; }

    /// <summary>Writes: the newest rename or move the writer knew of that took a folder from the path or from above it.</summary>
    public RowVersion? Base { get; init; }

    public bool Deleted { get; init; }

    public static FolderOp Create(Guid id, string path, RowVersion version) =>
        new() { Kind = FolderOpKind.Create, FolderId = id, Path = path, Version = version };

    public static FolderOp Relocate(Guid id, string oldPath, string newPath, RowVersion version, RelocateKind how) =>
        new() { Kind = FolderOpKind.Relocate, FolderId = id, Path = oldPath, NewPath = newPath, How = how, Version = version };

    public static FolderOp Delete(Guid id, string path, RowVersion version) =>
        new() { Kind = FolderOpKind.Delete, FolderId = id, Path = path, Version = version };

    public static FolderOp Write(Guid? articleId, Guid? folderId, string path, RowVersion version, RowVersion? knownUpTo = null) =>
        new() { Kind = FolderOpKind.Write, ArticleId = articleId, FolderId = folderId, Path = path, Version = version, Base = knownUpTo };

    public static FolderOp Lookup(Guid articleId, Guid? folderId, string path, RowVersion version) =>
        new() { Kind = FolderOpKind.Lookup, ArticleId = articleId, FolderId = folderId, Path = path, Version = version };

    public static FolderOp Purge(Guid id, RowVersion version) =>
        new() { Kind = FolderOpKind.Purge, FolderId = id, Version = version };

    public static FolderOp Row(Guid id, string path, RowVersion version, bool deleted = false) =>
        new()
        {
            Kind = FolderOpKind.Row, FolderId = id, Key = FolderTree.RowKey(path), Path = path, Version = version, Deleted = deleted,
        };

    /// <summary>
    /// The order they are applied in, the same whatever order they arrived in: by version. At one version a row comes after
    /// the operation (it is the state that left), rows among themselves parents first.
    /// </summary>
    public static int InOrder(FolderOp x, FolderOp y)
    {
        if (x.Version != y.Version) return x.Version.IsNewerThan(y.Version) ? 1 : -1;

        var order = (x.Kind == FolderOpKind.Row).CompareTo(y.Kind == FolderOpKind.Row);
        if (order == 0 && x.Kind == FolderOpKind.Row)
        {
            order = x.Path.Count(c => c == '/').CompareTo(y.Path.Count(c => c == '/'));
            if (order == 0) order = x.Deleted.CompareTo(y.Deleted);
        }

        // Only rows of one version and made-up data get this far; the rest of the record settles it.
        if (order == 0) order = x.Kind.CompareTo(y.Kind);
        if (order == 0) order = string.CompareOrdinal(x.Path, y.Path);
        if (order == 0) order = string.CompareOrdinal(x.NewPath, y.NewPath);
        if (order == 0) order = x.How.CompareTo(y.How);
        if (order == 0) order = Nullable.Compare(x.FolderId, y.FolderId);
        if (order == 0) order = Nullable.Compare(x.Key, y.Key);
        if (order == 0) order = Nullable.Compare(x.ArticleId, y.ArticleId);
        if (order == 0) order = Nullable.Compare(x.Base?.LamportTs, y.Base?.LamportTs);
        if (order == 0) order = Nullable.Compare(x.Base?.SourceNodeId, y.Base?.SourceNodeId);
        return order != 0 ? order : x.Deleted.CompareTo(y.Deleted);
    }
}
