extern alias WebApp;

using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.RegularExpressions;
using BeeMemoryBank.Core.Interfaces;
using BeeMemoryBank.Vault.Upgrade;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using ApiClient = WebApp::BeeMemoryBank.Web.Services.ApiClient;
using SignInPatience = WebApp::BeeMemoryBank.Web.Services.SignInPatience;

namespace BeeMemoryBank.Integration.Tests;

/// <summary>
/// The first sign-in on an encrypted node after an update opens the database, and that copies and migrates it first. However long it takes, a
/// person reads that the node may still be opening and is to sign in again, and no error page.
/// </summary>
public sealed class SignInWhileNodeOpensTests(SealedNodeTemplate template) : IClassFixture<SealedNodeTemplate>
{
    private static readonly Regex Token = new("__RequestVerificationToken[^>]*value=\"([^\"]+)\"", RegexOptions.Compiled);
    private static readonly TimeSpan Soon = TimeSpan.FromSeconds(30);

    /// <summary>An encrypted node with an update to do, whose copy of the database lasts until the test lets it go.</summary>
    private sealed class SlowUpdate : IDisposable
    {
        private readonly TaskCompletionSource _copying = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly ManualResetEventSlim _go = new();

        public SealedApiNode Node { get; }

        private SlowUpdate(SealedApiDir files)
        {
            var copier = new PreUpdateCopy
            {
                TestOnly_AfterDatabaseCopied = () =>
                {
                    _copying.TrySetResult();
                    _go.Wait(TimeSpan.FromMinutes(2));
                },
            };
            Node = SealedApiNode.Over(files, services =>
            {
                PreUpdateCopyTests.NewerRelease(PreUpdateCopyTests.NextTable())(services);
                services.Replace(ServiceDescriptor.Singleton(copier));
            });
        }

        public static async Task<SlowUpdate> AtAsync(SealedNodeTemplate template) => new(await SealedApiDirBuilder.BuildAsync(template));

        public Task Copying => _copying.Task.WaitAsync(Soon);

        public void Finish() => _go.Set();

        public void Dispose()
        {
            _go.Set();
            Node.Dispose();
        }
    }

    [Fact]
    public async Task A_second_sign_in_is_told_that_the_node_is_still_opening_and_the_first_one_gets_in()
    {
        using var update = await SlowUpdate.AtAsync(template);
        var node = update.Node;
        using var client = node.Client();

        var first = Task.Run(() => node.LoginAsync(client, SealedNodeTemplate.Password));
        await update.Copying;
        node.Gate.State.Should().Be(VaultState.Opening);

        var second = await Task.Run(() => node.LoginAsync(client, SealedNodeTemplate.Password)).WaitAsync(Soon);

        second.StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable);
        var body = await second.Content.ReadFromJsonAsync<JsonElement>();
        body.GetProperty("code").GetString().Should().Be("vault_busy");
        body.GetProperty("error").GetString().Should().Contain("Another sign-in is opening the database").And.Contain("Sign in again in a minute");

