namespace BeeMemoryBank.Core.Models;

/// <summary>What a history row written by the sync applier says about the text it holds (<c>tbl_article_version.replaced_kind</c>).</summary>
public static class ReplacedKind
{
    /// <summary>An edit made on another node, on top of exactly this text.</summary>
    public const string Replaced = "replaced";

    /// <summary>Two edits made without seeing each other: this is the text of one of them, which the article does not show.</summary>
    public const string Conflict = "conflict";

    /// <summary>It cannot be told whether the edits were parallel: the sender says nothing about what it edited.</summary>
    public const string Unknown = "unknown";

    /// <summary>
    /// <see cref="Conflict"/> or <see cref="Unknown"/> for the text of an edit that lost here: the article never showed
    /// it on this node, so it is not a state the article was in.
    /// </summary>
    public const string ConflictNotShown = "conflict-not-shown";
    public const string UnknownNotShown = "unknown-not-shown";
}

/// <summary>A text of an article that an edit from another node took the place of, or that lost to the article's own.</summary>
public sealed record ReplacedText(
    Guid ArticleId,
    string Title,
    string TreePath,
    byte[] Ciphertext,
    byte[] IV,
    byte[] EncryptedDek,
    byte[] DekIV,
    string? UpdatedBy,
    // When the row is made: null for a text the article showed until now, which takes the article's own "changed here"
    // time, so that "what changed since" finds exactly this row.
    DateTime? CreatedAt,
    string Kind);

/// <summary>One stored body in the history of an article: a version row or a conflict copy.</summary>
public sealed record HistoryBody(
    Guid RowId,
    bool IsConflictCopy,
    Guid ArticleId,
    byte[] Ciphertext,
    byte[] IV,
    byte[] EncryptedDek,
    byte[] DekIV);
