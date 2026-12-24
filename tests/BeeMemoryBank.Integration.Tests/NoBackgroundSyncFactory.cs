using BeeMemoryBank.Sync;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace BeeMemoryBank.Integration.Tests;

/// <summary>
/// A node whose background <see cref="SyncScheduler"/> loop does not run: a test that asks for a sync itself (check-now,
/// <c>CheckPeerNowAsync</c>) never races the poll. The scheduler can still be resolved. Pausing it is no substitute where check-now is
/// called: a paused scheduler answers it "busy" (docs/dev/TESTING.md).
/// </summary>
internal class NoBackgroundSyncFactory : BmbWebApplicationFactory
{
    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        base.ConfigureWebHost(builder);
        builder.ConfigureServices(DropSyncScheduler);
    }

    /// <summary>The same for a host that is made another way: in its <c>TestServices</c> or <c>ConfigureTestServices</c>.</summary>
    public static void DropSyncScheduler(IServiceCollection services)
    {
        for (var i = services.Count - 1; i >= 0; i--)
        {
            var d = services[i];
            if (d.ServiceType == typeof(IHostedService) &&
                (d.ImplementationType == typeof(SyncScheduler) || d.ImplementationFactory is Func<IServiceProvider, SyncScheduler>))
                services.RemoveAt(i);
        }
    }
}
