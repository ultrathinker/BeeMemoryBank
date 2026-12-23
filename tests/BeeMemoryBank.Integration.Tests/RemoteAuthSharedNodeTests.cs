using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using BeeMemoryBank.Api.Middleware;
using BeeMemoryBank.Core.Interfaces;
using BeeMemoryBank.Core.Models;
using BeeMemoryBank.Core.Services;
using BeeMemoryBank.Crypto;
using BeeMemoryBank.Sync;
using BeeMemoryBank.Sync.Metadata;
using BeeMemoryBank.Vault.SharedDoors;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;

namespace BeeMemoryBank.Integration.Tests;

/// <summary>
/// On a shared node, a superadmin copied from the accounts node has an empty <c>password_hash</c>
/// and authenticates through their replicated key slot (<see cref="UserService.AuthenticateAsync"/>).
/// <c>POST /api/auth/remote-token</c> must accept their valid password, reject wrong passwords and
/// accounts being removed with the same single Argon2id derivation as an unknown username, and keep
/// its rate limit.
/// </summary>
[Collection(HeavyOperationCollection.Name)]
public class RemoteAuthSharedNodeTests : IAsyncLifetime
{
    private sealed class RemoteTokenDerivationRecorder : IStartupFilter
    {
        public List<long> Counts { get; } = [];

        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
        {
            app.Use(async (ctx, nxt) =>
            {
                if (ctx.Request.Path.Equals("/api/auth/remote-token", StringComparison.OrdinalIgnoreCase))
                {
                    using var scoped = KeyDerivation.BeginScopedCountForTests();
                    await nxt();
                    Counts.Add(scoped.Count);
                }
                else
                {
                    await nxt();
                }
            });
            next(app);
        };
    }

