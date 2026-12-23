namespace BeeMemoryBank.Core.Models;

public class SyncPosition
{
    public Guid RemoteNodeId { get; set; }
    public long LastSequenceNum { get; set; }
    public DateTime UpdatedAt { get; set; }

    /// <summary>
    /// <see cref="UpdatedAt"/> of a position a join snapshot brought: this node holds what the peer's log had up to it, and
    /// has not pulled from that peer itself.
    /// </summary>
    public static readonly DateTime NeverPulled = DateTime.UnixEpoch;

    public bool Inherited => UpdatedAt == NeverPulled;

    /// <summary>When this node last pulled from the peer; null when it never did.</summary>
    public DateTime? PulledAt => Inherited ? null : UpdatedAt;
}
