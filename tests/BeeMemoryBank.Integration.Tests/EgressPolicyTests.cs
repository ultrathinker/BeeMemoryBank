using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using BeeMemoryBank.Api.Endpoints;
using BeeMemoryBank.Api.Services;
using BeeMemoryBank.Api.Services.Providers;
using BeeMemoryBank.Core.Interfaces;
using BeeMemoryBank.Core.Services;
using BeeMemoryBank.Crypto;
using BeeMemoryBank.Sync;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Http;

namespace BeeMemoryBank.Integration.Tests;

/// <summary>
/// One guard policy across all four outbound HTTP paths: model providers (<see cref="ProviderEgress"/>),
/// chat image fetch (<see cref="ChatEndpoints.BuildImageFetchHandler"/>), reachability probe relay
/// (<see cref="SyncEndpoints.ProbeRelayClientName"/>), and remote-account mirrors
/// (<see cref="RemoteAccountService.HttpClientName"/>).
/// </summary>
public sealed class EgressPolicyTests : IAsyncLifetime
{
    private const string Password = "egressPolicyPassword1";
    private readonly BmbWebApplicationFactory _factory = new();
    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private int _accepted;

    public async Task InitializeAsync()
    {
        _listener.Start();
        _ = Task.Run(AcceptLoopAsync);
        await _factory.InitializeNodeAsync("EgressNode", Password);
    }

    public Task DisposeAsync()
    {
        _listener.Stop();
        ((IDisposable)_factory).Dispose();
        return Task.CompletedTask;
    }

    private int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;

    private async Task AcceptLoopAsync()
    {
        while (true)
        {
            TcpClient client;
            try { client = await _listener.AcceptTcpClientAsync(); }
            catch { return; }
            Interlocked.Increment(ref _accepted);
            _ = Task.Run(async () =>
            {
                using (client)
                {
                    var stream = client.GetStream();
                    var buf = new byte[4096];
                    try
                    {
                        while (await stream.ReadAsync(buf) > 0)
                            await stream.WriteAsync(Encoding.ASCII.GetBytes(
                                "HTTP/1.1 200 OK\r\nContent-Type: image/png\r\nContent-Length: 2\r\nConnection: close\r\n\r\nok"));
                    }
                    catch { }
                }
            });
        }
    }

    private static SocketsHttpHandler PrimaryHandler(IServiceProvider sp, string name)
    {
        var handler = sp.GetRequiredService<IHttpMessageHandlerFactory>().CreateHandler(name);
        while (handler is DelegatingHandler delegating && delegating.InnerHandler is not null)
            handler = delegating.InnerHandler;
        return handler.Should().BeOfType<SocketsHttpHandler>().Subject;
    }

    private sealed class SequenceResolver(params IPAddress[][] answers)
    {
        private int _calls;
        public int Calls => _calls;

        public Task<IPAddress[]> ResolveAsync(string host, CancellationToken ct)
        {
            var i = Interlocked.Increment(ref _calls) - 1;
            return Task.FromResult(answers[Math.Min(i, answers.Length - 1)]);
        }
    }