        update.Finish();
        (await first.WaitAsync(Soon)).StatusCode.Should().Be(HttpStatusCode.OK);
        (await node.LoginAsync(client, SealedNodeTemplate.Password)).StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task The_sign_in_page_stops_waiting_and_says_the_node_may_still_be_opening()
    {
        using var update = await SlowUpdate.AtAsync(template);
        var node = update.Node;
        var patienceOfThePage = TimeSpan.FromMilliseconds(500);
        using var web = new BmbWebHostFactory
        {
            TestServices = services => services.Replace(ServiceDescriptor.Transient(_ => new SignInPatience(patienceOfThePage))),
        };
        web.RouteOutboundHttpThrough(new GivesUpLikeASocket(node.Factory.Server.CreateHandler()));
        using var visitor = web.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });

        for (var attempt = 1; attempt <= 2; attempt++)
        {
            var told = await Task.Run(() => SignInAsync(visitor)).WaitAsync(Soon);

            told.StatusCode.Should().Be(HttpStatusCode.OK, $"attempt {attempt}");
            (await told.Content.ReadAsStringAsync()).Should().Contain("opening its database").And.Contain("Sign in again in a minute")
                .And.NotContain("Invalid username");
            if (attempt == 1) await update.Copying;
        }

        update.Finish();
        using var patience = new CancellationTokenSource(Soon);
        while (node.Gate.State != VaultState.Open) await Task.Delay(100, patience.Token);
        patienceOfThePage = Soon;   // half a second is the test's way to run out of patience; a sign-in on an open node takes longer
        (await SignInAsync(visitor)).StatusCode.Should().Be(HttpStatusCode.Redirect, "the update finished though nobody waited");
    }

    /// <summary>A step of the open that fails, as a migration that ran out of disk does, until the test lets it pass.</summary>
    private sealed class FailingStep : IVaultOpenStep
    {
        public const string Inside = "C:/secret-folder/bank.db of user lee";

        public bool Passes { get; set; }

        public int Order => 9000;

        public Task RunAsync(bool firstOpenInProcess, CancellationToken ct) =>
            Passes ? Task.CompletedTask : throw new BeeMemoryBank.Core.Exceptions.InsufficientDiskSpaceException("No room in " + Inside);
    }

    [Fact]
    public async Task A_node_whose_open_failed_says_so_in_its_status_and_on_the_sign_in_page_until_it_opens()
    {
        var step = new FailingStep();
        using var node = await SealedApiNode.StartAsync(template, services => services.AddSingleton<IVaultOpenStep>(step));
        using var client = node.Client();
        async Task<JsonElement> StatusAsync() => await SealedApiNode.GetJsonAsync(client, "/api/vault/status");

        (await StatusAsync()).TryGetProperty("last_open_error", out var none).Should().BeTrue();
        none.ValueKind.Should().Be(JsonValueKind.Null);

        (await node.LoginAsync(client, SealedNodeTemplate.Password)).IsSuccessStatusCode.Should().BeFalse();

        var status = await StatusAsync();
        status.GetProperty("state").GetString().Should().Be("Closed");
        var told = status.GetProperty("last_open_error").GetString();
        told.Should().Contain("not enough free disk space").And.NotContain("secret-folder").And.NotContain("lee").And.NotContain(node.Dir);
        using var web = new BmbWebHostFactory();
        web.RouteOutboundHttpThrough(node.Factory.Server.CreateHandler());
        using var visitor = web.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        (await (await visitor.GetAsync("/Login")).Content.ReadAsStringAsync()).Should().Contain("not enough free disk space").And.NotContain("secret-folder");
        (await (await SignInAsync(visitor)).Content.ReadAsStringAsync()).Should().Contain("last-open-error").And.Contain("not enough free disk space").And.NotContain("secret-folder");

        step.Passes = true;
        (await node.LoginAsync(client, SealedNodeTemplate.Password)).StatusCode.Should().Be(HttpStatusCode.OK);
        (await StatusAsync()).GetProperty("last_open_error").ValueKind.Should().Be(JsonValueKind.Null);
    }

    /// <summary>
    /// The test server's client keeps waiting for the server after it was cancelled; a client on a network gives up at once while the server
    /// goes on. This is the latter.
    /// </summary>
    private sealed class GivesUpLikeASocket(HttpMessageHandler inner) : DelegatingHandler(inner)
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            base.SendAsync(request, cancellationToken).WaitAsync(cancellationToken);
    }

    private sealed class NobodyThere : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            throw new HttpRequestException("connection refused");
    }

    [Fact]
    public async Task While_the_node_does_not_listen_yet_the_sign_in_page_says_so_instead_of_failing()
    {
        using var web = new BmbWebHostFactory();
        web.RouteOutboundHttpThrough(new NobodyThere());
        using var visitor = web.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });

        var told = await SignInAsync(visitor);

        told.StatusCode.Should().Be(HttpStatusCode.OK);
        (await told.Content.ReadAsStringAsync()).Should().Contain("Sign in again in a minute");
    }

    /// <summary>The node goes on checking the password after this side stopped waiting: giving the try back would make it a guess for free.</summary>
    [Fact]
    public async Task A_sign_in_nobody_waited_for_is_still_an_attempt()
    {
        using var nobody = new HttpClient(new NobodyThere()) { BaseAddress = new Uri("http://node.invalid") };
        using var slow = new HttpClient(new GivesUpLikeASocket(new NeverAnswers())) { BaseAddress = new Uri("http://node.invalid") };

        (await new ApiClient(nobody).LoginAsync("admin", "a guess")).IsBusy.Should().BeFalse();
        var unanswered = await new ApiClient(slow).LoginAsync("admin", "a guess", TimeSpan.FromMilliseconds(50));

        unanswered.Success.Should().BeFalse();
        unanswered.IsBusy.Should().BeFalse("only the node itself can say that it did not look at the password");
        unanswered.Error.Should().Be(ApiClient.NodeNotAnswering);
    }

    private sealed class NeverAnswers : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            new TaskCompletionSource<HttpResponseMessage>().Task;
    }

    private static async Task<HttpResponseMessage> SignInAsync(HttpClient visitor)
    {
        var page = await (await visitor.GetAsync("/Login")).Content.ReadAsStringAsync();
        return await visitor.PostAsync("/Login", new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["Username"] = "admin", ["Password"] = SealedNodeTemplate.Password, ["ReturnUrl"] = "/Tree",
            ["__RequestVerificationToken"] = Token.Match(page).Groups[1].Value,
        }));
    }
}
