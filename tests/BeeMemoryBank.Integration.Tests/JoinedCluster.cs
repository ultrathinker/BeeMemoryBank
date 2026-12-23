using System.Net.Http.Json;
using System.Text.Json;
using BeeMemoryBank.Api.Services;
using BeeMemoryBank.Core.Interfaces;
using BeeMemoryBank.Core.Services;
using BeeMemoryBank.Sync;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;

namespace BeeMemoryBank.Integration.Tests;

/// <summary>
/// A host node on protocol 4 and nodes that join it by the setup page's join, each with its own sync scheduler paused: every
/// session of a test is one the test opens. A class that uses it is in <see cref="ProcessWideRateLimiterCollection"/>.
/// </summary>
internal sealed class JoinedCluster : IDisposable
{
    public const string MasterPassword = "joinedCluster123";
    private static readonly JsonSerializerOptions JsonOpts = new(JsonSerializerDefaults.Web);

    private readonly List<BmbWebApplicationFactory> _nodes = [];
    private readonly Dictionary<BmbWebApplicationFactory, HttpClient> _clients = [];
    private readonly Dictionary<BmbWebApplicationFactory, IDisposable> _pauses = [];

    public BmbWebApplicationFactory Host { get; private set; } = null!;

    public async Task StartAsync()
    {
        BeeMemoryBank.Api.Middleware.RateLimitMiddleware.ResetForTests();
        Host = new BmbWebApplicationFactory();
        _nodes.Add(Host);
        await Host.InitializeNodeAsync("Host", MasterPassword);
        _clients[Host] = Host.CreateClient();
        (await _clients[Host].PostAsJsonAsync("/api/session/unlock", new { Password = MasterPassword })).EnsureSuccessStatusCode();
        await StepANode.ActivateAsync(Host);
    }

    public void Dispose()
    {
        foreach (var pause in _pauses.Values) pause.Dispose();
        foreach (var client in _clients.Values) client.Dispose();
        foreach (var node in _nodes) node.Dispose();
    }

    public HttpClient ClientOf(BmbWebApplicationFactory node) => _clients[node];

    public async Task<BmbWebApplicationFactory> JoinAsync(string name)
    {
        BeeMemoryBank.Api.Middleware.RateLimitMiddleware.ResetForTests();
        var node = new BmbWebApplicationFactory();
        _nodes.Add(node);
        node.RouteOutboundHttpThrough(Host.Server.CreateHandler());
        var client = node.CreateClient();
        _clients[node] = client;
        using var resp = await client.PostAsJsonAsync("/api/init/join", new
        {
            adminUsername = "admin", passwordHint = "A test hint", displayName = name, remoteUrl = "http://host", password = MasterPassword,
        }, JsonOpts);
        var body = await resp.Content.ReadAsStringAsync();
        resp.IsSuccessStatusCode.Should().BeTrue($"join of {name} should succeed, got: {body}");
        // A joined node knows the host's address and would sync by itself.
        _pauses[node] = await node.Services.GetRequiredService<SyncScheduler>().PauseAsync();
        (await node.Services.GetRequiredService<SessionService>().UnlockAsync(MasterPassword)).Should().BeTrue();
        return node;
    }

    /// <summary>Lets a joined node's own loop run again: what an owner's button does is refused while the loop is held off.</summary>
    public void Resume(BmbWebApplicationFactory node) => _pauses[node].Dispose();

    /// <summary>The host serves a join snapshot for five minutes; this makes the next one show the host as it is now.</summary>
    public void NewSnapshot() => Host.Services.GetRequiredService<SnapshotJoinCache>().Invalidate();

    public static async Task<Guid> IdOfAsync(BmbWebApplicationFactory node)
    {
        using var scope = node.Services.CreateScope();
        return (await scope.ServiceProvider.GetRequiredService<INodeIdentityRepository>().GetAsync())!.NodeId;
    }

    /// <summary>One session opened by <paramref name="from"/>: it pulls a page from <paramref name="to"/> and pushes its own log.</summary>
    public async Task SyncAsync(BmbWebApplicationFactory from, BmbWebApplicationFactory to)
    {
        var toId = await IdOfAsync(to);
        using var scope = from.Services.CreateScope();
        var client = scope.ServiceProvider.GetRequiredService<SyncClient>();
        await client.SyncWithAsync(_clients[to], "", toId);
        if (client.LastPush is not { Skipped: 0 })
        {
            using var target = to.Services.CreateScope();
            var waiting = await SyncEventQuarantine.ListAllAsync(target.ServiceProvider.GetRequiredService<ISyncQuarantineRepository>());
            throw new InvalidOperationException("The push left events behind: "
                + string.Join("; ", waiting.Select(w => $"{w.EventType} {w.LastFailureKind} {w.LastError}")));
        }
    }

    public static async Task<T> AsSystemAsync<T>(BmbWebApplicationFactory node, Func<IServiceProvider, Task<T>> work)
    {
        using var scope = node.Services.CreateScope();
        return await scope.ServiceProvider.GetRequiredService<CallerScopeHolder>().RunAsSystemAsync(() => work(scope.ServiceProvider));
    }
}
