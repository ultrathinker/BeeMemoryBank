using BeeMemoryBank.Core.Interfaces;
using BeeMemoryBank.Core.Models;
using BeeMemoryBank.Crypto;

namespace BeeMemoryBank.Core.Services;

/// <summary>
/// Removes the readable earlier texts a password-protected article must not have: history rows and conflict copies
/// left by releases that did not clean them when the protection arrived from another node. Texts sealed under a
/// password stay. Runs after every unlock and goes article by article; an article once checked is remembered and not
/// opened again. A restored or joined database brings articles without that mark, so their rows are checked anew.
/// </summary>
public static class ProtectedHistoryCleanup
{
    // Only one article's earlier texts (at most fifty and its conflict copies) are held in memory at a time.
    private const int Batch = 50;

    /// <returns>How many rows were removed.</returns>
    public static async Task<int> RunAsync(IConflictVersionRepository history, SessionService session)
    {
        var removed = 0;
        var done = new HashSet<Guid>();
        while (true)
        {
            // What was just handled is not taken twice, so a mark that could not be stored cannot keep this going.
            var next = (await history.ListProtectedToCheckAsync(Batch)).Where(done.Add).ToList();
            if (next.Count == 0) return removed;
            foreach (var articleId in next)
            {
                foreach (var body in await history.ListHistoryAsync(articleId))
                {
                    if (!IsReadable(body, session)) continue;
                    await history.DeleteHistoryBodyAsync(body);
                    removed++;
                }
                await history.MarkHistoryCheckedAsync(articleId);
            }
        }
    }

    // A row that does not open shows its text to nobody, so it is left alone.
    private static bool IsReadable(HistoryBody body, SessionService session)
    {
        try
        {
            var articleDek = session.TryUnwrapWithCandidates(masterDek =>
                EnvelopeFraming.Article.UnwrapDek(body.ArticleId, body.EncryptedDek, body.DekIV, masterDek));
            try
            {
                return !ProtectedContentCodec.IsProtected(
                    EnvelopeFraming.Article.DecryptBodyText(body.ArticleId, body.EncryptedDek, articleDek, body.Ciphertext, body.IV));
            }
            finally
            {
                Array.Clear(articleDek);
            }
        }
        // A damaged row (a nonce or key of the wrong size) is as unreadable as a wrong key, and must not end the run.
        catch (Exception ex) when (ex is System.Security.Cryptography.CryptographicException or ArgumentException or FormatException)
        {
            return false;
        }
    }
}
