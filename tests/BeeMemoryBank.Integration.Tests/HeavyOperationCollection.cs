using Xunit;

namespace BeeMemoryBank.Integration.Tests;

/// <summary>
/// Serializes the test classes that need <c>HeavyOperationLock.Instance</c> free — the single
/// process-wide semaphore shared by compaction, snapshot restore, network restore, DEK rotation
/// and the encryption of a node, which must never overlap.
///
/// Serialization is not optional here: <c>CompactionService.ExecuteAsync</c> takes the lock with
/// <c>WaitAsync(0)</c> and throws "Another compaction is already in progress" the instant it is
/// held, while restore takes the SAME lock and holds it for the length of a full restore. Two
/// unrelated test classes running in parallel are enough to fail the compaction one.
///
/// Nothing else runs beside it either (<c>DisableParallelization</c>): a node that encrypts itself holds
/// the same lock (<c>ExclusiveVault</c>), and test classes all over the project set such nodes up. A
/// compaction was refused, and a Dream run would have been stopped, because of a node of another class.
///
/// This used to be named for compaction alone, and the restore classes were left out of it on that
/// reading — which is exactly the flake it exists to prevent. If a test triggers restore,
/// compaction, or DEK rotation, or expects that no heavy operation is running, it belongs in this
/// collection. A class that only encrypts a node waits for the lock and may stay outside.
/// </summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class HeavyOperationCollection
{
    public const string Name = "HeavyOperation";
}

/// <summary>
/// Keeps the replica-package verifier away from other in-process hosts.  Its test phone creates and
/// immediately reopens a SQLite database below a WebApplicationFactory data directory; Windows can
/// otherwise still hold the just-created database while another host is disposing.
/// </summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class BlindReplicaVerificationCollection
{
    public const string Name = "BlindReplicaVerification";
}
