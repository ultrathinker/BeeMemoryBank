using BeeMemoryBank.Sync;
using FluentAssertions;
using Microsoft.Data.Sqlite;
using Xunit;

namespace BeeMemoryBank.Sync.Tests;

/// <summary>
/// What a failed apply costs: a passing condition of this node's storage (busy, locked, full disk, I/O error) is
/// retried for hours; a fault of the event itself (a constraint, a corrupt row) is given up after a handful of tries.
/// </summary>
public class DeliveryFailureKindTests
{
    [Theory]
    [InlineData(5)]   // SQLITE_BUSY
    [InlineData(6)]   // SQLITE_LOCKED
    [InlineData(10)]  // SQLITE_IOERR
    [InlineData(13)]  // SQLITE_FULL
    public void APassingStorageCondition_IsDeferred(int code) =>
        SyncFailureClassifier.Classify(new SqliteException("storage", code)).Should().Be(Core.Interfaces.SyncFailureKind.Deferred);

    [Fact]
    public void AFullDiskOrABrokenFile_IsDeferred()
    {
        SyncFailureClassifier.Classify(new IOException("There is not enough space on the disk.")).Should().Be(Core.Interfaces.SyncFailureKind.Deferred);
        SyncFailureClassifier.Classify(new InvalidOperationException("import failed", new SqliteException("full", 13)))
            .Should().Be(Core.Interfaces.SyncFailureKind.Deferred, "a wrapped storage error is the same storage error");
    }

    [Theory]
    [InlineData(19)]  // SQLITE_CONSTRAINT (UNIQUE, FOREIGN KEY)
    [InlineData(11)]  // SQLITE_CORRUPT
    [InlineData(1)]   // SQLITE_ERROR (no such table)
    public void AFaultOfTheEventOrTheSchema_IsPermanent(int code) =>
        SyncFailureClassifier.Classify(new SqliteException("fault", code)).Should().Be(Core.Interfaces.SyncFailureKind.Permanent);

    [Fact]
    public void AnOrdinaryException_IsPermanent() =>
        SyncFailureClassifier.Classify(new InvalidDataException("bad signature")).Should().Be(Core.Interfaces.SyncFailureKind.Permanent);
}
