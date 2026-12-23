namespace BeeMemoryBank.Sync;

/// <summary>
/// What a receiver did with one pushed event (<c>POST /api/sync/events</c>, the optional <c>outcomes</c> list of the answer).
/// A sender passes over everything but "later"; a word it does not know counts as "later".
/// </summary>
public sealed record SyncEventOutcome(Guid EventId, string Outcome);

public static class PushOutcomes
{
    /// <summary>Taken: applied, already here, or deliberately ignored.</summary>
    public const string Applied = "applied";

    /// <summary>Stored, applied once the receiver can (its vault is locked, a key is not there yet).</summary>
    public const string Held = "held";

    /// <summary>Not taken yet: send it again.</summary>
    public const string Later = "later";

    /// <summary>Never: the receiver has given up on it after its retry budget and keeps it in its quarantine.</summary>
    public const string Rejected = "rejected";

    /// <summary>Whether a sender may move its position over an event with this outcome.</summary>
    public static bool IsFinal(string? outcome) => outcome is Applied or Held or Rejected;
}
