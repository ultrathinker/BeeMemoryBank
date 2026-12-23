using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace BeeMemoryBank.Api.Services;

/// <summary>How much of the model's context the chat's tool answers may take. Every round of a turn pays for them again.</summary>
internal static class ChatToolLimits
{
    /// <summary>One tool answer.</summary>
    public const int MaxAnswerBytes = 30 * 1024;

    /// <summary>All the tool answers of a conversation that go with a request (the last turn's own are kept beyond it).</summary>
    public const int HistoryAnswersBytes = 200 * 1024;

    public static readonly JsonSerializerOptions Json = new() { WriteIndented = false, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    public static int Bytes(string s) => Encoding.UTF8.GetByteCount(s);

    /// <summary>The longest beginning of <paramref name="s"/> of at most <paramref name="maxBytes"/> UTF-8 bytes, never half a character.</summary>
    public static string StartOf(string s, int maxBytes) => s[..McpTools.TokenEstimator.FindCharPositionForByteLimit(s, maxBytes)];
}
