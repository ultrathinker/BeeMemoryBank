using System.Text.Json;
using BeeMemoryBank.Api.Models;
using BeeMemoryBank.Api.Services;
using BeeMemoryBank.Core.Services;
using Microsoft.Extensions.DependencyInjection;

namespace BeeMemoryBank.Integration.Tests;

/// <summary>
/// Whatever happened in a conversation before (a paused write, a message typed instead of Allow, an image note, an old huge tool answer),
/// the next request to the provider is one it accepts, and the conversation goes on.
/// </summary>
public class ChatConversationRepairTests : ChatTurnTestBase
{
    private static object NewNote(string title) => new { title, treePath = "/Chat", content = "text of " + title };

    private async Task<int> NotesAsync()
    {
        using var scope = Factory.Services.CreateScope();
        return (await scope.ServiceProvider.GetRequiredService<ArticleService>().ListAsync("/Chat")).Count;
    }

    [Fact]
    public async Task SeveralCallsInOneTurn_TheFirstWriteAllowed_TheConversationGoesOn()
    {
        Model = (_, body) => body.Contains("\"role\":\"tool\"") ? Text("done") : Calls(
            ("call_1", "bee_save_article", NewNote("one")),
            ("call_2", "bee_save_article", NewNote("two")),
            ("call_3", "bee_get_tree", new { }));

        var paused = await SayAsync("save two notes and show the tree");
        var resumed = await ConfirmAsync(paused.ConversationId, paused.PendingCall);

        Refusals.Should().BeEmpty();
        resumed.Done.GetProperty("content").GetString().Should().Be("done");
        var sent = Sent();
        ToolAnswer(sent, "call_1").Should().Contain("Created article");
        ToolAnswer(sent, "call_2").Should().Contain("not run");
        ToolAnswer(sent, "call_3").Should().Contain("not run");
        (await NotesAsync()).Should().Be(1);

        (await SayAsync("and now?", paused.ConversationId)).Done.GetProperty("content").GetString().Should().Be("done");
        Refusals.Should().BeEmpty();
    }

    [Fact]
    public async Task ANewMessageInsteadOfAllow_IsAnswered()
    {
        Model = (_, body) => body.Contains("never mind") ? Text("fine") : Calls(("call_1", "bee_save_article", NewNote("one")));

        var paused = await SayAsync("save a note");
        var next = await SayAsync("never mind", paused.ConversationId);

        Refusals.Should().BeEmpty();
        next.Done.GetProperty("content").GetString().Should().Be("fine");
        ToolAnswer(Sent(), "call_1").Should().Contain("not run");
    }

    [Fact]
    public async Task AnAllowAfterTheConversationMovedOn_PutsTheRealAnswerAfterItsCall_Once()
    {
        Model = (_, body) => body.Contains("Created article") ? Text("saved after all")
            : body.Contains("something else") ? Text("other answer")
            : Calls(("call_1", "bee_save_article", NewNote("late")));

        var paused = await SayAsync("save a note");
        await SayAsync("something else", paused.ConversationId);
        var resumed = await ConfirmAsync(paused.ConversationId, paused.PendingCall);

        Refusals.Should().BeEmpty();
        resumed.Done.GetProperty("content").GetString().Should().Be("saved after all");
        var sent = Sent();
        ToolAnswer(sent, "call_1").Should().Contain("Created article");
        sent[^1].GetProperty("role").GetString().Should().NotBe("assistant", "a request has to end with something to answer");
        (await NotesAsync()).Should().Be(1);
    }

    [Fact]
    public async Task ACallIdTheProviderRepeats_AllowRunsTheNewestCall()
    {
        var turn = 0;
        Model = (_, body) => Sent()[^1].GetProperty("role").GetString() == "tool"
            ? Text("ok " + turn)
            : Calls(("functions.bee_save_article:0", "bee_save_article", NewNote("note " + ++turn)));

        var first = await SayAsync("save the first");
        await ConfirmAsync(first.ConversationId, first.PendingCall);
        var second = await SayAsync("save the second", first.ConversationId);
        var resumed = await ConfirmAsync(first.ConversationId, second.PendingCall);

        Refusals.Should().BeEmpty();
        resumed.Done.GetProperty("content").GetString().Should().Be("ok 2");
        (await NotesAsync()).Should().Be(2);
    }

