namespace BeeMemoryBank.Core.Interfaces;

/// <summary>
/// Something a node keeps beside the vault database that has to be brought in line when that database is replaced by a restore: a store that
/// refers to users by their numeric id (chat.db), or one that describes the replaced content (an index). Run by
/// <see cref="Services.DatabaseReplaced"/> after the restore and, when it failed there, again at the next start, so it must be repeatable.
/// </summary>
public interface IDatabaseReplacedHook
{
    /// <param name="replacedAccounts">The account ids that no longer name the person they named before the restore (or name nobody). Empty when the
    /// accounts did not change (a network restore keeps them).</param>
    Task AfterDatabaseReplacedAsync(IReadOnlyCollection<long> replacedAccounts, CancellationToken ct);
}
