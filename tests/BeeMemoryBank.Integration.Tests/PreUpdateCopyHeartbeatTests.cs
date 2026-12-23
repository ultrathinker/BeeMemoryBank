using BeeMemoryBank.Hosting;
using BeeMemoryBank.Vault.Upgrade;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace BeeMemoryBank.Integration.Tests;

/// <summary>The tests that set <c>BMB_READY_FILE</c>, which every host started in this process reads: they run on their own.</summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class ReadyFileVariableCollection
{
    public const string Name = "ready file variable";
}

/// <summary>
/// A node started by a parent process (the desktop app) is waited for while it copies its database before an update, however long that takes.
/// </summary>
[Collection(ReadyFileVariableCollection.Name)]
public sealed class PreUpdateCopyHeartbeatTests
{
    [Fact]
    public async Task While_the_database_is_copied_the_parent_keeps_being_told_that_the_node_is_starting()
    {
        var dir = await PreUpdateCopyTests.ANodeOfTheVersionBeforeAsync();
        var ready = Path.Combine(dir + "_ready", "api.ready");
        var renewed = false;
        var readyDuringTheCopy = true;
        var copier = new PreUpdateCopy
        {
            // The start is held here: only the thread of the heartbeat can renew the sign meanwhile.
            TestOnly_AfterDatabaseCopied = () =>
            {
                var sign = StartupHeartbeat.PathOf(ready);
                var before = File.GetLastWriteTimeUtc(sign);
                renewed = File.Exists(sign)
                    && SpinWait.SpinUntil(() => File.GetLastWriteTimeUtc(sign) > before, StartupHeartbeat.Period * 5);
                readyDuringTheCopy = File.Exists(ready);
            },
        };

        var previous = Environment.GetEnvironmentVariable("BMB_READY_FILE");
        try
        {
            Environment.SetEnvironmentVariable("BMB_READY_FILE", ready);
            PreUpdateCopyTests.Start(dir, services =>
            {
                PreUpdateCopyTests.NewerRelease(PreUpdateCopyTests.NextTable())(services);
                services.Replace(ServiceDescriptor.Singleton(copier));
            });

            renewed.Should().BeTrue("the sign is written again while the copy is being made");
            readyDuringTheCopy.Should().BeFalse("the node is not ready until it has migrated");
            File.Exists(ready).Should().BeTrue();
            File.Exists(StartupHeartbeat.PathOf(ready)).Should().BeFalse("the sign ends when the node is ready");
        }
        finally
        {
            Environment.SetEnvironmentVariable("BMB_READY_FILE", previous);
            PreUpdateCopyTests.CleanUp(dir);
        }
    }
}
