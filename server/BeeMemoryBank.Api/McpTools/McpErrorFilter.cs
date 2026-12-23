using System.Text.Json;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace BeeMemoryBank.Api.McpTools;

/// <summary>
/// Marks a tool answer that says something did not happen as <c>isError</c>, so a client does not read it as a success. The tools word
/// such answers one way ("Error: ...", "Access denied: ..."); <c>bee_continue</c>, whose answer is a piece of another, uses a JSON
/// object with only an <c>error</c>.
/// </summary>
internal static class McpErrorFilter
{
    public static McpRequestHandler<CallToolRequestParams, CallToolResult> Mark(McpRequestHandler<CallToolRequestParams, CallToolResult> next) =>
        async (request, cancellationToken) =>
        {
            var result = await next(request, cancellationToken);
            if (result.Content.FirstOrDefault() is TextContentBlock { Text: var text } && IsError(request.Params?.Name, text))
                result.IsError = true;
            return result;
        };

    internal static bool IsError(string? tool, string text)
    {
        if (tool != "bee_continue")
            return text.StartsWith("Error:", StringComparison.Ordinal) || text.StartsWith("Access denied:", StringComparison.Ordinal);

        if (!text.StartsWith("{\"error\":", StringComparison.Ordinal)) return false;
        try
        {
            using var doc = JsonDocument.Parse(text);
            return doc.RootElement.EnumerateObject().Count() == 1;
        }
        catch (JsonException)
        {
            return false;
        }
    }
}
