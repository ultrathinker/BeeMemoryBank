using System.ComponentModel;
using System.Reflection;
using System.Text.Json;
using BeeMemoryBank.Api.Helpers;
using BeeMemoryBank.Api.McpTools;
using BeeMemoryBank.Api.Services;
using BeeMemoryBank.Core.Interfaces;
using BeeMemoryBank.Core.Models;
using BeeMemoryBank.Core.Services;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol.Server;

namespace BeeMemoryBank.Integration.Tests;

/// <summary>
/// Completeness/parity guard for the two independent AI tool surfaces (MCP under
/// server/BeeMemoryBank.Api/McpTools/, native chat via ChatToolDispatcher). Both declare the SAME
/// tool names separately — MCP via [McpServerTool] + reflected C# parameters, chat via a
/// hand-built JSON-Schema in ChatToolDispatcher.ToolDefinitions — and nothing before this test
/// stopped the two declarations from drifting apart (different parameter names, different
/// required-ness, a parameter added to one side and not the other).
///
/// <para>Follows the completeness-checking style of McpToolRegistryTests: an explicit curated set
/// (<see cref="SharedToolMcpType"/>) names every tool this test knows to be shared, and a separate
/// test (<see cref="SharedToolSet_MatchesTheToolsActuallyPresentOnBothSurfaces"/>) asserts that set
/// is exactly the actual overlap — so a NEW tool exposed on both surfaces must be added here (and
/// diffed) rather than silently passing unchecked.</para>
/// </summary>
public class ChatMcpToolContractParityTests
{
    private enum ParamKind { String, Bool, Int, Guid, StringArray, Other }

    private sealed record NormalizedParam(string Name, ParamKind Kind, bool Required);

    // Every MCP tool name exposed to BOTH surfaces, and the MCP class it is declared on. This is
    // the curated list Step 3 requires: a tool newly exposed on both surfaces must be added here.
    private static readonly Dictionary<string, Type> SharedToolMcpType = new(StringComparer.Ordinal)
    {
        ["bee_search"] = typeof(BeeSearchTools),
        ["bee_list_articles"] = typeof(BeeReadTools),
        ["bee_get_tree"] = typeof(BeeReadTools),
        ["bee_get_article"] = typeof(BeeReadTools),
        ["bee_search_content"] = typeof(BeeSearchTools),
        ["bee_save_article"] = typeof(BeeWriteTools),
        ["bee_update_article"] = typeof(BeeWriteTools),
        ["bee_append_to_article"] = typeof(BeeWriteTools),
        ["bee_replace_in_article"] = typeof(BeeWriteTools),
        ["bee_delete_article"] = typeof(BeeWriteTools),
    };

    // Parameters one surface has and the other deliberately does not, curated explicitly so any OTHER (undocumented) name, type or
    // required-ness drift fails ParameterContract_MatchesBetweenMcpAndChat below. MCP only: 'updatedAfter' (an agent asking for what
    // changed since its last call) and 'requestId' (an agent repeating a write after a timeout; the chat runs a write once, on Allow).
    private static readonly Dictionary<string, string[]> KnownMcpOnlyExtraParams = new(StringComparer.Ordinal)
    {
        ["bee_list_articles"] = ["updatedAfter"],
        ["bee_save_article"] = ["requestId"],
        ["bee_append_to_article"] = ["requestId"],
    };

    // Chat only: 'offset' continues a long body. MCP continues any long answer with bee_continue, which the chat does not have.
    private static readonly Dictionary<string, string[]> KnownChatOnlyExtraParams = new(StringComparer.Ordinal)
    {
        ["bee_get_article"] = ["offset"],
    };

    public static IEnumerable<object[]> SharedToolNames() =>
        SharedToolMcpType.Keys.Select(k => new object[] { k });

