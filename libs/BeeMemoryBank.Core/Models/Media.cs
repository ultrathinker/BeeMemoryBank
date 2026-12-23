namespace BeeMemoryBank.Core.Models;

public class Media
{
    public Guid Id { get; set; }
    public Guid? ArticleId { get; set; }
    public string FileName { get; set; } = "";
    public string ContentType { get; set; } = "";
    public long FileSize { get; set; }
    // "image" = inline, referenced in the article's markdown body. "attachment" = shown in a
    // separate list below the article, never inlined. Existing rows default to "image".
    public string Kind { get; set; } = "image";
    // Owner key of whoever uploaded a row that isn't linked to an article yet (see
    // ArticleService.LinkAttachmentsAsync). Node-local, never synced; null once irrelevant.
    public string? UploadedBy { get; set; }
    public byte[] EncryptedDek { get; set; } = [];
    public byte[] DekIV { get; set; } = [];
    public byte[] IV { get; set; } = [];
    // Content-address (lowercase hex SHA-256) of this media's ciphertext in tbl_blob. The read
    // path resolves the bytes from the blob store by this hash and falls back to the .enc file when
    // it is null (a row that predates the blob store, or whose create event was compacted away).
    public string? CiphertextSha256 { get; set; }
    public string Status { get; set; } = "A";
    public long LamportTs { get; set; }
    public Guid? SourceNodeId { get; set; }
    public DateTime CreatedAt { get; set; }
    public DateTime? DeletedAt { get; set; }

    // A synced upload whose article is not here is kept unlinked, with one of these as UploadedBy (never an owner key, which
    // is "u<id>" or "a<id>"): the article's arrival claims it, the orphan cleanup removes it otherwise. "Link": it was a
    // media_link, which never reaches a protected article. The mark names an article, so unlike an owner key it goes with a
    // snapshot.
    public const string AwaitingPrefix = "awaiting-";
    public static string AwaitingByCreate(Guid articleId) => $"{AwaitingPrefix}create:{articleId}";
    public static string AwaitingByLink(Guid articleId) => $"{AwaitingPrefix}link:{articleId}";
    public static bool IsAwaiting(string? uploadedBy) => uploadedBy?.StartsWith(AwaitingPrefix, StringComparison.Ordinal) == true;
}
