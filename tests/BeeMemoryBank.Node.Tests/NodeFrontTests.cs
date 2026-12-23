using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Xunit;
using FluentAssertions;
using BeeMemoryBank.Hosting;
using BeeMemoryBank.Node;

namespace BeeMemoryBank.Node.Tests;

public class NodeFrontTests : IAsyncDisposable
{
    private readonly List<WebApplication> _startedApps = new();

    public async ValueTask DisposeAsync()
    {
        foreach (var app in _startedApps)
        {
            try
            {
                await app.StopAsync();
                await app.DisposeAsync();
            }
            catch
            {
                // Suppress shutdown errors in tests
            }
        }
    }

    private async Task<WebApplication> StartStubServerAsync(Action<WebApplication> configure)
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.ConfigureKestrel(options =>
        {
            options.Listen(IPAddress.Loopback, 0);
            // Real Api/Web already raise this to 500 MB themselves (see their Program.cs) -
            // mirror that here so the large-body test proves the front's own override,
            // not an incidental default-limit rejection at the stub destination.
            options.Limits.MaxRequestBodySize = 500L * 1024 * 1024;
        });
        var app = builder.Build();
        configure(app);
        await app.StartAsync();
        _startedApps.Add(app);
        return app;
    }

    private async Task<(WebApplication ProxyApp, string ProxyUrl)> StartProxyServerAsync(
        string apiUrl, 
        string webUrl, 
        IReadOnlyDictionary<string, ReadyFileInfo> children)
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.ConfigureKestrel(options => options.Listen(IPAddress.Loopback, 0));

        // Inject test middleware to mock remote IP address based on header
        builder.Services.AddSingleton<IStartupFilter>(new TestStartupFilter());

        var front = new NodeFront(apiUrl, webUrl, children);
        front.RegisterServices(builder.Services);

        var app = builder.Build();
        front.MapEndpoints(app);

        await app.StartAsync();
        _startedApps.Add(app);

        return (app, app.Urls.First());
    }

    private class TestStartupFilter : IStartupFilter
    {
        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next)
        {
            return builder =>
            {
                builder.Use(async (context, nextMiddleware) =>
                {
                    if (context.Request.Headers.TryGetValue("X-Test-Remote-IP", out var ipStr))
                    {
                        context.Connection.RemoteIpAddress = IPAddress.Parse(ipStr.ToString());
                    }
                    await nextMiddleware();
                });
                next(builder);
            };
        }
    }

    [Fact]
    public async Task RoutesRequestsToCorrectDestinations_BasedOnPathsAndMethods()
    {
        // Arrange stubs
        var apiStub = await StartStubServerAsync(app =>
        {
            app.MapGet("/mcp", (HttpContext ctx) => 
                Results.Ok(new { server = "api", route = "mcp", forwardedFor = ctx.Request.Headers["X-Forwarded-For"].ToString() }));
            
            app.MapGet("/mcp/nested/path", (HttpContext ctx) => 
                Results.Ok(new { server = "api", route = "mcp-nested" }));
            
            app.MapGet("/api/sync/all", (HttpContext ctx) => 
                Results.Ok(new { server = "api", route = "sync" }));
            
            app.MapPost("/api/join", (HttpContext ctx) => 
                Results.Ok(new { server = "api", route = "join" }));
            
            app.MapGet("/health", (HttpContext ctx) => 
                Results.Ok(new { server = "api", route = "health" }));

            // Fallback so "the front sent this to the API" is observable for paths this stub does
            // not model — the front routes by which process OWNS a prefix, not by which handlers
            // happen to exist behind it.
            app.MapFallback((HttpContext ctx) =>
                Results.Ok(new { server = "api", path = ctx.Request.Path.Value }));
        });

        var webStub = await StartStubServerAsync(app =>
        {
            // Web serves everything else
            app.MapFallback((HttpContext ctx) => 
                Results.Ok(new { server = "web", path = ctx.Request.Path.Value }));
        });

        var dummyChildren = new Dictionary<string, ReadyFileInfo>
        {
            { "Api", new ReadyFileInfo(111, apiStub.Urls.ToList(), "BeeMemoryBank.Api", "1.0.0", DateTime.UtcNow) },
            { "Web", new ReadyFileInfo(222, webStub.Urls.ToList(), "BeeMemoryBank.Web", "1.0.0", DateTime.UtcNow) }
        };

        var (_, proxyUrl) = await StartProxyServerAsync(apiStub.Urls.First(), webStub.Urls.First(), dummyChildren);
        using var client = new HttpClient();

        // Act & Assert
        // 1. /mcp -> Api
        var mcpRes = await client.GetFromJsonAsync<DummyResponse>($"{proxyUrl}/mcp");
        mcpRes.Should().NotBeNull();
        mcpRes!.Server.Should().Be("api");
        mcpRes.Route.Should().Be("mcp");
        mcpRes.ForwardedFor.Should().NotBeNullOrEmpty(); // Verify forwarded headers are sent

        // 2. /mcp/nested/path -> Api
        var mcpNestedRes = await client.GetFromJsonAsync<DummyResponse>($"{proxyUrl}/mcp/nested/path");
        mcpNestedRes!.Server.Should().Be("api");

        // 3. /api/sync/all -> Api
        var syncRes = await client.GetFromJsonAsync<DummyResponse>($"{proxyUrl}/api/sync/all");
        syncRes!.Server.Should().Be("api");

        // 4. POST /api/join -> Api
        var joinPostRes = await client.PostAsync($"{proxyUrl}/api/join", new StringContent(""));
        joinPostRes.StatusCode.Should().Be(HttpStatusCode.OK);
        var joinPostObj = await joinPostRes.Content.ReadFromJsonAsync<DummyResponse>();
        joinPostObj!.Server.Should().Be("api");

        // 5. /health -> Api
        var healthRes = await client.GetFromJsonAsync<DummyResponse>($"{proxyUrl}/health");
        healthRes!.Server.Should().Be("api");

        // 6. GET /api/join -> Api. The front routes by ownership: the API process owns /api, so a
        // wrong method on a real path is the API's answer to give (405 in the real server), not a
        // silent hand-off to the web catch-all that renders a 404 page instead. The stub answers
        // through its fallback, which is enough to show where the request went.
        var joinGetRes = await client.GetFromJsonAsync<DummyResponse>($"{proxyUrl}/api/join");
        joinGetRes!.Server.Should().Be("api",
            "the API owns this path and answers for the method itself");

        // 7. GET /api/users -> Api, even though it is not in PublicSurface. Routing and
        // authorisation are separate questions and this test pins the separation: the front
        // decides WHICH PROCESS serves a path, and PublicSurfaceMiddleware inside the API decides
        // whether a caller without the internal key may have it (404 if not). Deriving the routing
        // table from PublicSurface conflated the two, and the moment PublicSurface got more precise
        // about /api/sync/**, the front stopped routing the sync admin endpoints anywhere at all.
        var usersRes = await client.GetFromJsonAsync<DummyResponse>($"{proxyUrl}/api/users");
        usersRes!.Server.Should().Be("api");
        usersRes.Path.Should().Be("/api/users");

        // 8. Other web path -> Web
        var homeRes = await client.GetFromJsonAsync<DummyResponse>($"{proxyUrl}/some-web-page");
        homeRes!.Server.Should().Be("web");
    }

    /// <summary>
    /// The front must not forward a client's own copy of the node's trust headers. X-Internal-Key
    /// is what makes a caller "the node itself" to the Api, and X-User-Id / X-User-Role /
    /// X-User-DisplayName are honoured only from a caller that presented it — so if the front
    /// relays an attacker's versions, the only thing standing between the internet and a
    /// self-declared superadmin is that the Api rejects the key. Checked on both clusters, and on
    /// a request that also carries an ordinary header, to prove the transform removes these
    /// specifically rather than filtering headers wholesale.
    /// </summary>
    [Fact]
    public async Task InboundIdentityHeaders_AreStrippedBeforeForwarding()
    {
        static IResult EchoHeaders(HttpContext ctx, string server) => Results.Ok(new
        {
            server,
            seen = NodeFront.StrippedInboundIdentityHeaders
                .Where(h => ctx.Request.Headers.ContainsKey(h))
                .ToArray(),
            passenger = ctx.Request.Headers["X-Passenger"].ToString(),
        });

        var apiStub = await StartStubServerAsync(app =>
            app.MapGet("/api/sync/all", (HttpContext ctx) => EchoHeaders(ctx, "api")));

        var webStub = await StartStubServerAsync(app =>
            app.MapFallback((HttpContext ctx) => EchoHeaders(ctx, "web")));

        var dummyChildren = new Dictionary<string, ReadyFileInfo>
        {
            { "Api", new ReadyFileInfo(111, apiStub.Urls.ToList(), "BeeMemoryBank.Api", "1.0.0", DateTime.UtcNow) },
            { "Web", new ReadyFileInfo(222, webStub.Urls.ToList(), "BeeMemoryBank.Web", "1.0.0", DateTime.UtcNow) }
        };

        var (_, proxyUrl) = await StartProxyServerAsync(apiStub.Urls.First(), webStub.Urls.First(), dummyChildren);
        using var client = new HttpClient();

        // "/api/sync/all" reaches the Api cluster, "/some-web-page" the Web catch-all.
        foreach (var (path, expectedServer) in new[] { ("/api/sync/all", "api"), ("/some-web-page", "web") })
        {
            var request = new HttpRequestMessage(HttpMethod.Get, $"{proxyUrl}{path}");
            request.Headers.Add("X-Internal-Key", "stolen-or-guessed");
            request.Headers.Add("X-User-Id", "1");
            request.Headers.Add("X-User-Role", "superadmin");
            request.Headers.Add("X-User-DisplayName", "Not Really An Admin");
            request.Headers.Add("X-Passenger", "keep-me");

            var response = await client.SendAsync(request);
            response.StatusCode.Should().Be(HttpStatusCode.OK);

            var echo = await response.Content.ReadFromJsonAsync<HeaderEchoResponse>();
            echo.Should().NotBeNull();
            echo!.Server.Should().Be(expectedServer);
            echo.Seen.Should().BeEmpty(
                $"the front must forward none of its own trust headers on the {expectedServer} route");
            echo.Passenger.Should().Be("keep-me",
                "only the identity headers are removed — other headers still travel");
        }
    }

    [Fact]
    public async Task NodeUpdateRoute_KeepsInboundIdentityHeaders()
    {
        // The one documented exception to the strip above, and it needs its own test because the
        // stripping test only exercises /api/** and the web catch-all -- which is exactly why the
        // regression that broke the desktop tray's update check went unnoticed: the front removed
        // the tray's X-Internal-Key, the API then saw an anonymous caller, and PublicSurface
        // answered 404 for a route it does not publish. The tray reads that key from the file next
        // to the database, so on this loopback-only route it is a credential, not a claim to be
        // discarded. See NodeFront.NodeUpdateRouteId.
        static IResult EchoHeaders(HttpContext ctx, string server) => Results.Ok(new
        {
            server,
            seen = NodeFront.StrippedInboundIdentityHeaders
                .Where(h => ctx.Request.Headers.ContainsKey(h))
                .ToArray(),
            passenger = ctx.Request.Headers["X-Passenger"].ToString(),
        });

        var apiStub = await StartStubServerAsync(app =>
            app.MapGet("/node/update/status", (HttpContext ctx) => EchoHeaders(ctx, "api")));

        var webStub = await StartStubServerAsync(app =>
            app.MapFallback((HttpContext ctx) => EchoHeaders(ctx, "web")));

        var dummyChildren = new Dictionary<string, ReadyFileInfo>
        {
            { "Api", new ReadyFileInfo(111, apiStub.Urls.ToList(), "BeeMemoryBank.Api", "1.0.0", DateTime.UtcNow) },
            { "Web", new ReadyFileInfo(222, webStub.Urls.ToList(), "BeeMemoryBank.Web", "1.0.0", DateTime.UtcNow) }
        };

        var (_, proxyUrl) = await StartProxyServerAsync(apiStub.Urls.First(), webStub.Urls.First(), dummyChildren);
        using var client = new HttpClient();

        var request = new HttpRequestMessage(HttpMethod.Get, $"{proxyUrl}/node/update/status");
        request.Headers.Add("X-Internal-Key", "the-tray-read-this-from-the-key-file");
        request.Headers.Add("X-User-Role", "superadmin");
        request.Headers.Add("X-Passenger", "keep-me");

        var response = await client.SendAsync(request);
        response.StatusCode.Should().Be(HttpStatusCode.OK,
            "the request comes from loopback, which is the only place this route accepts");

        var echo = await response.Content.ReadFromJsonAsync<HeaderEchoResponse>();
        echo.Should().NotBeNull();
        echo!.Server.Should().Be("api", "/node/update/** is routed to the Api cluster, not the web catch-all");
        echo.Seen.Should().BeEquivalentTo(["X-Internal-Key", "X-User-Role"],
            "this route forwards the tray's own credentials instead of stripping them");
    }

    [Fact]
    public async Task NodeEndpoints_AreGuardedByLoopbackClientCheck()
    {
        // Arrange
        var dummyChildren = new Dictionary<string, ReadyFileInfo>
        {
            { "Api", new ReadyFileInfo(111, new[] { "http://localhost:5001" }, "BeeMemoryBank.Api", "1.0.0", DateTime.UtcNow) },
            { "Web", new ReadyFileInfo(222, new[] { "http://localhost:5002" }, "BeeMemoryBank.Web", "1.0.0", DateTime.UtcNow) }
        };

        var (_, proxyUrl) = await StartProxyServerAsync("http://localhost:5001", "http://localhost:5002", dummyChildren);
        using var client = new HttpClient();

        // 1. Loopback request (simulate 127.0.0.1 via header)
        var reqLoopback = new HttpRequestMessage(HttpMethod.Get, $"{proxyUrl}/node/status");
        reqLoopback.Headers.Add("X-Test-Remote-IP", "127.0.0.1");
        var resLoopback = await client.SendAsync(reqLoopback);
        resLoopback.StatusCode.Should().Be(HttpStatusCode.OK);

        var statusJson = await resLoopback.Content.ReadAsStringAsync();
        statusJson.Should().Contain("version");
        statusJson.Should().Contain("children");

        // 2. Non-loopback request (simulate 8.8.8.8 via header)
        var reqNonLoopback = new HttpRequestMessage(HttpMethod.Get, $"{proxyUrl}/node/status");
        reqNonLoopback.Headers.Add("X-Test-Remote-IP", "8.8.8.8");
        var resNonLoopback = await client.SendAsync(reqNonLoopback);
        resNonLoopback.StatusCode.Should().Be(HttpStatusCode.Forbidden);

        // 3. POST /node/lock -> 501 while the front has no internal key to lock with (wired: NodeLockControlTests)
        var reqLock = new HttpRequestMessage(HttpMethod.Post, $"{proxyUrl}/node/lock");
        reqLock.Headers.Add("X-Test-Remote-IP", "127.0.0.1");
        var resLock = await client.SendAsync(reqLock);
        resLock.StatusCode.Should().Be(HttpStatusCode.NotImplemented);

        // 4. POST /node/sync-now -> 501
        var reqSync = new HttpRequestMessage(HttpMethod.Post, $"{proxyUrl}/node/sync-now");
        reqSync.Headers.Add("X-Test-Remote-IP", "127.0.0.1");
        var resSync = await client.SendAsync(reqSync);
        resSync.StatusCode.Should().Be(HttpStatusCode.NotImplemented);
    }

    [Theory]
    [InlineData("X-Forwarded-For", "203.0.113.9")]
    [InlineData("X-Forwarded-Host", "bee.example.com")]
    [InlineData("X-Forwarded-Proto", "https")]
    [InlineData("Forwarded", "for=203.0.113.9;proto=https")]
    [InlineData("X-Real-IP", "203.0.113.9")]
    public async Task NodeEndpoints_AnswerA404_WhenAProxyOnThisMachineRelayedTheRequest(string header, string value)
    {
        // A reverse proxy on this machine makes every internet visitor arrive from 127.0.0.1, so "the caller is on this machine" cannot be
        // judged by the address alone. A request that carries a forwarding header was relayed and gets the answer of a route that does not
        // exist (404, not 403), on the group (/node/status, /node/sync-now, /node/lan) and on the /node/update/* passthrough.
        var apiStub = await StartStubServerAsync(app =>
            app.MapGet("/node/update/status", () => Results.Ok(new { server = "api" })));
        var dummyChildren = new Dictionary<string, ReadyFileInfo>
        {
            { "Api", new ReadyFileInfo(111, apiStub.Urls.ToList(), "BeeMemoryBank.Api", "1.0.0", DateTime.UtcNow) },
            { "Web", new ReadyFileInfo(222, new[] { "http://localhost:5002" }, "BeeMemoryBank.Web", "1.0.0", DateTime.UtcNow) }
        };
        var (_, proxyUrl) = await StartProxyServerAsync(apiStub.Urls.First(), "http://localhost:5002", dummyChildren);
        using var client = new HttpClient();

        async Task<HttpStatusCode> Call(HttpMethod method, string path, string? relayHeader)
        {
            using var req = new HttpRequestMessage(method, $"{proxyUrl}{path}");
            req.Headers.Add("X-Test-Remote-IP", "127.0.0.1");
            if (relayHeader != null) req.Headers.Add(relayHeader, value);
            return (await client.SendAsync(req)).StatusCode;
        }

        // Without the header the same calls keep working from loopback, exactly as before.
        (await Call(HttpMethod.Get, "/node/status", null)).Should().Be(HttpStatusCode.OK);
        (await Call(HttpMethod.Post, "/node/sync-now", null)).Should().Be(HttpStatusCode.NotImplemented);
        (await Call(HttpMethod.Post, "/node/lock", null)).Should().Be(HttpStatusCode.NotImplemented);
        (await Call(HttpMethod.Get, "/node/update/status", null)).Should().Be(HttpStatusCode.OK);

        (await Call(HttpMethod.Get, "/node/status", header)).Should().Be(HttpStatusCode.NotFound);
        (await Call(HttpMethod.Post, "/node/sync-now", header)).Should().Be(HttpStatusCode.NotFound);
        (await Call(HttpMethod.Post, "/node/lock", header)).Should().Be(HttpStatusCode.NotFound);
        (await Call(HttpMethod.Get, "/node/update/status", header)).Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task LargeRequestBodySize_PassesThroughSuccessfully()
    {
        // Arrange
        var apiStub = await StartStubServerAsync(app =>
        {
            app.MapPost("/api/sync/upload", async (HttpContext ctx) =>
            {
                using var ms = new MemoryStream();
                await ctx.Request.Body.CopyToAsync(ms);
                return Results.Ok(new { server = "api", size = ms.Length });
            });
        });

        var dummyChildren = new Dictionary<string, ReadyFileInfo>
        {
            { "Api", new ReadyFileInfo(111, apiStub.Urls.ToList(), "BeeMemoryBank.Api", "1.0.0", DateTime.UtcNow) },
            { "Web", new ReadyFileInfo(222, new[] { "http://localhost:5002" }, "BeeMemoryBank.Web", "1.0.0", DateTime.UtcNow) }
        };

        var (_, proxyUrl) = await StartProxyServerAsync(apiStub.Urls.First(), "http://localhost:5002", dummyChildren);
        using var client = new HttpClient();

        // 40 MB payload: Kestrel's real default MaxRequestBodySize is ~30 MB, so this would be
        // REJECTED without the 500 MB override in NodeFront - this size is chosen specifically
        // to cross that default boundary and prove the override is actually in effect.
        byte[] largeData = new byte[40_000_000];
        new Random().NextBytes(largeData);

        // Act
        var content = new ByteArrayContent(largeData);
        var response = await client.PostAsync($"{proxyUrl}/api/sync/upload", content);

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var result = await response.Content.ReadFromJsonAsync<UploadResponse>();
        result.Should().NotBeNull();
        result!.Server.Should().Be("api");
        result.Size.Should().Be(largeData.Length);
    }

    /// <summary>
    /// The contract the Web pages rely on to print an address the person can really use (the AI-assistant snippet on the Profile page,
    /// the address of a blind-node invitation): behind the front, the Web process is addressed by its OWN loopback port (its Host is not
    /// the browser's), and the authority the browser used travels in X-Forwarded-Host, as the LAST value, even when the client sent one of
    /// its own. Before this was pinned, the Profile page printed the Web process's internal port and the snippet pointed at an address
    /// with no /mcp behind it.
    /// </summary>
    [Fact]
    public async Task TheWebProcess_SeesItsOwnHost_AndTheBrowsersAuthorityInTheLastForwardedHost()
    {
        var apiStub = await StartStubServerAsync(app =>
            app.MapFallback((HttpContext ctx) => Results.Ok(new { server = "api" })));
        var webStub = await StartStubServerAsync(app =>
            app.MapFallback((HttpContext ctx) => Results.Ok(new
            {
                server = "web",
                host = ctx.Request.Host.Value,
                forwardedHost = ctx.Request.Headers["X-Forwarded-Host"].ToArray(),
            })));

        var dummyChildren = new Dictionary<string, ReadyFileInfo>
        {
            { "Api", new ReadyFileInfo(111, apiStub.Urls.ToList(), "BeeMemoryBank.Api", "1.0.0", DateTime.UtcNow) },
            { "Web", new ReadyFileInfo(222, webStub.Urls.ToList(), "BeeMemoryBank.Web", "1.0.0", DateTime.UtcNow) }
        };
        var (_, proxyUrl) = await StartProxyServerAsync(apiStub.Urls.First(), webStub.Urls.First(), dummyChildren);
        var browserAuthority = new Uri(proxyUrl).Authority;
        using var client = new HttpClient();

        foreach (var spoof in new string?[] { null, "evil.example", "evil.example, other.example:99" })
        {
            var request = new HttpRequestMessage(HttpMethod.Get, $"{proxyUrl}/Profile");
            if (spoof != null) request.Headers.TryAddWithoutValidation("X-Forwarded-Host", spoof);

            var response = await client.SendAsync(request);
            response.StatusCode.Should().Be(HttpStatusCode.OK);
            var echo = await response.Content.ReadFromJsonAsync<HostEchoResponse>();

            echo!.Server.Should().Be("web");
            echo.Host.Should().Be(new Uri(webStub.Urls.First()).Authority,
                "YARP addresses the Web process by its own loopback port, not by the authority the browser used");
            echo.Host.Should().NotBe(browserAuthority);
            var last = echo.ForwardedHost.SelectMany(v => v.Split(',')).Select(v => v.Trim()).Last(v => v.Length > 0);
            last.Should().Be(browserAuthority,
                $"the last X-Forwarded-Host is what the front itself saw, whatever the client sent first (client sent: {spoof ?? "nothing"})");
        }
    }

    private class HostEchoResponse
    {
        public string? Server { get; set; }
        public string? Host { get; set; }
        public string[] ForwardedHost { get; set; } = [];
    }

    private class DummyResponse
    {
        public string? Server { get; set; }
        public string? Route { get; set; }
        public string? ForwardedFor { get; set; }
        public string? Path { get; set; }
    }

    private class UploadResponse
    {
        public string? Server { get; set; }
        public long Size { get; set; }
    }

    private class HeaderEchoResponse
    {
        public string? Server { get; set; }
        public string[] Seen { get; set; } = [];
        public string? Passenger { get; set; }
    }

    [Fact]
    public async Task BuildFront_IgnoresUnhandledBackgroundServiceExceptions()
    {
        var dummyChildren = new Dictionary<string, ReadyFileInfo>
        {
            { "Api", new ReadyFileInfo(111, new[] { "http://127.0.0.1:5001" }, "BeeMemoryBank.Api", "1.0.0", DateTime.UtcNow) },
            { "Web", new ReadyFileInfo(222, new[] { "http://127.0.0.1:5002" }, "BeeMemoryBank.Web", "1.0.0", DateTime.UtcNow) }
        };

        await using var app = Program.BuildFront(new[] { "--urls", "http://127.0.0.1:0" }, dummyChildren);
        var hostOptions = app.Services.GetRequiredService<Microsoft.Extensions.Options.IOptions<Microsoft.Extensions.Hosting.HostOptions>>().Value;

        hostOptions.BackgroundServiceExceptionBehavior.Should().Be(
            Microsoft.Extensions.Hosting.BackgroundServiceExceptionBehavior.Ignore);
    }
}
