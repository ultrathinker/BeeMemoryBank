using System.Security.Cryptography;
using BeeMemoryBank.Core.Interfaces;
using BeeMemoryBank.Core.Services;
using BeeMemoryBank.Storage.Sqlite;
using BeeMemoryBank.TestSupport;

namespace BeeMemoryBank.Core.Tests;

/// <summary>An open session keeps the key it has, and a lock leaves nothing open behind a closed database.</summary>
public class SessionKeyRaceTests : TestFixture
{
    private const string Password = "correctPassword";

    public override async Task InitializeAsync()
    {
        await base.InitializeAsync();
        await InitService.InitializeAsync("admin", "TestNode", Password);
    }

    [Fact]
    public async Task UnlockingAnOpenVault_LeavesTheInstalledKey()
    {
        await Session.UnlockAsync(Password);
        var rotated = RandomNumberGenerator.GetBytes(32);
        Session.SwapMasterDek((byte[])rotated.Clone());   // a key rotation commits and swaps

        (await Session.UnlockAsync(Password)).Should().BeTrue("the password still proves itself");

        Session.GetMasterDek().Should().Equal(rotated);
    }

    [Fact]
    public async Task UnlockingAnOpenVaultWithADek_LeavesTheInstalledKey()
    {
        await Session.UnlockAsync(Password);
        var stale = Session.GetMasterDek();
        var rotated = RandomNumberGenerator.GetBytes(32);
        Session.SwapMasterDek((byte[])rotated.Clone());

        Session.UnlockWithDek(stale);

        Session.GetMasterDek().Should().Equal(rotated);
    }

    [Fact]
    public void ADekOfferedWhileTheSealedDatabaseIsClosed_DoesNotOpenTheSession()
    {
        var session = new SessionService(new KeySlotRepository(Factory), gate: new FakeGate(VaultState.Closed));

        session.UnlockWithDek(RandomNumberGenerator.GetBytes(32));

        session.IsUnlocked.Should().BeFalse();
    }

    [Fact]
    public void ADekOfferedWhileALockIsClosingTheDatabase_DoesNotReopenTheSession()
    {
        var gate = new ClosingGate();
        var session = new SessionService(new KeySlotRepository(Factory), gate: gate);
        session.UnlockWithDek(RandomNumberGenerator.GetBytes(32));
        session.IsUnlocked.Should().BeTrue();
        // An agent's request that had read its database already offers its key between the lock's two steps.
        gate.OnClose = () => session.UnlockWithDek(RandomNumberGenerator.GetBytes(32));

        session.Lock();

        session.IsUnlocked.Should().BeFalse("the database is closed, so no key may stay in memory");
    }

    /// <summary>A rotation commits while a lock is waiting for its connection to close.</summary>
    [Fact]
    public void AKeySwappedInWhileALockIsClosingTheDatabase_IsNotKept()
    {
        var gate = new ClosingGate();
        var session = new SessionService(new KeySlotRepository(Factory), gate: gate);
        session.UnlockWithDek(RandomNumberGenerator.GetBytes(32));
        var rotated = RandomNumberGenerator.GetBytes(32);
        gate.OnClose = () => session.SwapMasterDek(rotated);

        session.Lock();

        session.IsUnlocked.Should().BeFalse();
        rotated.Should().OnlyContain(b => b == 0, "the buffer that was handed over is wiped");
    }

    [Fact]
    public async Task AKeySwappedInAfterALock_DoesNotOpenTheSession()
    {
        await Session.UnlockAsync(Password);
        Session.Lock();

        Session.SwapMasterDek(RandomNumberGenerator.GetBytes(32));

        Session.IsUnlocked.Should().BeFalse();
    }

    [Fact]
    public async Task AnUnlockThatOutlastsTheWaitOfALock_InstallsNothing()
    {
        var derived = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Session.LockWaitsForUnlock = TimeSpan.FromMilliseconds(100);
        Session.AfterDeriveForTests = async () => { derived.TrySetResult(); await release.Task; };
        var unlock = Task.Run(() => Session.UnlockAsync(Password));
        await derived.Task;

        Session.Lock();
        release.SetResult();

        (await unlock).Should().BeFalse("it was locked while it ran");
        Session.IsUnlocked.Should().BeFalse();
    }

