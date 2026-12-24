namespace BeeMemoryBank.Core.Models;

/// <remarks>
/// AUDIT NOTE: Title, TreePath are stored in plaintext by design. This enables
/// tree navigation, search, MCP queries, and folder operations without requiring vault unlock.
/// Article bodies are E2E encrypted (AES-256-GCM, per-article DEK). The trade-off is
/// intentional: metadata privacy vs. usability for a personal knowledge base.
/// See docs/adr/0005-plaintext-metadata.md.
/// </remarks>
public class Article
{
    public Guid Id { get; set; }
    public string Title { get; set; } = "";
    public string TreePath { get; set; } = "/";
    public Guid? FolderId { get; set; }

    /// <summary>
    /// Of a trashed article: the folder it was deleted from, when the deletion said which (<see cref="FolderId"/> is null).
    /// </summary>
    public Guid? TrashFolderId { get; set; }

    /// <summary>
    /// Of a trashed article: where that folder stands now, or null when it does not (deleted, or not known here). Its
    /// rights then say who may see the article; without it, only someone who sees the whole bank does.
    /// </summary>
    public string? TrashFolderPath { get; set; }
    public byte[]? EmbeddingProjection { get; set; }
    public string? EmbeddingModelVersion { get; set; }
    /// <summary>The vectors are behind the article. Read from the node's search state; writing it changes nothing.</summary>
    public bool EmbeddingPending { get; set; } = true;

    public string Status { get; set; } = "A";
    public long LamportTs { get; set; }
    public Guid? SourceNodeId { get; set; }
    public DateTime CreatedAt { get; set; }
    public DateTime UpdatedAt { get; set; }
    public DateTime? DeletedAt { get; set; }

    // When this node last saw the article change, by its own clock and never going backwards. Set by the database,
    // local to the node: it is what "changed after" is answered with, while UpdatedAt stays the time of the author.
    public DateTime? ChangedAt { get; set; }

    // Second-layer ("protected") encryption. Protected == true means the body holds a
    // passphrase-encrypted BMBENC1 blob (see ProtectedContentCodec); it is DERIVED from the body
    // content on every write, so it can never desync from what's actually stored. ProtectionHint is
    // an optional plaintext reminder shown on the lock screen before the passphrase is entered.
    public bool Protected { get; set; }
    public string? ProtectionHint { get; set; }

    // Set when this row mirrors an article from a remote BMB node. Non-null
    // makes the row read-only at the repository layer (a hard refusal, not a write-through
    // to the owner node).
    public Guid? RemoteSubscriptionId { get; set; }
    public string? RemoteOriginId { get; set; }
    public long? RemoteVersion { get; set; }
    public string? RemoteUpdatedBy { get; set; }
}
