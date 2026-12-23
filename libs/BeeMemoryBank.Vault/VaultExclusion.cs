using BeeMemoryBank.Sync;
using Microsoft.Extensions.DependencyInjection;

namespace BeeMemoryBank.Vault.Metadata;

/// <summary>The <see cref="ExclusiveVault"/> options of a host that authors content: its authoring barrier and its sync loop.</summary>
public static class VaultExclusion
{
    public static ExclusiveVaultOptions Options(IServiceProvider services, TimeSpan? authoringWait = null)
    {
        var barrier = services.GetService<AuthoringBarrier>();
        return new ExclusiveVaultOptions
        {
            HoldAuthoring = barrier is null ? null : (wait, ct) => barrier.EnterExclusiveAsync(wait, ct),
            AuthoringWait = authoringWait ?? AuthoringBarrier.DefaultDrainTimeout,
            Scheduler = services.GetService<SyncScheduler>(),
        };
    }
}
