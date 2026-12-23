using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using BeeMemoryBank.Core.Services;
using Microsoft.Extensions.DependencyInjection;

namespace BeeMemoryBank.Integration.Tests;

/// <summary>
/// What an agent gets over the real <c>/mcp</c>: an error says it is one, JSON carries no indentation, a search says how much there is, a
/// repeated write with the same requestId writes once, a replacement can say how many matches it expects, and the pieces of
/// <c>bee_continue</c> add up to exactly the answer they were cut from.
/// </summary>
public class McpAnswerShapeTests : IAsyncLifetime
{
    private const string Password = "mcpAnswerShapePassword";
    private readonly BmbWebApplicationFactory _factory = new();
    private HttpClient _client = null!;
    private string _session = null!;
    private int _id = 1;

    public async Task InitializeAsync()
    {
        _client = _factory.CreateClient();
        await _factory.InitializeNodeAsync(password: Password);
        (await _client.PostAsJsonAsync("/api/session/unlock", new { password = Password })).EnsureSuccessStatusCode();
        _client.DefaultRequestHeaders.Add("X-User-Id", "1");

        using var init = await PostAsync(new
        {
            jsonrpc = "2.0", id = 1, method = "initialize",
            @params = new { protocolVersion = "2025-03-26", capabilities = new { }, clientInfo = new { name = "shape-tests", version = "1" } },
        });
        init.EnsureSuccessStatusCode();
        _session = init.Headers.GetValues("Mcp-Session-Id").First();
        (await PostAsync(new { jsonrpc = "2.0", method = "notifications/initialized" })).EnsureSuccessStatusCode();
    }

    public Task DisposeAsync()
    {
        _client.Dispose();
        _factory.Dispose();
        return Task.CompletedTask;
    }

    private async Task<HttpResponseMessage> PostAsync(object payload)
    {
        var req = new HttpRequestMessage(HttpMethod.Post, "/mcp")
        {
            Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json"),
        };
        req.Headers.TryAddWithoutValidation("Accept", "application/json, text/event-stream");
        if (_session != null) req.Headers.TryAddWithoutValidation("Mcp-Session-Id", _session);
        return await _client.SendAsync(req);
    }

    private async Task<(string Text, bool IsError)> CallAsync(string tool, object arguments)
    {
        using var resp = await PostAsync(new { jsonrpc = "2.0", id = ++_id, method = "tools/call", @params = new { name = tool, arguments } });
        resp.EnsureSuccessStatusCode();
        var body = await resp.Content.ReadAsStringAsync();
        if (resp.Content.Headers.ContentType?.MediaType == "text/event-stream")
            body = body.Split('\n').First(l => l.StartsWith("data:", StringComparison.Ordinal))[5..].Trim();
        var result = JsonDocument.Parse(body).RootElement.GetProperty("result");
        return (result.GetProperty("content")[0].GetProperty("text").GetString()!,
            result.TryGetProperty("isError", out var e) && e.ValueKind == JsonValueKind.True);
    }

    private async Task<Guid> NoteAsync(string title, string content)
    {
        using var scope = _factory.Services.CreateScope();
        return (await scope.ServiceProvider.GetRequiredService<ArticleService>().CreateAsync(title, "/Mcp", [], content)).Id;
    }

    private async Task<string> ContentAsync(Guid id)
    {
        using var scope = _factory.Services.CreateScope();
        return await scope.ServiceProvider.GetRequiredService<ArticleService>().GetContentAsync(id);
    }

    private async Task<int> CountAsync()
    {
        using var scope = _factory.Services.CreateScope();
        return await scope.ServiceProvider.GetRequiredService<ArticleService>().CountAsync("/Mcp");
    }

    [Fact]
    public async Task AnErrorIsMarkedAsOne()
    {
        var id = await NoteAsync("Marked", "text");

        foreach (var (tool, args) in new (string, object)[]
        {
            ("bee_get_article", new { id = Guid.NewGuid() }),
            ("bee_search", new { keywords = " " }),
            ("bee_replace_in_article", new { id, search = "text", replace = "text" }),
            ("bee_continue", new { guid = Guid.NewGuid().ToString("N"), offset = 0 }),
            ("bee_set_max_tokens", new { maxTokens = 1 }),
        })
        {
            var (text, isError) = await CallAsync(tool, args);
            isError.Should().BeTrue($"{tool}: {text}");
        }

        (await CallAsync("bee_get_article", new { id })).IsError.Should().BeFalse();
        (await CallAsync("bee_delete_article", new { id })).IsError.Should().BeFalse("a dry-run warning is not an error");
    }

