namespace BeeMemoryBank.Core.Interfaces;

/// <summary>
/// Something a node keeps beside the vault database about a person: their conversations and personal choices (chat.db), approvals they gave. Run when
/// a person is deleted or stops being a superadmin, and again for every tombstone at each start, so it must be repeatable.
/// </summary>
public interface IPersonRemovedHook
{
    /// <param name="before">What was made or approved before this moment goes; a demoted person's later work stays.</param>
    /// <param name="settingsToo">Also the personal choices that carry no date.</param>
    Task AfterPersonRemovedAsync(Guid personId, DateTime before, bool settingsToo, CancellationToken ct);
}
