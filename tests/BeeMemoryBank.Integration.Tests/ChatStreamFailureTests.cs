using System.Net.Http.Json;
using System.Text.Json;
using BeeMemoryBank.Api.Services;
using Microsoft.Extensions.DependencyInjection;

namespace BeeMemoryBank.Integration.Tests;

/// <summary>
/// An OpenAI-format stream that breaks is a failure of the provider, not a short answer: the next model is tried while nothing has been
/// shown, the person is told when something has, and an answer cut by the length limit says so.
/// </summary>
public class ChatStreamFailureTests : ChatTurnTestBase
{
    public override async Task InitializeAsync()
    {
        await base.InitializeAsync();
        using var scope = Factory.Services.CreateScope();
        var sp = scope.ServiceProvider;
        var second = await ProviderTestKit.AddProviderAsync(sp, "Spare", "https://spare.example/v1");
        await ProviderTestKit.AddKeyAsync(sp, second.Id, "sk-spare-0001");
        var model = await ProviderTestKit.AddModelAsync(sp, second.Id, "spare-model");
        (await Client.PatchAsJsonAsync("/api/chat/settings/fallbacks", new { fallbackModelIds = new[] { model.Id } })).EnsureSuccessStatusCode();
    }

    private static string Delta(string text, string? finish = null) => JsonSerializer.Serialize(new
    {
        model = "strict-model", choices = new[] { new { index = 0, delta = new { content = text }, finish_reason = finish } },
    });

    private const string ErrorFrame = "{\"error\":{\"code\":502,\"message\":\"secret upstream words\"},\"choices\":[{\"index\":0,\"delta\":{},\"finish_reason\":\"error\"}]}";

    private void Broken(params string[] frames) =>
        Model = (req, _) => req.RequestUri!.Host == "spare.example" ? Text("from the spare") : Sse(frames);

    [Fact]
    public async Task AnErrorFrameBeforeAnyText_IsAnsweredByTheNextModel()
    {
        Broken(ErrorFrame, "[DONE]");

        var turn = await SayAsync("hi");

        turn.Done.GetProperty("content").GetString().Should().Be("from the spare");
        turn.Raw.Should().NotContain("secret upstream words");
    }

    [Fact]
    public async Task AStreamThatJustStops_BeforeAnyText_IsAnsweredByTheNextModel()
    {
        Broken(JsonSerializer.Serialize(new { model = "strict-model", choices = new[] { new { index = 0, delta = new { role = "assistant" } } } }));

        var turn = await SayAsync("hi");

        turn.Done.GetProperty("content").GetString().Should().Be("from the spare");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ABreakAfterSomeText_IsAnError_NotAFinishedAnswer(bool errorFrame)
    {
        Broken(errorFrame ? [Delta("half an"), ErrorFrame, "[DONE]"] : [Delta("half an")]);

        var turn = await SayAsync("hi");

        turn.Frame("done").Should().BeNull();
        turn.Frame("error").Should().NotBeNull();
        var messages = await Client.GetFromJsonAsync<List<JsonElement>>($"/api/chat/conversations/{turn.ConversationId}/messages");
        messages!.Should().NotContain(m => m.GetProperty("role").GetString() == "assistant");
    }

    [Fact]
    public async Task AnEmptyFinishReasonWithoutDone_IsStillATruncatedStream()
    {
        Broken(Delta("half an"), Delta("", ""));

        var turn = await SayAsync("hi");

        turn.Frame("done").Should().BeNull();
        turn.Frame("error").Should().NotBeNull();
        var messages = await Client.GetFromJsonAsync<List<JsonElement>>($"/api/chat/conversations/{turn.ConversationId}/messages");
        messages!.Should().NotContain(m => m.GetProperty("role").GetString() == "assistant");
    }

    [Fact]
    public async Task AFinishReasonWithoutDone_IsACompleteAnswer()
    {
        Broken(Delta("whole answer", "stop"));

        (await SayAsync("hi")).Done.GetProperty("content").GetString().Should().Be("whole answer");
    }

    [Fact]
    public async Task AnAnswerCutByTheLengthLimit_SaysSo()
    {
        Broken(Delta("the beginning of"), Delta("", "length"), "[DONE]");

        var turn = await SayAsync("hi");

        turn.Done.GetProperty("content").GetString().Should().StartWith("the beginning of").And.Contain("output limit");
        var messages = await Client.GetFromJsonAsync<List<JsonElement>>($"/api/chat/conversations/{turn.ConversationId}/messages");
        messages!.Last().GetProperty("contentText").GetString().Should().Contain("output limit");
    }
}
