using BeeMemoryBank.Core.Models;
using BeeMemoryBank.Crypto;

namespace BeeMemoryBank.Core.Services;

/// <summary>
/// Second-layer ("protected article") operations. The body is wrapped with a per-article passphrase
/// (<see cref="ProtectedContentCodec"/>) and then stored through the normal encrypted-body pipeline,
/// so the result is double-encrypted (master-DEK outer layer + passphrase inner layer).
///
/// Wrong passphrase surfaces as a <see cref="System.Security.Cryptography.CryptographicException"/>
/// from the codec (GCM tag mismatch); callers map that to "wrong password" / HTTP 401.
/// All methods require an unlocked session (they go through GetContentAsync/UpdateAsync).
/// </summary>
public partial class ArticleService
{
    /// <summary>Add passphrase protection to a currently-plaintext article.</summary>
    public Task ProtectAsync(Guid id, string passphrase, string? hint, string? expectedVersion = null) =>
        SaveAsync(id, new ArticleSave
        {
            Protection = ProtectionChange.Enable, NewPassphrase = passphrase, ProtectionHint = hint, ExpectedVersion = expectedVersion
        });

    /// <summary>Remove protection, restoring a plaintext body. Verifies the passphrase.</summary>
    public Task UnprotectAsync(Guid id, string passphrase, string? expectedVersion = null) =>
        SaveAsync(id, new ArticleSave { Protection = ProtectionChange.Disable, Passphrase = passphrase, ExpectedVersion = expectedVersion });

    /// <summary>Change the passphrase (and optionally the hint) on a protected article.</summary>
    public Task ChangePassphraseAsync(Guid id, string oldPassphrase, string newPassphrase, string? newHint, string? expectedVersion = null) =>
        SaveAsync(id, new ArticleSave
        {
            Protection = ProtectionChange.ChangePassphrase, Passphrase = oldPassphrase, NewPassphrase = newPassphrase,
            ProtectionHint = newHint, ExpectedVersion = expectedVersion
        });

    /// <summary>
    /// Read-only unlock: returns the decrypted plaintext of a protected article without changing
    /// any state. For a non-protected article it returns the content as-is. Wrong passphrase throws.
    /// </summary>
    public async Task<string> UnlockContentAsync(Guid id, string passphrase)
    {
        var content = await GetContentAsync(id);
        return ProtectedContentCodec.IsProtected(content)
            ? ProtectedContentCodec.Unwrap(content, passphrase)
            : content;
    }

    /// <summary>
    /// Save new plaintext into a protected article, re-wrapping it under the passphrase. The
    /// passphrase is FIRST verified against the existing body so a typo can't silently re-protect
    /// the article under a different passphrase.
    /// </summary>
    public Task UpdateProtectedContentAsync(Guid id, string newPlaintext, string passphrase, string? expectedVersion = null) =>
        SaveAsync(id, new ArticleSave { Content = newPlaintext, Passphrase = passphrase, ExpectedVersion = expectedVersion });
}
