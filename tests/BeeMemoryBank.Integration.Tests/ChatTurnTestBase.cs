using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using BeeMemoryBank.Api.Models;
using BeeMemoryBank.Api.Services;
using BeeMemoryBank.Api.Services.Providers;
using BeeMemoryBank.Core.Services;
using Microsoft.Extensions.DependencyInjection;

namespace BeeMemoryBank.Integration.Tests;

/// <summary>
/// A chat turn through the real <c>/api/chat/stream</c> and <c>/confirm</c>, against a provider that is only scripted over HTTP. The
/// scripted provider refuses what a real OpenAI-format one refuses: a tool call with no answer right after it, a tool answer with no call.
/// </summary>
public abstract class ChatTurnTestBase : IAsyncLifetime
{
    protected const string Password = "chatTurnTestPassword";

    // The chat's stream rate limit is one limiter per user for the whole test process, so every test chats as a user of its own.
    private static int _nextUserId = 4300;

    protected readonly BmbWebApplicationFactory Factory = new();
    protected readonly ScriptedProviderHandler Provider;
    protected HttpClient Client = null!;
    protected int UserId;

    /// <summary>What the model says next; only called for a request the strict format check accepts.</summary>
    protected Func<HttpRequestMessage, string, HttpResponseMessage> Model = (_, _) => Text("ok");

    /// <summary>Why the scripted provider refused requests (empty when every request was well formed).</summary>
    protected List<string> Refusals { get; } = [];

    protected ChatTurnTestBase() =>
        Provider = new ScriptedProviderHandler((req, body) =>
        {
            if (FormatProblem(body) is { } problem)
            {
                lock (Refusals) Refusals.Add(problem);
                return ProviderTestKit.Status(HttpStatusCode.BadRequest);
            }
            return Model(req, body);
        });

    public virtual async Task InitializeAsync()
    {
        Factory.RouteOutboundHttpThrough(Provider);
        Client = Factory.CreateClient();
        UserId = Interlocked.Increment(ref _nextUserId);
        Client.DefaultRequestHeaders.Add("X-User-Id", UserId.ToString());
        await Factory.InitializeNodeAsync(password: Password);
        await ForwardedUsers.EnsureAsync(Factory.Services, UserId);
        (await Factory.Services.GetRequiredService<SessionService>().UnlockAsync(Password)).Should().BeTrue();

        using var scope = Factory.Services.CreateScope();
        var sp = scope.ServiceProvider;
        var provider = await ProviderTestKit.AddProviderAsync(sp, "Strict", "https://strict.example/v1");
        await ProviderTestKit.AddKeyAsync(sp, provider.Id, "sk-strict-0001");
        var model = await ProviderTestKit.AddModelAsync(sp, provider.Id, "strict-model");
        (await Client.PatchAsJsonAsync("/api/chat/settings/defaults", new { defaultTextModelId = model.Id.ToString() })).EnsureSuccessStatusCode();
    }

    public virtual Task DisposeAsync()
    {
        Client.Dispose();
        ((IDisposable)Factory).Dispose();
        return Task.CompletedTask;
    }

    // ── what the OpenAI chat format refuses ───────────────────────────────────

    protected static string? FormatProblem(string body)
    {
        using var doc = JsonDocument.Parse(body);
        if (!doc.RootElement.TryGetProperty("messages", out var messages)) return null;
        var open = new List<string>();
        foreach (var m in messages.EnumerateArray())
        {
            var role = m.GetProperty("role").GetString();
            if (role == "tool")
            {
                var id = m.TryGetProperty("tool_call_id", out var t) ? t.GetString() : null;
                if (id is null || !open.Remove(id)) return $"a tool message answers no open call ({id})";
                continue;
            }
            if (open.Count > 0) return $"call(s) {string.Join(",", open)} have no answer before a {role} message";
            if (m.TryGetProperty("tool_calls", out var calls) && calls.ValueKind == JsonValueKind.Array)
            {
                if (calls.GetArrayLength() == 0) return "an empty tool_calls array";
                foreach (var c in calls.EnumerateArray()) open.Add(c.GetProperty("id").GetString()!);
            }
        }
        return open.Count > 0 ? $"call(s) {string.Join(",", open)} have no answer" : null;
    }

    // ── what the model can say ────────────────────────────────────────────────

    protected static HttpResponseMessage Text(string text) => ProviderTestKit.Sse("strict-model", text);