    [Fact]
    public async Task JsonAnswersCarryNoIndentation()
    {
        var id = await NoteAsync("Compact", "text");

        foreach (var (tool, args) in new (string, object)[]
        {
            ("bee_get_article", new { id }), ("bee_list_articles", new { }), ("bee_get_tree", new { }),
            ("bee_search", new { keywords = "Compact" }), ("bee_list_tags", new { }), ("bee_get_log", new { }),
        })
        {
            var (text, _) = await CallAsync(tool, args);
            text.Should().NotContain("\n", tool);
        }
    }

    [Theory]
    [InlineData("bee_search")]
    [InlineData("bee_search_content")]
    public async Task ASearchSaysHowMuchThereIs(string tool)
    {
        for (var i = 0; i < 4; i++) await NoteAsync($"Meadow {i}", "text");

        var (text, _) = await CallAsync(tool, new { keywords = "Meadow", limit = 3 });

        var json = JsonDocument.Parse(text).RootElement;
        json.GetProperty("total").GetInt32().Should().BeGreaterThanOrEqualTo(4);
        json.GetProperty("limit").GetInt32().Should().Be(3);
        json.GetProperty("articles").GetArrayLength().Should().Be(3);
        json.TryGetProperty("folders", out _).Should().BeTrue();
    }

    [Fact]
    public async Task ARepeatedSaveWithTheSameRequestId_CreatesOneArticle_AndAnswersTheSame()
    {
        var args = new { title = "Once", treePath = "/Mcp", content = "text", requestId = "r-1" };

        var first = await CallAsync("bee_save_article", args);
        var again = await CallAsync("bee_save_article", args);

        again.Should().Be(first);
        (await CountAsync()).Should().Be(1);
    }

    [Fact]
    public async Task ARepeatedAppendWithTheSameRequestId_AppendsOnce()
    {
        var id = await NoteAsync("Log", "start");
        var args = new { id, text = "entry", requestId = "a-1" };

        var first = await CallAsync("bee_append_to_article", args);
        var again = await CallAsync("bee_append_to_article", args);

        again.Should().Be(first);
        (await ContentAsync(id)).Should().Be("start\n\nentry");
    }

    [Fact]
    public async Task ARequestIdReusedForSomethingElse_IsRefused()
    {
        var id = await NoteAsync("Log", "start");
        await CallAsync("bee_append_to_article", new { id, text = "one", requestId = "x" });

        var (text, isError) = await CallAsync("bee_append_to_article", new { id, text = "two", requestId = "x" });

        isError.Should().BeTrue(text);
        text.Should().Contain("requestId");
        (await ContentAsync(id)).Should().Be("start\n\none");
    }

    [Fact]
    public async Task AReplaceThatExpectsAnotherNumberOfMatches_ChangesNothing()
    {
        var id = await NoteAsync("Counted", "bee bee");

        var (text, isError) = await CallAsync("bee_replace_in_article", new { id, search = "bee", replace = "wasp", expectedCount = 1 });

        isError.Should().BeTrue(text);
        text.Should().Contain("2");
        (await ContentAsync(id)).Should().Be("bee bee");

        (await CallAsync("bee_replace_in_article", new { id, search = "bee", replace = "wasp", expectedCount = 2 })).IsError.Should().BeFalse();
        (await ContentAsync(id)).Should().Be("wasp wasp");
    }

    [Fact]
    public async Task ThePiecesOfBeeContinue_AddUpToTheWholeAnswer_SpacesAndBlankLinesIncluded()
    {
        // Mostly spaces, so nearly every page boundary falls among them.
        var body = string.Concat(Enumerable.Range(0, 1_500).Select(i => $"w{i}{new string(' ', 30)}"));
        var id = await NoteAsync("Spaced", body);
        await CallAsync("bee_set_max_tokens", new { maxTokens = 1000 });

        var (first, _) = await CallAsync("bee_get_article", new { id });
        var envelope = JsonDocument.Parse(first).RootElement;
        var guid = envelope.GetProperty("guid").GetString();
        var whole = new StringBuilder();
        var offset = 0;
        for (var i = 0; i < 200; i++)
        {
            var (chunk, _) = await CallAsync("bee_continue", new { guid, offset });
            var cut = chunk.IndexOf("\n... [TRUNCATED]", StringComparison.Ordinal);
            if (cut < 0) { whole.Append(chunk); break; }
            whole.Append(chunk, 0, cut);
            offset = int.Parse(Regex.Match(chunk[cut..], @"offset: (\d+)").Groups[1].Value);
        }

        whole.Length.Should().Be(envelope.GetProperty("totalChars").GetInt32());
        JsonDocument.Parse(whole.ToString()).RootElement.GetProperty("content").GetString().Should().Be(body);
    }
}
