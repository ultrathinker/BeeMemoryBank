using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.RegularExpressions;
using BeeMemoryBank.Api.Middleware;
using BeeMemoryBank.Core.Interfaces;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Logging.Abstractions;

namespace BeeMemoryBank.Integration.Tests;

/// <summary>
/// A sign-in with the right password while another action has the sealed database open for a moment (a password reset with a recovery key, a node
/// reset): refused with a sentence that says the node is busy - not "wrong password" - and not counted as one of the sign-in attempts.
/// </summary>
public sealed class SignInWhileNodeBusyTests(SealedNodeTemplate template) : IClassFixture<SealedNodeTemplate>
{
    private const string Busy = "busy with another operation";

    private static readonly Regex Token = new("__RequestVerificationToken[^>]*value=\"([^\"]+)\"", RegexOptions.Compiled);

    [Fact]
    public async Task The_api_answers_that_the_node_is_busy_not_that_the_password_is_wrong()
    {
        using var node = await SealedApiNode.StartAsync(template);
        using var client = node.Client();

        await using (var lease = (await node.Session.OpenForPasswordAsync(SealedNodeTemplate.Password))!)
        {
            foreach (var refused in new[]
                     {
                         await node.LoginAsync(client, SealedNodeTemplate.Password),
                         await client.PostAsJsonAsync("/api/session/unlock", new { password = SealedNodeTemplate.Password }),
                     })
            {
                refused.StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable);
                var body = await refused.Content.ReadFromJsonAsync<JsonElement>();
                body.GetProperty("code").GetString().Should().Be("vault_busy");
                body.GetProperty("error").GetString().Should().Contain(Busy);
                node.Session.IsUnlocked.Should().BeFalse();
            }
        }

        var after = await node.LoginAsync(client, SealedNodeTemplate.Password);
        after.StatusCode.Should().Be(HttpStatusCode.OK, await after.Content.ReadAsStringAsync());
    }

    /// <summary>A caller without the internal key has five sign-ins in five minutes where the node lets it in at all (BMB_PUBLIC_SURFACE=off).</summary>
    [Theory]
    [InlineData("/api/session/unlock")]
    [InlineData("/api/session/login")]
    public async Task A_busy_refusal_gives_the_callers_attempt_back(string path)
    {
        RateLimitMiddleware.ResetForTests();
        var busy = new RateLimitMiddleware(_ => throw new VaultBusyException(), NullLogger<RateLimitMiddleware>.Instance);
        var free = new RateLimitMiddleware(_ => Task.CompletedTask, NullLogger<RateLimitMiddleware>.Instance);
        static DefaultHttpContext Post(string to) => new() { Request = { Method = "POST", Path = to } };

        for (var attempt = 1; attempt <= 8; attempt++)
            await ((Func<Task>)(() => busy.InvokeAsync(Post(path)))).Should().ThrowAsync<VaultBusyException>($"attempt {attempt}");

        var after = Post(path);
        await free.InvokeAsync(after);
        after.Response.StatusCode.Should().Be(StatusCodes.Status200OK);
        RateLimitMiddleware.ResetForTests();
    }

    [Fact]
    public async Task The_sign_in_page_says_the_node_is_busy_and_does_not_count_it_as_an_attempt()
    {
        using var node = await SealedApiNode.StartAsync(template);
        using var web = new BmbWebHostFactory();
        web.RouteOutboundHttpThrough(node.Factory.Server.CreateHandler());
        using var visitor = web.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });

        await using (var lease = (await node.Session.OpenForPasswordAsync(SealedNodeTemplate.Password))!)
        {
            for (var attempt = 1; attempt <= 23; attempt++)   // more than the twenty sign-ins an address may try
            {
                var refused = await SignInAsync(visitor);

                refused.StatusCode.Should().Be(HttpStatusCode.OK, $"attempt {attempt}");
                (await refused.Content.ReadAsStringAsync()).Should().Contain(Busy).And.NotContain("Invalid");
            }
        }

        (await SignInAsync(visitor)).StatusCode.Should().Be(HttpStatusCode.Redirect, "the node is free and no attempt was used up");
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