    /// <summary>
    /// A lock that gave up waiting for a slow unlock goes on; the next unlock in the queue then starts while that lock is still clearing and closing.
    /// </summary>
    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task AQueuedUnlockThatRunsWhileALockIsStillUnderWay_InstallsNothing(bool sealedDatabase, bool withADek)
    {
        var (session, dek) = await ALockedSessionAsync(sealedDatabase);
        using var queued = new QueuedUnlockDuringALock(session);
        var second = queued.Start(() => withADek ? session.TryUnlockWithDekAsync(dek, door: null) : session.UnlockAsync(Password));
        queued.LetTheQueuedOneRun();

        (await second.WaitAsync(Patience)).Should().BeFalse("a lock is under way");
        await queued.FinishTheLockAsync();

        session.IsUnlocked.Should().BeFalse();
    }

    [Fact]
    public async Task AnUnlockThatReadTheDatabaseBeforeALockClosedIt_InstallsNothingOverTheClosedDatabase()
    {
        var (session, _) = await ALockedSessionAsync(sealedDatabase: true);
        using var queued = new QueuedUnlockDuringALock(session);
        var second = queued.Start(() => session.UnlockAsync(Password));
        await queued.TheQueuedOneHasReadTheDatabaseAsync();
        await queued.FinishTheLockAsync();
        queued.LetTheQueuedOneRun();

        // The password was right: it is told to try again, not that the password was wrong.
        await ((Func<Task>)(() => second.WaitAsync(Patience))).Should().ThrowAsync<VaultBusyException>("the database was closed under it");
        session.IsUnlocked.Should().BeFalse();
    }

    /// <summary>"Opening" is good enough only for the unlock that opens: anybody else would install over a database that may close again.</summary>
    [Fact]
    public async Task AnUnlockWhileSomebodyElseIsOpeningTheDatabase_IsRefusedAsBusy()
    {
        var session = new SessionService(new KeySlotRepository(Factory), gate: new ClosingGate { State = VaultState.Opening });

        var unlock = () => session.UnlockAsync(Password);

        await unlock.Should().ThrowAsync<VaultBusyException>();
        session.IsUnlocked.Should().BeFalse();
    }

    /// <summary>The database closes between two looks of an unlock at it: what the unlock answers and what the session holds still agree.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ADatabaseThatClosesWhileAKeyIsBeingInstalled_LeavesTheAnswerAndTheSessionAgreeing(bool withADek)
    {
        var (_, dek) = await ALockedSessionAsync(sealedDatabase: false);
        var gate = new FlippingGate();
        var session = new SessionService(new KeySlotRepository(Factory), gate: gate);
        if (withADek) gate.CloseAfterOneMoreLook();
        else session.AfterDeriveForTests = () => { gate.CloseAfterOneMoreLook(); return Task.CompletedTask; };

        var answer = withADek ? await session.TryUnlockWithDekAsync(dek, door: null) : await session.UnlockAsync(Password);

        answer.Should().Be(session.IsUnlocked);
    }

    /// <summary>A sealed gate that is open, says so once more when told to, and is closed at every look after that.</summary>
    private sealed class FlippingGate : IVaultGate
    {
        private int _looksLeft = int.MaxValue;
        public void CloseAfterOneMoreLook() => _looksLeft = 1;
        public VaultState State => _looksLeft-- > 0 ? VaultState.Open : VaultState.Closed;
        public bool IsSealed => true;
        public bool IsUsable => true;
        public bool IsHeld => false;
        public event Action<VaultState>? StateChanged { add { } remove { } }
        public Task<VaultOpenResult> OpenAsync(byte[] masterDek, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<IAsyncDisposable> OpenTemporarilyAsync(byte[] masterDek, CancellationToken ct = default) => throw new NotSupportedException();
        public Task CompleteOpenAsync(CancellationToken ct = default) => throw new NotSupportedException();
        public Task<IAsyncDisposable> HoldClosedAsync(string reason, CancellationToken ct = default) => throw new NotSupportedException();
        public Task WaitUsableAsync(CancellationToken ct) => Task.CompletedTask;
        public Task CloseAsync(string reason, CancellationToken ct = default) => Task.CompletedTask;
    }

    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(30);