    private sealed class RecordingFactory(RemoteTokenDerivationRecorder recorder) : BmbWebApplicationFactory
    {
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            base.ConfigureWebHost(builder);
            builder.ConfigureServices(s => s.AddSingleton<IStartupFilter>(recorder));
        }
    }

    private const string AlicePass = "AliceHome1";
    private const string SharedInstallerPass = "SharedInstaller1";

    private readonly RemoteTokenDerivationRecorder _recorder = new();
    private readonly BmbWebApplicationFactory _homeFactory = new();
    private readonly BmbWebApplicationFactory _sharedFactory;
    private HttpClient _homeClient = null!;
    private HttpClient _sharedClient = null!;

    public RemoteAuthSharedNodeTests()
    {
        _sharedFactory = new RecordingFactory(_recorder);
    }

    public async Task InitializeAsync()
    {
        _homeClient = _homeFactory.CreateClient();
        _sharedClient = _sharedFactory.CreateClient();

        await _homeFactory.InitializeNodeAsync("HomeNode", AlicePass);
        await _sharedFactory.InitializeNodeAsync("SharedNode", SharedInstallerPass);

        (await _homeClient.PostAsJsonAsync("/api/session/unlock", new { password = AlicePass })).EnsureSuccessStatusCode();
        (await _sharedClient.PostAsJsonAsync("/api/session/unlock", new { password = SharedInstallerPass })).EnsureSuccessStatusCode();

        using var homeS = _homeFactory.Services.CreateScope();
        using var sharedS = _sharedFactory.Services.CreateScope();
        var homeId = (await homeS.ServiceProvider.GetRequiredService<INodeIdentityRepository>().GetAsync())!;
        var sharedId = (await sharedS.ServiceProvider.GetRequiredService<INodeIdentityRepository>().GetAsync())!;

        var homeWl = homeS.ServiceProvider.GetRequiredService<IWhitelistRepository>();
        await homeWl.CreateAsync(new WhitelistEntry
        {
            NodeId = sharedId.NodeId,
            DisplayName = sharedId.DisplayName,
            Ed25519PublicKey = sharedId.Ed25519PublicKey,
            Status = WhitelistStatuses.Active,
            IsSuperadmin = true,
            Ownership = OwnershipKinds.Shared,
            CreatedAt = DateTime.UtcNow,
            UpdatedAt = DateTime.UtcNow,
        });
        await homeWl.RecordCapabilitiesAsync(sharedId.NodeId, MetadataCapabilities.Advertised, null, DateTime.UtcNow);

        var sharedWl = sharedS.ServiceProvider.GetRequiredService<IWhitelistRepository>();
        await sharedWl.CreateAsync(new WhitelistEntry
        {
            NodeId = homeId.NodeId,
            DisplayName = homeId.DisplayName,
            Ed25519PublicKey = homeId.Ed25519PublicKey,
            Status = WhitelistStatuses.Active,
            IsSuperadmin = true,
            Ownership = OwnershipKinds.Shared,
            CreatedAt = DateTime.UtcNow,
            UpdatedAt = DateTime.UtcNow,
        });
        await sharedWl.RecordCapabilitiesAsync(homeId.NodeId, MetadataCapabilities.Advertised, null, DateTime.UtcNow);

        await sharedS.ServiceProvider.GetRequiredService<ISharedDoorsStateRepository>()
            .SetSelfOwnershipAsync(OwnershipKinds.Shared, 0, homeId.NodeId);

        _homeFactory.Services.GetRequiredService<SuperadminDoorsPublisher>().DebounceDelay = TimeSpan.Zero;

        using var putReq = new HttpRequestMessage(HttpMethod.Put, "/api/accounts-home")
        {
            Content = JsonContent.Create(new { nodeId = homeId.NodeId })
        };
        putReq.Headers.Add("X-User-Role", UserRoles.Superadmin);
        putReq.Headers.Add("X-User-Id", "1");
        (await _homeClient.SendAsync(putReq)).EnsureSuccessStatusCode();
        await RelayDoorsAsync();

        UserService.BurnPasswordVerification("warmup");
        RateLimitMiddleware.ResetForTests();
        _recorder.Counts.Clear();
    }

    private async Task RelayDoorsAsync()
    {
        using var homeS = _homeFactory.Services.CreateScope();
        using var sharedS = _sharedFactory.Services.CreateScope();
        var homeLog = homeS.ServiceProvider.GetRequiredService<IEventLogRepository>();
        var sharedLog = sharedS.ServiceProvider.GetRequiredService<IEventLogRepository>();
        var applier = sharedS.ServiceProvider.GetRequiredService<EventApplier>();

        var events = (await homeLog.GetAllAfterSequenceAsync(0, 200))
            .Where(e => e.EventType is EventTypes.AccountsHomeSet or EventTypes.SuperadminDoorsSet or EventTypes.NodeState)
            .ToList();

        foreach (var evt in events)
        {
            if (await sharedLog.ExistsAsync(evt.EventId)) continue;
            await applier.ApplyAsync(evt);
        }

        await sharedS.ServiceProvider.GetRequiredService<ISharedDoorsApplier>().ApplyPendingAsync();
    }

    public Task DisposeAsync()
    {
        RateLimitMiddleware.ResetForTests();
        _homeClient.Dispose();
        _sharedClient.Dispose();
        _homeFactory.Dispose();
        _sharedFactory.Dispose();
        return Task.CompletedTask;
    }

    [Fact]
    public async Task ReplicatedSuperadmin_GetsRemoteToken_WithSingleKdfDerivation()
    {
        using var anonymous = _sharedFactory.Server.CreateClient();
        RateLimitMiddleware.ResetForTests();
        _recorder.Counts.Clear();

        var resp = await anonymous.PostAsJsonAsync("/api/auth/remote-token", new
        {
            username = "admin",
            password = AlicePass,
            label = "mirror"
        });

        resp.StatusCode.Should().Be(HttpStatusCode.OK, "a replicated superadmin's valid password opens their key slot");
        _recorder.Counts.Should().ContainSingle().Which.Should().Be(1);

        var body = await resp.Content.ReadFromJsonAsync<JsonElement>();
        var token = body.GetProperty("token").GetString()!;
        using var checkReq = new HttpRequestMessage(HttpMethod.Get, "/api/folders/accessible");
        checkReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        (await anonymous.SendAsync(checkReq)).StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task ReplicatedSuperadminWrongPassword_AndUnknownUser_BothRunExactlyOneKdfDerivation()
    {
        using var anonymous = _sharedFactory.Server.CreateClient();
        RateLimitMiddleware.ResetForTests();
        _recorder.Counts.Clear();

        var wrongPw = await anonymous.PostAsJsonAsync("/api/auth/remote-token", new
        {
            username = "admin",
            password = "WrongPassword123"
        });
        wrongPw.StatusCode.Should().Be(HttpStatusCode.Unauthorized);

        var unknown = await anonymous.PostAsJsonAsync("/api/auth/remote-token", new
        {
            username = "no_such_person",
            password = "WrongPassword123"
        });
        unknown.StatusCode.Should().Be(HttpStatusCode.Unauthorized);

        _recorder.Counts.Should().Equal([1L, 1L],
            "wrong password for a replicated superadmin and unknown username must do the same Argon2id work");
    }

    [Fact]
    public async Task RemoteToken_StillEnforcesRateLimit()
    {
        using var anonymous = _sharedFactory.Server.CreateClient();
        RateLimitMiddleware.ResetForTests();

        for (var i = 0; i < 5; i++)
        {
            var resp = await anonymous.PostAsJsonAsync("/api/auth/remote-token", new
            {
                username = "admin",
                password = "WrongPassword123"
            });
            resp.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        }

        var sixth = await anonymous.PostAsJsonAsync("/api/auth/remote-token", new
        {
            username = "admin",
            password = AlicePass
        });
        sixth.StatusCode.Should().Be(HttpStatusCode.TooManyRequests);
    }
}
