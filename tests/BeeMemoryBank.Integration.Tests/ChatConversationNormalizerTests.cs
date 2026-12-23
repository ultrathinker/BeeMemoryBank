using BeeMemoryBank.Api.Models;
using BeeMemoryBank.Api.Services;

namespace BeeMemoryBank.Integration.Tests;

/// <summary>The cases of <see cref="ChatConversationNormalizer"/> that a whole chat turn cannot easily set up.</summary>
public class ChatConversationNormalizerTests
{
    private static ChatToolMessage User(string text) => new() { Role = "user", Content = text };

    private static ChatToolMessage Asks(params string[] ids) => new()
    {
        Role = "assistant",
        ToolCalls = ids.Select(id => new ChatToolCall { Id = id, Function = new ChatToolCallFunction { Name = "bee_get_tree", Arguments = "{}" } }).ToList(),
    };

    private static ChatToolMessage Answer(string id, string content) => new() { Role = "tool", ToolCallId = id, Content = content };

    [Fact]
    public void ASecondAnswerToOneCall_IsDropped_AndTheInputIsLeftAlone()
    {
        List<ChatToolMessage> history = [User("go"), Asks("a"), Answer("a", "first"), Answer("a", "second"), User("more")];

        var sent = ChatConversationNormalizer.Prepare(history);

        sent.Where(m => m.Role == "tool").Select(m => m.Content).Should().Equal("first");
        history.Should().HaveCount(5);
        history[3].Content.Should().Be("second");
    }

    [Fact]
    public void ALateAnswer_IsNotDropped_HoweverMuchCameAfterItsCall()
    {
        var big = "{\"t\":\"" + new string('x', 29_000) + "\"}";
        List<ChatToolMessage> history = [User("save"), Asks("late")];
        for (var i = 0; i < 10; i++) history.AddRange([User("next"), Asks("c" + i), Answer("c" + i, big)]);
        history.Add(Answer("late", "{\"ok\":true}"));

        var sent = ChatConversationNormalizer.Prepare(history);

        sent[2].ToolCallId.Should().Be("late");
        sent[2].Content.Should().Be("{\"ok\":true}");
        sent[^1].Role.Should().Be("user");
    }

    [Fact]
    public void AnEmptyAssistantTurn_IsLeftOut()
    {
        var sent = ChatConversationNormalizer.Prepare(
            [User("a"), new ChatToolMessage { Role = "assistant", ToolCalls = [] }, User("b")]);

        sent.Select(m => m.Role).Should().Equal("user", "user");
    }
}