    [Theory]
    [MemberData(nameof(SharedToolNames))]
    public void ParameterContract_MatchesBetweenMcpAndChat(string toolName)
    {
        var mcpParams = GetMcpParams(SharedToolMcpType[toolName], toolName);
        var chatParams = GetChatParams(toolName);
        var allowedExtra = KnownMcpOnlyExtraParams.GetValueOrDefault(toolName, []);

        foreach (var extra in allowedExtra)
            mcpParams.Should().ContainKey(extra, $"{toolName} is documented here to carry an MCP-only '{extra}' param");

        var mcpCore = mcpParams
            .Where(kv => !allowedExtra.Contains(kv.Key))
            .ToDictionary(kv => kv.Key, kv => kv.Value, StringComparer.Ordinal);

        foreach (var extra in KnownChatOnlyExtraParams.GetValueOrDefault(toolName, []))
            chatParams.Remove(extra).Should().BeTrue($"{toolName} is documented here to carry a chat-only '{extra}' param");

        mcpCore.Keys.Should().BeEquivalentTo(chatParams.Keys,
            $"{toolName}'s parameter NAMES must match between MCP and chat (aside from the documented MCP-only extras) " +
            "-- if this fails, either a parameter was added to only one surface, or KnownMcpOnlyExtraParams needs updating");

        foreach (var (name, mcpParam) in mcpCore)
        {
            var chatParam = chatParams[name];
            chatParam.Kind.Should().Be(mcpParam.Kind, $"{toolName}.{name}'s TYPE must match between MCP and chat");
            chatParam.Required.Should().Be(mcpParam.Required, $"{toolName}.{name}'s REQUIRED-NESS must match between MCP and chat");
        }
    }

    [Fact]
    public void SharedToolSet_MatchesTheToolsActuallyPresentOnBothSurfaces()
    {
        var mcpNames = AllMcpToolNames();
        var chatNames = ChatToolDispatcher.ToolDefinitions.Select(d => d.Function.Name).ToHashSet(StringComparer.Ordinal);
        var actualOverlap = new HashSet<string>(mcpNames.Intersect(chatNames), StringComparer.Ordinal);

        actualOverlap.Should().BeEquivalentTo(SharedToolMcpType.Keys,
            "a tool newly exposed on BOTH surfaces (or one removed from one of them) must be added to " +
            "(or removed from) SharedToolMcpType in this file so its parameter contract gets diffed too");
    }

    // ── reflection helpers ──────────────────────────────────────────────────

    private static Dictionary<string, NormalizedParam> GetMcpParams(Type type, string mcpToolName)
    {
        var method = type
            .GetMethods(BindingFlags.Public | BindingFlags.Instance)
            .First(m => m.GetCustomAttribute<McpServerToolAttribute>()?.Name == mcpToolName);

        var dict = new Dictionary<string, NormalizedParam>(StringComparer.Ordinal);
        foreach (var p in method.GetParameters())
        {
            // Mirrors McpToolRegistry's own convention: a parameter without [Description] is not
            // part of the tool's declared schema (DI-injected services carry none).
            if (p.GetCustomAttribute<DescriptionAttribute>() == null) continue;
            dict[p.Name!] = new NormalizedParam(p.Name!, NormalizeClrType(p.ParameterType), !p.HasDefaultValue);
        }
        return dict;
    }

    private static ParamKind NormalizeClrType(Type t)
    {
        var u = Nullable.GetUnderlyingType(t) ?? t;
        if (u == typeof(Guid)) return ParamKind.Guid;
        if (u == typeof(string)) return ParamKind.String;
        if (u == typeof(bool)) return ParamKind.Bool;
        if (u == typeof(int) || u == typeof(long)) return ParamKind.Int;
        if (typeof(System.Collections.IEnumerable).IsAssignableFrom(u) && u != typeof(string)) return ParamKind.StringArray;
        return ParamKind.Other;
    }