    protected static HttpResponseMessage Calls(params (string Id, string Tool, object Args)[] calls)
    {
        var deltas = calls.Select((c, i) => new
        {
            index = i, id = c.Id, type = "function",
            function = new { name = c.Tool, arguments = JsonSerializer.Serialize(c.Args) },
        }).ToArray();
        return Sse(
            JsonSerializer.Serialize(new { model = "strict-model", choices = new[] { new { index = 0, delta = new { tool_calls = deltas } } } }),
            JsonSerializer.Serialize(new { model = "strict-model", choices = new[] { new { index = 0, delta = new { }, finish_reason = "tool_calls" } } }),
            "[DONE]");
    }

    protected static HttpResponseMessage Sse(params string[] data)
    {
        var sb = new StringBuilder();
        foreach (var d in data) sb.Append("data: ").Append(d).Append("\n\n");
        return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(sb.ToString(), Encoding.UTF8, "text/event-stream") };
    }

    // ── turns ─────────────────────────────────────────────────────────────────

    protected sealed record Turn(List<(string Event, JsonElement Data)> Frames, string Raw)
    {
        public JsonElement? Frame(string name) => Frames.Where(f => f.Event == name).Select(f => (JsonElement?)f.Data).LastOrDefault();
        public JsonElement Done => Frame("done") ?? throw new InvalidOperationException("No done frame: " + Raw);
        public Guid ConversationId => Frame("conversation")!.Value.GetProperty("conversationId").GetGuid();
        public string PendingCall => (Frame("confirm_required") ?? throw new InvalidOperationException("No confirm frame: " + Raw))
            .GetProperty("toolCallId").GetString()!;
    }

    protected async Task<Turn> SayAsync(string message, Guid? conversationId = null)
    {
        var response = await Client.PostAsJsonAsync("/api/chat/stream", new { message, conversationId });
        return await ReadAsync(response);
    }

    protected async Task<Turn> ConfirmAsync(Guid conversationId, string toolCallId, bool allow = true)
    {
        var response = await Client.PostAsJsonAsync($"/api/chat/stream/{conversationId}/confirm", new { toolCallId, allow });
        return await ReadAsync(response);
    }

    private static async Task<Turn> ReadAsync(HttpResponseMessage response)
    {
        var text = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, text);
        var frames = new List<(string, JsonElement)>();
        var lines = text.Split('\n');
        for (var i = 0; i < lines.Length - 1; i++)
            if (lines[i].StartsWith("event: ", StringComparison.Ordinal) && lines[i + 1].StartsWith("data: ", StringComparison.Ordinal))
                frames.Add((lines[i]["event: ".Length..], JsonDocument.Parse(lines[i + 1]["data: ".Length..]).RootElement.Clone()));
        return new Turn(frames, text);
    }

    /// <summary>The messages of one request the provider saw (negative: from the end).</summary>
    protected List<JsonElement> Sent(int index = -1)
    {
        var body = Provider.Seen[index < 0 ? Provider.Seen.Count + index : index].Body;
        return JsonDocument.Parse(body).RootElement.GetProperty("messages").EnumerateArray().Select(m => m.Clone()).ToList();
    }

    protected static string ToolAnswer(List<JsonElement> messages, string toolCallId) =>
        messages.Single(m => m.GetProperty("role").GetString() == "tool" && m.GetProperty("tool_call_id").GetString() == toolCallId)
            .GetProperty("content").GetString()!;

    // ── seeded history ────────────────────────────────────────────────────────

    /// <summary>A conversation of this test's user with the given rows, oldest first, as a node that wrote them would hold it.</summary>
    protected async Task<Guid> SeedAsync(params ChatMessage[] rows)
    {
        using var scope = Factory.Services.CreateScope();
        var sp = scope.ServiceProvider;
        var session = sp.GetRequiredService<SessionService>();
        var conversationId = Guid.NewGuid();
        var start = DateTime.UtcNow.AddMinutes(-10);
        await sp.GetRequiredService<ChatConversationRepository>().CreateAsync(new ChatConversation
        {
            Id = conversationId, UserId = UserId, Title = "seeded", CreatedAt = start, UpdatedAt = start,
        });
        var messages = sp.GetRequiredService<ChatMessageRepository>();
        for (var i = 0; i < rows.Length; i++)
        {
            rows[i].ConversationId = conversationId;
            rows[i].CreatedAt = start.AddSeconds(i);
            await messages.CreateAsync(rows[i], session);
        }
        return conversationId;
    }

    protected static ChatMessage Row(string role, string? content, string? toolCallId = null, params (string Id, string Tool)[] calls) => new()
    {
        Id = Guid.NewGuid(), Role = role, ContentText = content, ToolCallId = toolCallId,
        ToolCallsJson = calls.Length == 0 ? null : JsonSerializer.Serialize(calls.Select(c => new ChatToolCall
        {
            Id = c.Id, Type = "function", Function = new ChatToolCallFunction { Name = c.Tool, Arguments = "{}" },
        }).ToList()),
    };
}
