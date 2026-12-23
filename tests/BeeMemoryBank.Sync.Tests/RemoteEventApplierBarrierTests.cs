using BeeMemoryBank.Core.Interfaces;
using BeeMemoryBank.Core.Models;
using BeeMemoryBank.Core.Services;
using BeeMemoryBank.Storage.Sqlite;
using BeeMemoryBank.Vault.Metadata;
using Microsoft.Extensions.DependencyInjection;

namespace BeeMemoryBank.Sync.Tests;

/// <summary>
/// RemoteEventApplier seals mirrored article bodies with the master DEK, so it must enter
/// AuthoringBarrier (shared) before ArticleWriteLock — never writing a body under a retired key
/// while a DEK rotation holds the exclusive barrier.
/// </summary>
public sealed class RemoteEventApplierBarrierTests : SyncTestFixture
{
    private AuthoringBarrier _barrier = null!;
    private RemoteEventApplier _applier = null!;
    private RemoteSubscription _sub = null!;

    public override async Task InitializeAsync()
    {
        await base.InitializeAsync();
        await InitService.InitializeAsync("admin", "MirrorNode", Password);
        await Session.UnlockAsync(Password);

        _barrier = new AuthoringBarrier();
        var services = new ServiceCollection();
        services.AddSingleton<IDbConnectionFactory>(Factory);
        services.AddScoped<IFolderRepository>(_ => FolderRepo);
        services.AddScoped<IArticleRepository>(_ => ArticleRepo);
        services.AddScoped<IArticleBodyRepository>(_ => BodyRepo);
        services.AddScoped<INodeIdentityRepository>(_ => NodeRepo);
        services.AddScoped<ILamportClock>(_ => Clock);
        services.AddSingleton(Session);
        services.AddScoped<CallerScopeHolder>(_ => new CallerScopeHolder());
        services.AddSingleton(_barrier);
        services.AddScoped<RemoteEventApplier>();

        var sp = services.BuildServiceProvider();
        _applier = sp.GetRequiredService<RemoteEventApplier>();
        _sub = new RemoteSubscription
        {
            Id = Guid.NewGuid(),
            MountPath = "/Mirror",
        };
    }

    [Fact]
    public async Task ApplySnapshotAsync_WaitsForExclusiveAuthoringBarrier_BeforeWritingMirroredBody()
    {
        var snap = new RemoteSnapshot(
            RootPath: "/Shared",
            Folders: [],
            Articles:
            [
                new RemoteSnapshotArticle(
                    Guid.NewGuid(), "Mirrored Note", "/Shared", "mirrored body text",
                    LamportTs: 1, DateTime.UtcNow, DateTime.UtcNow, "owner")
            ],
            Cursor: 1);

        var exclusive = await _barrier.EnterExclusiveAsync(TimeSpan.FromSeconds(5));
        Task applyTask;
        try
        {
            applyTask = _applier.ApplySnapshotAsync(_sub, snap);
            await Task.Delay(150);

            applyTask.IsCompleted.Should().BeFalse(
                "mirror writes seal article bodies with the master DEK and must wait for an active exclusive authoring barrier");
        }
        finally
        {
            exclusive.Dispose();
        }

        await applyTask.WaitAsync(TimeSpan.FromSeconds(5));
        (await ArticleRepo.ListAsync()).Should().ContainSingle(a => a.Title == "Mirrored Note");
    }
}