    private static Dictionary<string, NormalizedParam> GetChatParams(string toolName)
    {
        var def = ChatToolDispatcher.ToolDefinitions.First(d => d.Function.Name == toolName);
        var schema = def.Function.Parameters;

        var required = new HashSet<string>(StringComparer.Ordinal);
        if (schema.TryGetProperty("required", out var reqEl) && reqEl.ValueKind == JsonValueKind.Array)
            foreach (var r in reqEl.EnumerateArray())
                required.Add(r.GetString()!);

        var dict = new Dictionary<string, NormalizedParam>(StringComparer.Ordinal);
        foreach (var prop in schema.GetProperty("properties").EnumerateObject())
        {
            var jsonType = prop.Value.GetProperty("type").GetString();
            var kind = jsonType switch
            {
                "string" => prop.Value.TryGetProperty("format", out var f) && f.GetString() == "uuid"
                    ? ParamKind.Guid
                    : ParamKind.String,
                "boolean" => ParamKind.Bool,
                "integer" => ParamKind.Int,
                // Every array param declared in ChatToolDispatcher.ToolDefinitions is array-of-string
                // (tags) -- see BuildToolDefinitions' P() helper, which only ever sets itemsType:"string".
                "array" => ParamKind.StringArray,
                _ => ParamKind.Other
            };
            dict[prop.Name] = new NormalizedParam(prop.Name, kind, required.Contains(prop.Name));
        }
        return dict;
    }

    /// <summary>Every MCP tool name in the assembly, found the same way McpToolRegistryTests does
    /// (a full [McpServerTool] scan, not a hardcoded class list) so a new tool CLASS cannot be
    /// invisible to this test.</summary>
    private static HashSet<string> AllMcpToolNames()
    {
        var assembly = typeof(BeeSearchTools).Assembly;
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var type in assembly.GetTypes())
        {
            foreach (var method in type.GetMethods(BindingFlags.Public | BindingFlags.Instance))
            {
                var attr = method.GetCustomAttribute<McpServerToolAttribute>();
                if (attr == null) continue;
                names.Add(string.IsNullOrWhiteSpace(attr.Name) ? method.Name : attr.Name!);
            }
        }
        names.Should().NotBeEmpty("the [McpServerTool] scan must actually find the MCP tools");
        return names;
    }
}

/// <summary>
/// Pure-logic tests for <see cref="ChatToolDispatcher.RequiresUnlockedSessionForCall"/> — the
/// predicate that replaced ChatToolDispatcher's old blanket "every write tool needs an unlocked
/// session" gate. That blanket gate over-blocked two calls MCP's own
/// [RequiresUnlockedSession] classification (McpToolRegistryTests' DeliberatelyUnguarded set)
/// deliberately allows while locked: a metadata-only bee_update_article (no content -- never
/// touches the encrypted body) and any bee_delete_article (a soft-delete only flips a status
/// column). No database needed -- this only exercises the classification logic itself.
/// </summary>
public class ChatWriteToolLockGateUnitTests
{
    private static readonly McpToolRegistry Registry = new(new[]
    {
        typeof(BeeSearchTools),
        typeof(BeeReadTools),
        typeof(BeeWriteTools),
        typeof(BeeSessionTools),
        typeof(BeeUploadTools),
        typeof(BeeAuditTools),
        typeof(BeeConceptTools)
    });

    private static JsonElement Args(object obj) =>
        JsonDocument.Parse(JsonSerializer.Serialize(obj)).RootElement;

    [Fact]
    public void UpdateArticle_WithContent_RequiresUnlockedSession()
    {
        ChatToolDispatcher.RequiresUnlockedSessionForCall(
            "bee_update_article", Args(new { id = Guid.NewGuid().ToString(), content = "new body" }), Registry)
            .Should().BeTrue();
    }

    [Fact]
    public void UpdateArticle_TitleOnly_StillRequiresUnlockedSession()
    {
        // Re-encrypts nothing, but still logs a signed event — and signing needs the master DEK.
        ChatToolDispatcher.RequiresUnlockedSessionForCall(
            "bee_update_article", Args(new { id = Guid.NewGuid().ToString(), title = "New Title" }), Registry)
            .Should().BeTrue();
    }

    [Fact]
    public void DeleteArticle_StillRequiresUnlockedSession()
    {
        ChatToolDispatcher.RequiresUnlockedSessionForCall(
            "bee_delete_article", Args(new { id = Guid.NewGuid().ToString(), confirm = true }), Registry)
            .Should().BeTrue();
    }

