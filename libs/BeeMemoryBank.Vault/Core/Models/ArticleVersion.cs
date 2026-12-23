namespace BeeMemoryBank.Core.Models;

public class ArticleVersion
{
    public Guid Id { get; set; }
    public Guid ArticleId { get; set; }
    public int VersionNumber { get; set; }
    public string Title { get; set; } = "";
    public string TreePath { get; set; } = "";
    public byte[] Ciphertext { get; set; } = [];
    public byte[] IV { get; set; } = [];
    public byte[] EncryptedDek { get; set; } = [];
    public byte[] DekIV { get; set; } = [];
    public string? UpdatedBy { get; set; }
    public DateTime CreatedAt { get; set; }
    /// <summary>A <see cref="ReplacedKind"/> for a text an edit from another node took the place of; null for a local edit.</summary>
    public string? ReplacedKind { get; set; }
}
