using BeeMemoryBank.Core.Exceptions;
using BeeMemoryBank.Core.Services;
using BeeMemoryBank.Sync.DekRotation;
using Microsoft.Data.Sqlite;

namespace BeeMemoryBank.Sync.Tests;

/// <summary>The gates these tests hold are one per process: nothing else runs beside them.</summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class ProcessGatesCollection
{
    public const string Name = "ProcessGates";
}

[Collection(ProcessGatesCollection.Name)]
public sealed class ExclusiveVaultTests
{
    private static readonly ExclusiveVaultOptions Short = new() { Wait = TimeSpan.FromMilliseconds(300) };
    private static readonly TimeSpan Soon = TimeSpan.FromSeconds(10);

    [Fact]
    public async Task ASyncSessionThatDoesNotEnd_IsARefusal_AndEverythingIsGivenBack()
    {
        using (await EventWriteGate.SyncSessions.EnterAdmissionAsync())
        {
            var refused = async () => await ExclusiveVault.EnterAsync(Short);
            (await refused.Should().ThrowAsync<ExclusiveVaultBusyException>()).Which.Step.Should().Be("a sync session");
        }
        await EverythingIsFreeAsync();
    }

    [Fact]
    public async Task ABusyHeavyOperation_IsARefusal_AndNothingIsClosedWhileItIsWaitedFor()
    {
        await HeavyOperationLock.Instance.WaitAsync();
        try
        {
            var refused = async () => await ExclusiveVault.EnterAsync(Short);
            (await refused.Should().ThrowAsync<ExclusiveVaultBusyException>()).Which.Step.Should().Be("another heavy operation");
            (await EventWriteGate.Instance.EnterAdmissionAsync().WaitAsync(Soon)).Dispose();
            (await EventWriteGate.SyncSessions.EnterAdmissionAsync().WaitAsync(Soon)).Dispose();
        }
        finally
        {
            HeavyOperationLock.Instance.Release();
        }
        await EverythingIsFreeAsync();
    }

    [Fact]
    public async Task ACancelledWait_ThrowsTheCancellation_AndEverythingIsGivenBack()
    {
        using (await EventWriteGate.Instance.EnterAdmissionAsync())
        {
            using var cancel = new CancellationTokenSource(TimeSpan.FromMilliseconds(200));
            var cancelled = async () => await ExclusiveVault.EnterAsync(new ExclusiveVaultOptions(), cancel.Token);
            await cancelled.Should().ThrowAsync<OperationCanceledException>();
        }
        await EverythingIsFreeAsync();
    }

    [Fact]
    public async Task AWriteInFlight_IsWaitedFor()
    {
        var write = await EventWriteGate.Instance.EnterAdmissionAsync();
        var entering = ExclusiveVault.EnterAsync(new ExclusiveVaultOptions());

        await Task.Delay(300);
        entering.IsCompleted.Should().BeFalse();
        write.Dispose();
        (await entering.WaitAsync(Soon)).Dispose();
        await EverythingIsFreeAsync();
    }

    [Fact]
    public void WhatCanPass_IsTemporary_AndWhatIsWrongWithTheDataIsNot()
    {
        RotationFailures.IsTemporary(new SessionLockedException("locked")).Should().BeTrue();
        RotationFailures.IsTemporary(new IOException("disk")).Should().BeTrue();
        foreach (var code in new[] { 5, 6, 10, 13 })
        {
            RotationFailures.IsTemporary(new SqliteException("x", code)).Should().BeTrue($"SQLite result {code}");
            RotationFailures.IsTemporary(new InvalidOperationException("outer", new SqliteException("x", code))).Should().BeTrue();
        }
        // A constraint violation, a damaged file, an envelope that does not open.
        RotationFailures.IsTemporary(new SqliteException("x", 19)).Should().BeFalse();
        RotationFailures.IsTemporary(new SqliteException("x", 11)).Should().BeFalse();
        RotationFailures.IsTemporary(new System.Security.Cryptography.CryptographicException("bad")).Should().BeFalse();
    }

    private static async Task EverythingIsFreeAsync() => (await ExclusiveVault.EnterAsync(Short with { Wait = Soon })).Dispose();
}
