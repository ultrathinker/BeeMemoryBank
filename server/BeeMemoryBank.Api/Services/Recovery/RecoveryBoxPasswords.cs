using BeeMemoryBank.Crypto;

namespace BeeMemoryBank.Api.Services.Recovery;

/// <summary>Trying a password on a box: only for a node that derives keys, so it is apart from the queries the blind node also links.</summary>
public static class RecoveryBoxPasswords
{
    /// <summary>
    /// Does this slot's password open the box, and to which key? The answer is remembered per box and slot, so each box costs one
    /// derivation. A heavy preset runs on the heavy-derivation queue; <see cref="KdfBusyException"/> says to ask again later.
    /// </summary>
    public static async Task<(bool Opens, string? Fingerprint)> TryPasswordAsync(
        this RecoveryBoxQueries queries, RecoveryBoxRow box, int slotId, string password)
    {
        if (await queries.CheckedAsync(box.BoxId, slotId) is { } known) return known;

        byte[]? Open() => RecoveryBoxCrypto.TryUnwrap(password, box.KdfPreset, box.Salt, box.Wrapped, box.Iv);
        var opened = RecoveryBoxKdf.Resolve(box.KdfPreset).IsHeavy ? await HeavyDerivationQueue.RunAsync(Open) : Open();
        string? fingerprint = null;
        if (opened is not null)
        {
            fingerprint = DekFingerprint.Of(opened);
            Array.Clear(opened);
        }
        await queries.RememberCheckAsync(box.BoxId, slotId, opened is not null, fingerprint);
        return (opened is not null, fingerprint);
    }
}