    private sealed class SingleClientFactory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
    }

    private sealed class AlwaysPublicValidator : IPublicHostValidator
    {
        public Task<bool> IsPublicHostAsync(string host, CancellationToken ct) => Task.FromResult(true);
    }

    private sealed class ProbeRebindFactory : BmbWebApplicationFactory
    {
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            base.ConfigureWebHost(builder);
            builder.ConfigureServices(services =>
                services.AddSingleton<IPublicHostValidator>(new AlwaysPublicValidator()));
        }
    }

    private sealed class LoopbackRedirectServer : IAsyncDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;
        public int Requests { get; private set; }

        public LoopbackRedirectServer(string location)
        {
            _listener.Start();
            _ = Task.Run(async () =>
            {
                while (true)
                {
                    TcpClient c;
                    try { c = await _listener.AcceptTcpClientAsync(); }
                    catch { return; }
                    Requests++;
                    _ = Task.Run(async () =>
                    {
                        using (c)
                        {
                            var s = c.GetStream();
                            var b = new byte[4096];
                            try
                            {
                                if (await s.ReadAsync(b) > 0)
                                    await s.WriteAsync(Encoding.ASCII.GetBytes(
                                        $"HTTP/1.1 302 Found\r\nLocation: {location}\r\nContent-Length: 0\r\nConnection: close\r\n\r\n"));
                            }
                            catch { }
                        }
                    });
                }
            });
        }

        public ValueTask DisposeAsync()
        {
            _listener.Stop();
            return ValueTask.CompletedTask;
        }
    }

    // ── Chat image fetch ────────────────────────────────────────────────────

    [Fact]
    public void ChatImageFetch_UsesProviderPublicHandler_WithNoRedirectNoProxyAndCheckedConnect()
    {
        using var handler = ChatEndpoints.BuildImageFetchHandler();
        handler.AllowAutoRedirect.Should().BeFalse();
        handler.UseProxy.Should().BeFalse("a system proxy would bypass the connect-time address check");
        handler.ConnectCallback.Should().NotBeNull();
    }

    [Theory]
    [InlineData("127.0.0.1")]
    [InlineData("10.0.0.5")]
    [InlineData("169.254.169.254")]
    [InlineData("100.64.0.1")]
    [InlineData("100.100.100.200")]
    [InlineData("192.0.2.1")]
    [InlineData("198.18.0.1")]
    [InlineData("2001:db8::1")]
    [InlineData("::ffff:100.64.0.1")]
    [InlineData("::ffff:0:a9fe:a9fe")]
    [InlineData("64:ff9b::7f00:1")]
    [InlineData("64:ff9b:1::a9fe:a9fe")]
    [InlineData("2001:0:4136:e378:8000:63bf:3fff:fdd2")]
    [InlineData("2002:7f00:1::")]
    public async Task ChatImageFetch_RefusesNonPublicAndSpecialPurposeAddresses_AtConnect(string addr)
    {
        var resolver = new SequenceResolver([IPAddress.Parse(addr)]);
        using var handler = ChatEndpoints.BuildImageFetchHandler(new PeerNetwork(HostAddressPolicy.IsPublic, resolver.ResolveAsync));
        using var client = new HttpClient(handler);

        var (bytes, _) = await ChatEndpoints.ResolveImageSourceToBytesAsync($"http://img.example:{Port}/a.png", CancellationToken.None, client);

        bytes.Should().BeNull($"{addr} must be refused at connect time");
        resolver.Calls.Should().Be(1);
        _accepted.Should().Be(0);
    }

    [Fact]
    public async Task ChatImageFetch_WhenNameRebindsFromPublicToLoopback_RefusesAtConnect()
    {
        // First DNS lookup is a public address; the connect-time lookup returns 127.0.0.1.
        var resolver = new SequenceResolver([IPAddress.Parse("93.184.216.34")], [IPAddress.Loopback]);
        var network = new PeerNetwork(HostAddressPolicy.IsPublic, resolver.ResolveAsync);
        (await network.Resolve("rebind.example", CancellationToken.None)).Should().Equal(IPAddress.Parse("93.184.216.34"));

        using var handler = ChatEndpoints.BuildImageFetchHandler(network);
        using var client = new HttpClient(handler);
        var (bytes, _) = await ChatEndpoints.ResolveImageSourceToBytesAsync($"http://rebind.example:{Port}/a.png", CancellationToken.None, client);

        bytes.Should().BeNull();
        _accepted.Should().Be(0, "the connect-time resolution returned 127.0.0.1 and must be refused");
    }

    [Fact]
    public async Task ChatImageFetch_DoesNotFollowRedirectToLoopback()
    {
        await using var redirector = new LoopbackRedirectServer($"http://127.0.0.1:{Port}/secret.png");
        // Test handler allows reaching the local redirector, while keeping BuildImageFetchHandler's AllowAutoRedirect=false.
        using var handler = ChatEndpoints.BuildImageFetchHandler(new PeerNetwork(_ => true, (_, _) => Task.FromResult(new[] { IPAddress.Loopback })));
        using var client = new HttpClient(handler);
        var (bytes, _) = await ChatEndpoints.ResolveImageSourceToBytesAsync($"http://cdn.example:{redirector.Port}/start.png", CancellationToken.None, client);

        bytes.Should().BeNull("3xx redirects are not followed");
        redirector.Requests.Should().Be(1);
        _accepted.Should().Be(0);
    }

    // ── Model providers (ProviderEgress) ────────────────────────────────────

    [Fact]
    public async Task ProviderEgress_WhenNameRebindsFromPublicToLoopback_RefusesAtConnect()
    {
        ProviderEgress.PublicNetwork.Should().BeSameAs(HostAddressPolicy.PublicNetwork);
        var resolver = new SequenceResolver([IPAddress.Parse("93.184.216.34")], [IPAddress.Loopback]);
        var network = new PeerNetwork(HostAddressPolicy.IsPublic, resolver.ResolveAsync);
        (await network.Resolve("rebind.example", CancellationToken.None)).Should().Equal(IPAddress.Parse("93.184.216.34"));

        using var handler = ProviderEgress.PublicHandler(network);
        var egress = new ProviderEgress(new SingleClientFactory(handler));
        var target = ProviderEgressTarget.ForTest($"https://rebind.example:{Port}/v1", name: "Rebind");
        using var req = new HttpRequestMessage(HttpMethod.Get, target.Endpoint("models"));

        var send = () => egress.SendAsync(target, req, HttpCompletionOption.ResponseHeadersRead, CancellationToken.None);
        (await send.Should().ThrowAsync<ProviderUnavailableException>()).WithMessage("*non-public*");
        _accepted.Should().Be(0);
    }

    // ── Sync probe-relay ────────────────────────────────────────────────────

    [Fact]
    public void ProbeRelay_UsesPublicCheckedConnector_WithNoRedirectAndNoProxy()
    {
        var handler = PrimaryHandler(_factory.Services, SyncEndpoints.ProbeRelayClientName);
        handler.AllowAutoRedirect.Should().BeFalse();
        handler.UseProxy.Should().BeFalse();
        handler.ConnectCallback.Should().NotBeNull();
    }

    [Theory]
    [InlineData("127.0.0.1")]
    [InlineData("100.64.0.1")]
    public async Task ProbeRelay_WhenSecondResolutionIsNonPublic_RefusesToConnect(string targetIp)
    {
        using var node = new ProbeRebindFactory();
        await node.InitializeNodeAsync("RelayNode", Password);
        using var client = node.CreateClient();
        (await client.PostAsJsonAsync("/api/session/unlock", new { password = Password })).EnsureSuccessStatusCode();

        var (pub, priv) = Ed25519Signer.GenerateKeyPair();
        var peerId = Guid.NewGuid();
        using (var scope = node.Services.CreateScope())
        {
            await scope.ServiceProvider.GetRequiredService<IWhitelistRepository>().CreateAsync(new Core.Models.WhitelistEntry
            {
                NodeId = peerId, DisplayName = "Peer", Ed25519PublicKey = pub, Status = "A",
                CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow,
            });
        }
        var ch = await (await client.PostAsync("/api/sync/challenge", null)).Content.ReadFromJsonAsync<JsonElement>();
        var challengeB64 = ch.GetProperty("challenge").GetString()!;
        var serverId = ch.GetProperty("serverNodeId").GetGuid();
        var payload = "BMB-CHALLENGE-V2\0"u8.ToArray()
            .Concat(serverId.ToByteArray())
            .Concat(Convert.FromBase64String(challengeB64))
            .ToArray();
        var sig = Ed25519Signer.Sign(priv, payload);
        var authResp = await client.PostAsJsonAsync("/api/sync/authenticate", new
        {
            NodeId = peerId, ChallengeB64 = challengeB64, SignatureB64 = Convert.ToBase64String(sig),
            ProtocolVersion = SyncProtocolVersion.Current,
        });
        authResp.EnsureSuccessStatusCode();
        var token = (await authResp.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("token").GetString()!;

        // Simulate DNS rebinding: IPublicHostValidator said "public", while connect resolves to loopback/CGNAT.
        using var req = new HttpRequestMessage(HttpMethod.Post, "/api/sync/probe-relay");
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        req.Content = JsonContent.Create(new { url = $"http://{targetIp}:{Port}" });
        var resp = await client.SendAsync(req);

        resp.StatusCode.Should().Be(HttpStatusCode.BadRequest, "the connect step must refuse non-public addresses even if the pre-check passed");
        _accepted.Should().Be(0, "nothing may connect to a refused address");
    }

    [Fact]
    public async Task ProbeRelay_Connector_WhenNameRebindsFromPublicToLoopback_RefusesAtConnect()
    {
        var resolver = new SequenceResolver([IPAddress.Parse("93.184.216.34")], [IPAddress.Loopback]);
        var network = new PeerNetwork(HostAddressPolicy.IsPublic, resolver.ResolveAsync);
        (await network.Resolve("rebind.example", CancellationToken.None)).Should().Equal(IPAddress.Parse("93.184.216.34"));

        using var handler = PeerHttp.NoRedirectHandler(network);
        using var client = new HttpClient(handler);
        var act = () => client.GetAsync($"http://rebind.example:{Port}/");

        var ex = (await act.Should().ThrowAsync<HttpRequestException>()).Which;
        PeerSocketConnector.IsRefusal(ex).Should().BeTrue();
        _accepted.Should().Be(0);
    }

    [Theory]
    [InlineData("127.0.0.1")]
    [InlineData("[64:ff9b:1::a9fe:a9fe]")]
    [InlineData("[::ffff:0:a9fe:a9fe]")]
    [InlineData("[2001:0:4136:e378:8000:63bf:3fff:fdd2]")]
    public async Task ProbeRelay_RegisteredClient_RefusesDisallowedLiteralsAtConnect(string host)
    {
        var factory = _factory.Services.GetRequiredService<IHttpClientFactory>();
        using var client = factory.CreateClient(SyncEndpoints.ProbeRelayClientName);
        var act = () => client.GetAsync($"http://{host}:{Port}/");

        var ex = (await act.Should().ThrowAsync<HttpRequestException>()).Which;
        PeerSocketConnector.IsRefusal(ex).Should().BeTrue($"{host} must be refused by the registered probe-relay handler");
        _accepted.Should().Be(0);
    }

    // ── Remote accounts / mirrors ───────────────────────────────────────────

    [Fact]
    public void RemoteAccount_NamedClient_HasNoRedirectNoProxyAndCheckedConnect()
    {
        var handler = PrimaryHandler(_factory.Services, RemoteAccountService.HttpClientName);
        handler.AllowAutoRedirect.Should().BeFalse("mirrors must not follow redirects with tokens or credentials");
        handler.UseProxy.Should().BeFalse("a proxy would bypass the connect-time check");
        handler.ConnectCallback.Should().NotBeNull("mirrors must resolve and check addresses at connect time");
    }

    [Theory]
    [InlineData("10.0.0.5", true)]
    [InlineData("172.16.4.4", true)]
    [InlineData("192.168.1.20", true)]
    [InlineData("fd00::1", true)]
    [InlineData("100.64.0.1", true)]
    [InlineData("100.101.102.103", true)]
    [InlineData("fd7a:115c:a1e0::1", true)]
    [InlineData("2606:4700:4700::1111", true)]
    [InlineData("2001:4860:4860::8888", true)]
    [InlineData("127.0.0.1", true)]
    [InlineData("::1", true)]
    [InlineData("169.254.169.254", false)]
    [InlineData("100.100.100.200", false)]
    [InlineData("192.0.0.192", false)]
    [InlineData("168.63.129.16", false)]
    [InlineData("fd00:ec2::254", false)]
    [InlineData("fd20:ce::254", false)]
    [InlineData("0.0.0.0", false)]
    [InlineData("::", false)]
    [InlineData("224.0.0.1", false)]
    [InlineData("64:ff9b:1::a9fe:a9fe", false)]
    [InlineData("64:ff9b:1::6464:64c8", false)]
    [InlineData("::ffff:0:a9fe:a9fe", false)]
    [InlineData("::ffff:0:6464:64c8", false)]
    [InlineData("2001:0:4136:e378:8000:63bf:3fff:fdd2", false)]
    public void RemoteAccount_NetworkPolicy_AllowsLanAndTailscaleAndRefusesMetadataAndLinkLocal(string address, bool allowed)
    {
        RemoteAccountService.NetworkPolicy.IsAllowed(IPAddress.Parse(address)).Should().Be(allowed);
    }

    [Theory]
    [InlineData("[64:ff9b:1::a9fe:a9fe]")]
    [InlineData("[::ffff:0:a9fe:a9fe]")]
    [InlineData("[2001:0:4136:e378:8000:63bf:3fff:fdd2]")]
    public async Task RemoteAccount_RegisteredClient_RefusesWrappedMetadataAndTeredoAtConnect(string host)
    {
        var factory = _factory.Services.GetRequiredService<IHttpClientFactory>();
        using var client = factory.CreateClient(RemoteAccountService.HttpClientName);
        var act = () => client.GetAsync($"http://{host}:{Port}/api/folders/accessible");

        var ex = (await act.Should().ThrowAsync<HttpRequestException>()).Which;
        PeerSocketConnector.IsRefusal(ex).Should().BeTrue($"{host} must be refused by the registered remote-account handler");
        _accepted.Should().Be(0);
    }

    [Fact]
    public async Task RemoteAccount_WhenNameRebindsFromPublicToMetadata_RefusesAtConnect()
    {
        var resolver = new SequenceResolver([IPAddress.Parse("93.184.216.34")], [IPAddress.Parse("169.254.169.254")]);
        var network = new PeerNetwork(RemoteAccountService.NetworkPolicy.IsAllowed, resolver.ResolveAsync);
        (await network.Resolve("rebind.example", CancellationToken.None)).Should().Equal(IPAddress.Parse("93.184.216.34"));

        using var handler = PeerHttp.NoRedirectHandler(network);
        using var client = new HttpClient(handler);
        var act = () => client.GetAsync("http://rebind.example/api/folders/accessible");

        var ex = (await act.Should().ThrowAsync<HttpRequestException>()).Which;
        PeerSocketConnector.IsRefusal(ex).Should().BeTrue();
    }

    [Fact]
    public async Task RemoteAccount_DoesNotFollowRedirectToLoopback()
    {
        await using var redirector = new LoopbackRedirectServer($"http://127.0.0.1:{Port}/api/folders/accessible");
        var network = new PeerNetwork(RemoteAccountService.NetworkPolicy.IsAllowed, (_, _) => Task.FromResult(new[] { IPAddress.Loopback }));
        using var handler = PeerHttp.NoRedirectHandler(network);
        using var http = new HttpClient(handler);

        using var resp = await http.GetAsync($"http://owner.example:{redirector.Port}/api/folders/accessible");
        resp.StatusCode.Should().Be(HttpStatusCode.Found);
        redirector.Requests.Should().Be(1);
        _accepted.Should().Be(0);
    }

    [Theory]
    [InlineData("https://metadata.google.internal")]
    [InlineData("https://100.100.100.200")]
    [InlineData("https://[::ffff:192.168.1.20]")]
    [InlineData("https://[::ffff:100.100.100.200]")]
    [InlineData("https://[64:ff9b::c0a8:0114]")]
    [InlineData("https://[64:ff9b:1::a9fe:a9fe]")]
    [InlineData("https://[64:ff9b:1::c0a8:0114]")]
    [InlineData("https://[::ffff:0:a9fe:a9fe]")]
    [InlineData("https://[::ffff:0:c0a8:0114]")]
    [InlineData("https://[2001:0:4136:e378:8000:63bf:3fff:fdd2]")]
    public void RemoteAccount_ValidateBaseUrl_RefusesMetadataAndWrappedPrivateLiterals(string url)
    {
        var act = () => RemoteAccountService.ValidateBaseUrl(url);
        act.Should().Throw<InvalidOperationException>().WithMessage(RemoteAccountErrors.PrivateAddress);
    }

    [Fact]
    public void RemoteAccount_ValidateBaseUrl_AcceptsBracketedIpv6Loopback()
    {
        var act = () => RemoteAccountService.ValidateBaseUrl("http://[::1]:5300");
        act.Should().NotThrow();
    }

    // ── Local-use NAT64 (RFC 8215, 64:ff9b:1::/48) across every RFC 6052 prefix length ──

    private static IPAddress FormatLocalUseNat64(string ipv4, int prefixLength)
    {
        var v4 = IPAddress.Parse(ipv4).GetAddressBytes();
        var b = new byte[16];
        b[0] = 0x00; b[1] = 0x64; b[2] = 0xFF; b[3] = 0x9B; b[4] = 0x00; b[5] = 0x01;
        // Byte 8 is the RFC 6052 u octet (0).
        switch (prefixLength)
        {
            case 48: b[6] = v4[0]; b[7] = v4[1]; b[9] = v4[2]; b[10] = v4[3]; break;
            case 56: b[7] = v4[0]; b[9] = v4[1]; b[10] = v4[2]; b[11] = v4[3]; break;
            case 64: b[9] = v4[0]; b[10] = v4[1]; b[11] = v4[2]; b[12] = v4[3]; break;
            case 96: b[12] = v4[0]; b[13] = v4[1]; b[14] = v4[2]; b[15] = v4[3]; break;
            default: throw new ArgumentOutOfRangeException(nameof(prefixLength));
        }
        return new IPAddress(b);
    }

    public static TheoryData<string, string, int, bool, bool, bool, bool> LocalUseNat64Matrix()
    {
        var data = new TheoryData<string, string, int, bool, bool, bool, bool>();
        // (kind, ipv4, nodeAllowed, mirrorPolicyAllowed, mirrorLiteralAccepted, hubAllowed)
        (string kind, string ip, bool node, bool mirrorPolicy, bool mirrorLiteral, bool hub)[] rows =
        [
            ("lan", "192.168.1.20", true, true, false, true),
            ("lan", "10.0.0.5", true, true, false, true),
            ("tailscale", "100.64.0.1", true, true, false, true),
            ("public", "8.8.8.8", true, true, true, true),
            ("loopback", "127.0.0.1", true, true, true, false),
            ("link-local", "169.254.169.254", false, false, false, false),
            ("metadata-alibaba", "100.100.100.200", false, false, false, false),
            ("metadata-oracle", "192.0.0.192", false, false, false, false),
            ("metadata-azure", "168.63.129.16", false, false, false, false),
            ("multicast", "224.0.0.1", false, false, false, false),
        ];
        foreach (var (kind, ip, node, mirrorPolicy, mirrorLiteral, hub) in rows)
            foreach (var prefix in new[] { 48, 56, 64, 96 })
                data.Add(kind, ip, prefix, node, mirrorPolicy, mirrorLiteral, hub);
        return data;
    }

    [Theory]
    [MemberData(nameof(LocalUseNat64Matrix))]
    public void LocalUseNat64_EveryNetworkKindAndPrefixLength_MatchesPolicy(
        string kind, string ipv4, int prefixLength,
        bool nodeAllowed, bool mirrorPolicyAllowed, bool mirrorLiteralAccepted, bool hubAllowed)
    {
        var addr = FormatLocalUseNat64(ipv4, prefixLength);
        var label = $"{kind} {ipv4} /{prefixLength} ({addr})";

        PeerNetworkRules.IsAllowed(addr).Should().Be(nodeAllowed, label + " — node rule");
        RemoteAccountService.NetworkPolicy.IsAllowed(addr).Should().Be(mirrorPolicyAllowed, label + " — mirror connect policy");
        HostAddressPolicy.IsPossibleHub(addr).Should().Be(hubAllowed, label + " — hub rule");
        HostAddressPolicy.IsPublic(addr).Should().BeFalse(label + " — RFC 8215 local-use is never public");

        var validate = () => RemoteAccountService.ValidateBaseUrl($"https://[{addr}]");
        if (mirrorLiteralAccepted)
            validate.Should().NotThrow(label + " — mirror literal");
        else
            validate.Should().Throw<InvalidOperationException>(label + " — mirror literal")
                .WithMessage(RemoteAccountErrors.PrivateAddress);
    }

    [Theory]
    [InlineData("64:ff9b:1::")]
    [InlineData("64:ff9b:1:0:0:0:0:0")]
    public void LocalUseNat64_AllZero_IsRefusedEverywhere(string address)
    {
        var addr = IPAddress.Parse(address);
        PeerNetworkRules.IsAllowed(addr).Should().BeFalse();
        RemoteAccountService.NetworkPolicy.IsAllowed(addr).Should().BeFalse();
        HostAddressPolicy.IsPossibleHub(addr).Should().BeFalse();
        HostAddressPolicy.IsPublic(addr).Should().BeFalse();
        var act = () => RemoteAccountService.ValidateBaseUrl($"https://[{addr}]");
        act.Should().Throw<InvalidOperationException>().WithMessage(RemoteAccountErrors.PrivateAddress);
    }

    [Fact]
    public void LocalUseNat64_NonConformingLoopback_IsRefusedByHub_AndAllowedByNode()
    {
        var addr = IPAddress.Parse("64:ff9b:1:7f01:2:304:506:708");
        PeerNetworkRules.IsAllowed(addr).Should().BeTrue();
        HostAddressPolicy.IsPossibleHub(addr).Should().BeFalse("reading /48 is 127.1.2.3 (loopback)");
    }
}
