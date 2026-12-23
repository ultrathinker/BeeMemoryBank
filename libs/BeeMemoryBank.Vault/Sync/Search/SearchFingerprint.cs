using System.Security.Cryptography;
using System.Text;
using BeeMemoryBank.Core.Interfaces;
using BeeMemoryBank.Core.Services;

namespace BeeMemoryBank.Sync.Search;

/// <summary>
/// The keyed hash of the text an index document or a vector was built from. It tells "only the title or a tag changed" from
/// "the text changed" without keeping anything that reveals which articles have equal text. The key is a node data key: sealed
/// under the master DEK, carried forward by every rotation, so a rotation does not make anything look changed.
/// </summary>
public static class SearchFingerprint
{
    public static byte[] Of(byte[] key, string text) => HMACSHA256.HashData(key, Encoding.UTF8.GetBytes(text));

    /// <summary>
    /// Opens the node's fingerprint key, creating it on first use and replacing one that no longer opens (which costs one
    /// recomputation). Needs an unlocked session. The caller wipes the key.
    /// </summary>
    public static async Task<byte[]> LoadKeyAsync(ISearchStateRepository state, SessionService session)
    {
        var row = await state.GetSearchKeyRowAsync();
        if (row is not null && TryOpen(row, session) is { } key) return key;

        var fresh = NodeDataKeyEnvelope.Generate();
        var master = session.GetMasterDek();
        try
        {
            var (wrapped, iv) = NodeDataKeyEnvelope.Wrap(ISearchStateRepository.FingerprintKeyName, fresh, master);
            await state.SaveSearchKeyRowAsync(new WrappedSearchKey(wrapped, iv), row?.Wrapped);
        }
        finally
        {
            Array.Clear(master);
        }

        // The other worker may have written its key first: what is in the table is the key.
        var stored = await state.GetSearchKeyRowAsync();
        if (stored is null || TryOpen(stored, session) is not { } kept) return fresh;
        Array.Clear(fresh);
        return kept;
    }

    private static byte[]? TryOpen(WrappedSearchKey row, SessionService session)
    {
        var candidates = session.GetCandidateDeks();
        try
        {
            foreach (var dek in candidates)
            {
                if (NodeDataKeyEnvelope.TryUnwrap(ISearchStateRepository.FingerprintKeyName, row.Wrapped, row.Iv, dek) is { } key)
                    return key;
            }
            return null;
        }
        finally
        {
            foreach (var dek in candidates) Array.Clear(dek);
        }
    }
}