    /// <summary>A locked session over the test's database, and the key that opens it. A sealed one has a gate that is open until a lock closes it.</summary>
    private async Task<(SessionService Session, byte[] Dek)> ALockedSessionAsync(bool sealedDatabase)
    {
        (await Session.UnlockAsync(Password)).Should().BeTrue();
        var dek = Session.GetMasterDek();
        Session.Lock();
        return (new SessionService(new KeySlotRepository(Factory), gate: sealedDatabase ? new ClosingGate() : null), dek);
    }

    /// <summary>
    /// A first unlock that outlasts the wait of a lock, a lock held inside its <c>Locked</c> handler, and a second unlock behind the first.
    /// </summary>
    private sealed class QueuedUnlockDuringALock : IDisposable
    {
        private readonly TaskCompletionSource _firstDerived = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _releaseFirst = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _secondDerived = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _releaseSecond = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly ManualResetEventSlim _lockEntered = new();
        private readonly ManualResetEventSlim _releaseLock = new();
        private readonly SessionService _session;
        private Task<bool>? _first;
        private Task? _lock;
        private int _derivations;

        public QueuedUnlockDuringALock(SessionService session) => _session = session;

        public Task<bool> Start(Func<Task<bool>> second)
        {
            _session.LockWaitsForUnlock = TimeSpan.FromMilliseconds(100);
            _session.AfterDeriveForTests = async () =>
            {
                if (Interlocked.Increment(ref _derivations) == 1)
                {
                    _firstDerived.TrySetResult();
                    await _releaseFirst.Task;
                }
                else
                {
                    _secondDerived.TrySetResult();
                    await _releaseSecond.Task;
                }
            };
            _session.Locked += () =>
            {
                _lockEntered.Set();
                _releaseLock.Wait(Patience);
            };
            _first = Task.Run(() => _session.UnlockAsync(Password));
            _firstDerived.Task.Wait(Patience).Should().BeTrue();
            var queued = Task.Run(second);
            _lock = Task.Run(_session.Lock);
            _lockEntered.Wait(Patience).Should().BeTrue();
            _releaseFirst.SetResult();
            _first.Wait(Patience).Should().BeTrue();
            _first.Result.Should().BeFalse("it was locked while it ran");
            return queued;
        }

        public Task TheQueuedOneHasReadTheDatabaseAsync() => _secondDerived.Task.WaitAsync(Patience);

        public void LetTheQueuedOneRun() => _releaseSecond.TrySetResult();

        public async Task FinishTheLockAsync()
        {
            _releaseLock.Set();
            await _lock!.WaitAsync(Patience);
        }

        public void Dispose()
        {
            _releaseFirst.TrySetResult();
            _releaseSecond.TrySetResult();
            _releaseLock.Set();
        }
    }

    private sealed class ClosingGate : IVaultGate
    {
        public Action? OnClose;
        public VaultState State { get; set; } = VaultState.Open;
        public bool IsSealed => true;
        public bool IsUsable => State == VaultState.Open;
        public bool IsHeld => false;
        public event Action<VaultState>? StateChanged { add { } remove { } }
        public Task<VaultOpenResult> OpenAsync(byte[] masterDek, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<IAsyncDisposable> OpenTemporarilyAsync(byte[] masterDek, CancellationToken ct = default) => throw new NotSupportedException();
        public Task CompleteOpenAsync(CancellationToken ct = default) => throw new NotSupportedException();
        public Task<IAsyncDisposable> HoldClosedAsync(string reason, CancellationToken ct = default) => throw new NotSupportedException();
        public Task WaitUsableAsync(CancellationToken ct) => Task.CompletedTask;

        public Task CloseAsync(string reason, CancellationToken ct = default)
        {
            // The database is still usable while the close is under way (it drains its connections first).
            OnClose?.Invoke();
            State = VaultState.Closed;
            return Task.CompletedTask;
        }
    }
}