    [Theory]
    [InlineData("bee_save_article")]
    [InlineData("bee_append_to_article")]
    [InlineData("bee_replace_in_article")]
    public void UnconditionalWriteTools_AlwaysRequireUnlockedSession_MatchingMcpClassification(string toolName)
    {
        // These three read straight from McpToolRegistry's own [RequiresUnlockedSession]
        // classification -- pin that classification is actually True for all of them, so this
        // test fails loudly if a future edit ever removes the attribute from one on the MCP side
        // without anyone noticing the chat gate silently followed it down.
        Registry.Get(toolName)!.RequiresUnlockedSession.Should().BeTrue();

        ChatToolDispatcher.RequiresUnlockedSessionForCall(toolName, default, Registry)
            .Should().BeTrue();
    }

    [Fact]
    public void UnknownTool_DefaultsToRequiringUnlockedSession()
    {
        // bee_insert_image_into_article has no MCP counterpart at all (chat-only), so it falls
        // through to the fail-safe default -- it always touches the encrypted body, so the
        // fail-safe must be "true", not "false".
        ChatToolDispatcher.RequiresUnlockedSessionForCall("bee_insert_image_into_article", default, Registry)
            .Should().BeTrue();
    }
}

/// <summary>
/// The same call through MCP and through the built-in chat does the same thing to the bank and ends the same way: the two share each
/// tool's body, and only word and bound the answer differently.
/// </summary>
public class ChatMcpToolBehaviourParityTests : IAsyncLifetime
{
    private const string Password = "toolBehaviourParityPassword";
    private readonly BmbWebApplicationFactory _factory = new();
    private IServiceScope _scope = null!;
    private ArticleService _articles = null!;

    public async Task InitializeAsync()
    {
        _factory.CreateClient().Dispose();
        await _factory.InitializeNodeAsync(password: Password);
        (await _factory.Services.GetRequiredService<SessionService>().UnlockAsync(Password)).Should().BeTrue();
        _scope = _factory.Services.CreateScope();
        _articles = _scope.ServiceProvider.GetRequiredService<ArticleService>();
    }

    public Task DisposeAsync()
    {
        _scope.Dispose();
        _factory.Dispose();
        return Task.CompletedTask;
    }

    private Task<string> Mcp<T>(string tool, params (string Name, object? Value)[] args) where T : notnull =>
        McpToolInvoker.CallTextAsync(ActivatorUtilities.CreateInstance<T>(_scope.ServiceProvider), tool, args);

    private async Task<string> Chat(string tool, object args)
    {
        var ctx = new DefaultHttpContext();
        ctx.Items[ChatToolDispatcher.ChatWriteExecItemsKey] = true;
        ctx.Items["CallerIdentity"] = new CallerIdentity(null, null, null, true);
        var dispatcher = _scope.ServiceProvider.GetRequiredService<ChatToolDispatcher>();
        return (await dispatcher.InvokeAsync(tool, JsonSerializer.SerializeToElement(args), ctx)).Json;
    }

    private static JsonElement Parse(string json) => JsonDocument.Parse(json).RootElement.Clone();

    private static List<string> Ids(JsonElement articles) => articles.EnumerateArray().Select(a => a.GetProperty("id").GetString()!).ToList();

    [Fact]
    public async Task TheReads_GiveTheSameArticles()
    {
        for (var i = 0; i < 3; i++) await _articles.CreateAsync($"Orchard {i}", "/Parity/Sub", ["fruit"], "body " + i);
        var one = (await _articles.ListAsync("/Parity"))[0].Id;

        var mcpSearch = Parse(await Mcp<BeeSearchTools>("bee_search", ("keywords", "Orchard")));
        var chatSearch = Parse(await Chat("bee_search", new { keywords = "Orchard" }));
        Ids(chatSearch.GetProperty("articles")).Should().Equal(Ids(mcpSearch.GetProperty("articles"))).And.HaveCount(3);
        chatSearch.GetProperty("total").GetInt32().Should().Be(mcpSearch.GetProperty("total").GetInt32());

        var mcpList = Parse(await Mcp<BeeReadTools>("bee_list_articles", ("treePath", "/Parity")));
        var chatList = Parse(await Chat("bee_list_articles", new { treePath = "/Parity" }));
        Ids(chatList.GetProperty("articles")).Should().Equal(Ids(mcpList));

        var mcpTree = Parse(await Mcp<BeeReadTools>("bee_get_tree", ("path", "/Parity"), ("depth", null), ("limit", null), ("offset", 0)));
        var chatTree = Parse(await Chat("bee_get_tree", new { path = "/Parity" }));
        static List<string> Shape(JsonElement tree) => tree.GetProperty("paths").EnumerateArray()
            .Select(p => p.GetProperty("path").GetString() + ":" + string.Join(",", Ids(p.GetProperty("articles")))).ToList();
        Shape(chatTree).Should().Equal(Shape(mcpTree));

        var mcpOne = Parse(await Mcp<BeeReadTools>("bee_get_article", ("id", one)));
        var chatOne = Parse(await Chat("bee_get_article", new { id = one }));
        chatOne.EnumerateObject().Select(p => p.Name).Should().Equal(mcpOne.EnumerateObject().Select(p => p.Name));
        chatOne.GetProperty("content").GetString().Should().Be(mcpOne.GetProperty("content").GetString());
        chatOne.GetProperty("version").GetString().Should().Be(mcpOne.GetProperty("version").GetString());
    }

