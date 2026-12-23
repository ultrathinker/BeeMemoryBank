namespace BeeMemoryBank.Sync;

/// <summary>
/// Not thrown any more: a link that comes before its attachment is kept and made when the attachment arrives
/// (<see cref="WaitingLinks"/>). The type can be removed with its line in docs/vault-split/shared-types.txt.
/// </summary>
public sealed class AttachmentNotYetKnownException(Guid mediaId)
    : Exception($"Attachment {mediaId} is not here yet."), IDeferrableSyncFailure;