    [Fact]
    public async Task AnImageNoteBetweenACallAndItsAnswer_DoesNotBreakTheConversation()
    {
        var assistant = Row("assistant", null, calls: ("call_img", "generate_image"));
        var conversationId = await SeedAsync(Row("user", "draw a bee"), assistant,
            Row("tool", "{\"ok\":true}", toolCallId: "call_img"), Row("assistant", "here it is"));
        using (var scope = Factory.Services.CreateScope())
            await scope.ServiceProvider.GetRequiredService<ChatAttachmentRepository>().CreateAsync(new ChatAttachment
            {
                Id = Guid.NewGuid(), MessageId = assistant.Id, Kind = ChatAttachmentKind.GeneratedImage, Mime = "image/png",
                Blob = [1, 2, 3], CreatedAt = DateTime.UtcNow,
            }, scope.ServiceProvider.GetRequiredService<SessionService>());

        var next = await SayAsync("another one", conversationId);

        Refusals.Should().BeEmpty();
        next.Done.GetProperty("content").GetString().Should().Be("ok");
        var sent = Sent();
        var call = sent.FindIndex(m => m.TryGetProperty("tool_calls", out var c) && c.ValueKind == JsonValueKind.Array);
        sent[call + 1].GetProperty("role").GetString().Should().Be("tool");
        sent[call + 2].GetProperty("content").GetString().Should().Contain("attachmentId", "the note follows the answers");
    }

    [Fact]
    public async Task ABrokenConversationFromBefore_ComesBackToLife()
    {
        // As stored by earlier releases: a turn with two calls, one answered, then the person just went on.
        var conversationId = await SeedAsync(
            Row("user", "do two things"),
            Row("assistant", null, calls: [("a", "bee_get_tree"), ("b", "bee_save_article")]),
            Row("tool", "{\"paths\":[]}", toolCallId: "a"),
            Row("user", "hello?"),
            Row("tool", "{\"error\":\"lost\"}", toolCallId: "nobody"));

        var next = await SayAsync("still there?", conversationId);

        Refusals.Should().BeEmpty();
        next.Done.GetProperty("content").GetString().Should().Be("ok");
    }

    [Fact]
    public async Task AHugeOldToolAnswer_IsCutBeforeItIsSentAgain()
    {
        var huge = JsonSerializer.Serialize(new { paths = Enumerable.Range(0, 20_000).Select(i => new { path = "/Work/" + i + new string('x', 150) }) });
        var rows = new List<ChatMessage> { Row("user", "show everything") };
        for (var i = 0; i < 12; i++)
        {
            rows.Add(Row("assistant", null, calls: ($"c{i}", "bee_get_tree")));
            rows.Add(Row("tool", i == 0 ? huge : JsonSerializer.Serialize(new { text = new string('y', 28_000) }), toolCallId: $"c{i}"));
        }
        rows.Add(Row("assistant", "that was a lot"));
        var conversationId = await SeedAsync(rows.ToArray());

        var next = await SayAsync("go on", conversationId);

        Refusals.Should().BeEmpty();
        next.Done.GetProperty("content").GetString().Should().Be("ok");
        var answers = Sent().Where(m => m.GetProperty("role").GetString() == "tool").Select(m => m.GetProperty("content").GetString()!).ToList();
        answers.Should().HaveCount(12);
        answers.Should().OnlyContain(a => System.Text.Encoding.UTF8.GetByteCount(a) <= 32 * 1024);
        answers.Sum(a => System.Text.Encoding.UTF8.GetByteCount(a)).Should().BeLessThan(280 * 1024, "old answers share one budget");
        answers.Should().OnlyContain(a => JsonDocument.Parse(a, default).RootElement.ValueKind == JsonValueKind.Object);
        answers[^1].Should().Contain("yyyy", "the newest answers are kept whole");
    }
}