    [Theory]
    [InlineData("missing", "not found")]
    [InlineData("readonly", "read-only")]
    [InlineData("restricted", "not found")]
    [InlineData("stale", "was changed after you read it")]
    [InlineData("count", "found 2")]
    public async Task AWriteRefusedOnOneSurface_IsRefusedOnTheOther_ForTheSameReason(string scenario, string reason)
    {
        var article = await _articles.CreateAsync("Refused", "/Parity", [], "bee bee");
        var version = ArticleVersionToken.Of((await _articles.GetMetadataAsync(article.Id))!);
        await _articles.AppendAsync(article.Id, "later");
        var id = scenario == "missing" ? Guid.NewGuid() : article.Id;
        var scopeHolder = _scope.ServiceProvider.GetRequiredService<CallerScopeHolder>();
        if (scenario is "readonly" or "restricted")
            scopeHolder.Scope = new HttpCallerScope(isSuperadmin: false,
                denyPaths: scenario == "restricted" ? ["/Parity"] : [], allowPaths: [],
                readOnlyPaths: scenario == "readonly" ? ["/Parity"] : []);

        var expectedVersion = scenario == "stale" ? version : null;
        var expectedCount = scenario == "count" ? 1 : (int?)null;
        var mcp = await Mcp<BeeWriteTools>("bee_replace_in_article",
            ("id", id), ("search", "bee"), ("replace", "wasp"), ("expectedVersion", expectedVersion), ("expectedCount", expectedCount));
        var chat = Parse(await Chat("bee_replace_in_article",
            new { id, search = "bee", replace = "wasp", expectedVersion, expectedCount }));

        mcp.Should().Contain(reason);
        chat.GetProperty("error").GetString().Should().Contain(reason);
        scopeHolder.Scope = SystemCallerScope.Instance;
        (await _articles.GetContentAsync(article.Id)).Should().Be("bee bee\n\nlater");
    }

    [Fact]
    public async Task ASave_AndAnAppend_LeaveTheSameArticle()
    {
        await Mcp<BeeWriteTools>("bee_save_article", ("title", "Twin"), ("treePath", "/ViaMcp"), ("content", "text"), ("tags", new List<string> { "a" }));
        await Chat("bee_save_article", new { title = "Twin", treePath = "/ViaChat", content = "text", tags = new[] { "a" } });
        var viaMcp = (await _articles.ListAsync("/ViaMcp")).Single();
        var viaChat = (await _articles.ListAsync("/ViaChat")).Single();

        await Mcp<BeeWriteTools>("bee_append_to_article", ("id", viaMcp.Id), ("text", "more"));
        await Chat("bee_append_to_article", new { id = viaChat.Id, text = "more" });

        (await _articles.GetContentAsync(viaChat.Id)).Should().Be(await _articles.GetContentAsync(viaMcp.Id)).And.Be("text\n\nmore");
        var tags = _scope.ServiceProvider.GetRequiredService<IConceptTagRepository>();
        (await tags.GetByArticleIdAsync(viaChat.Id)).Should().Equal(await tags.GetByArticleIdAsync(viaMcp.Id));
    }
}
