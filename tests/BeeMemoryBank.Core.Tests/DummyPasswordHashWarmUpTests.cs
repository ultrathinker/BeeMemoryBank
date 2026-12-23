using BeeMemoryBank.Core.Services;
using BeeMemoryBank.Crypto;

namespace BeeMemoryBank.Core.Tests;

[CollectionDefinition(nameof(DummyPasswordHashCollection), DisableParallelization = true)]
public sealed class DummyPasswordHashCollection { }

[Collection(nameof(DummyPasswordHashCollection))]
public sealed class DummyPasswordHashWarmUpTests : IDisposable
{
    public void Dispose() => UserService.ResetDummyPasswordHashForTests();

    [Fact]
    public async Task BurnPasswordVerification_WhileWarmUpIsHeld_DoesNotWaitAndCostsOneDerivation()
    {
        UserService.ResetDummyPasswordHashForTests();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        UserService.BeforeDummyHashForTests = () =>
        {
            entered.TrySetResult();
            release.Task.GetAwaiter().GetResult();
        };

        var warmUp = Task.Run(UserService.WarmUpDummyPasswordHash);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        UserService.IsDummyPasswordHashReady.Should().BeFalse("warm-up is still held before hashing");

        // Must complete without releasing warm-up (no lock held across Argon2id) and burn exactly one derivation.
        long coldDerivations = -1;
        var burn = Task.Run(() =>
        {
            using var count = KeyDerivation.BeginScopedCountForTests();
            UserService.BurnPasswordVerification("wrongPassword1");
            coldDerivations = count.Count;
        });

        var winner = await Task.WhenAny(burn, Task.Delay(TimeSpan.FromSeconds(5)));
        winner.Should().Be(burn, "BurnPasswordVerification must not wait on an in-flight warm-up");
        await burn;
        coldDerivations.Should().Be(1, "an unknown-user check during warm-up must cost exactly one Argon2id derivation");

        release.SetResult();
        await warmUp;
        UserService.IsDummyPasswordHashReady.Should().BeTrue();

        using var warmCount = KeyDerivation.BeginScopedCountForTests();
        UserService.BurnPasswordVerification("wrongPassword1");
        warmCount.Count.Should().Be(1, "after warm-up completes, checking a missing user must still cost one derivation");
    }

    [Fact]
    public void WarmUpDummyPasswordHash_WhenFaulted_DoesNotThrowOrPoisonRetry()
    {
        UserService.ResetDummyPasswordHashForTests();
        UserService.BeforeDummyHashForTests = () => throw new KdfBusyException();

        var first = () => UserService.WarmUpDummyPasswordHash();
        first.Should().NotThrow();
        UserService.IsDummyPasswordHashReady.Should().BeFalse("a failed warm-up must not poison later attempts");

        UserService.BeforeDummyHashForTests = null;
        UserService.WarmUpDummyPasswordHash();
        UserService.IsDummyPasswordHashReady.Should().BeTrue();
    }
}
