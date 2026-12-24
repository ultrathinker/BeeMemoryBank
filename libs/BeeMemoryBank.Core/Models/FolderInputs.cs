namespace BeeMemoryBank.Core.Models;

public enum FolderChangeKind
{
    Create,
    /// <summary>A rename or a move.</summary>
    Relocate,
    Delete,
    /// <summary>The folder was deleted for good.</summary>
    Purge,
}

/// <summary>An operation on a folder as its author saw it: the id and the paths are theirs.</summary>
public sealed record FolderChange(FolderChangeKind Kind, Guid FolderId, string Path, RowVersion Version)
{
    /// <summary>A rename or move: the path it gave.</summary>
    public string? NewPath { get; init; }

    /// <summary>A rename or move: which of the two. Null when the author did not say (release 2.13 and older): the whole path is set.</summary>
    public bool? Moved { get; init; }

    /// <summary>The second id of a folder taken over from before the history, the same on every node.</summary>
    public Guid? Key { get; init; }
}

/// <summary>Where the author of an article write, or of a deletion, saw the article: the folder's ids and path are theirs.</summary>
public sealed record ArticleFolderWrite(Guid ArticleId, string Path, RowVersion Version)
{
    public Guid? FolderId { get; init; }
    public Guid? FolderKey { get; init; }

    /// <summary>A write: the newest rename or move the writer knew of that took a folder from the path or from above it.</summary>
    public RowVersion? KnownUpTo { get; init; }
}

/// <summary>A folder of this node; no id and "/" for the root.</summary>
public sealed record FolderPlace(Guid? FolderId, string Path)
{
    public static readonly FolderPlace Root = new(null, "/");
}
