using System.Text;
using System.Text.Json;
using BeeMemoryBank.Api.Models;

namespace BeeMemoryBank.Api.Services;

/// <summary>
/// Puts a conversation into the shape every provider accepts, once, before any protocol client sees it. A stored conversation can hold
/// anything a person or a broken connection left behind: a write that was never approved, a message typed instead of Allow, a note between
/// a call and its answer, an approval that came after the talk had moved on, tool answers of many megabytes.
///
/// <list type="bullet">
/// <item>Every tool call is followed directly by its answers: the real ones where they exist (matched by id to the turn that asked, in the
/// order they were given, wherever they were stored), then a "not run" answer for each call that has none. A second answer to one call is
/// dropped; an answer to no call becomes a note.</item>
/// <item>Whatever stood between a call and its answers follows the answers.</item>
/// <item>A tool answer is at most <see cref="ChatToolLimits.MaxAnswerBytes"/>, and the answers of earlier turns share
/// <see cref="ChatToolLimits.HistoryAnswersBytes"/>, newest first. The answers of the last turn that asked, and the newest answer
/// wherever its call is, are never dropped.</item>
/// </list>
///
/// Assistant turns themselves (their text, calls and provider state: thinking blocks, thought signatures) are not touched. The input is not
/// modified.
/// </summary>
internal static class ChatConversationNormalizer
{
    /// <summary>The answer given to a call that never ran.</summary>
    public const string NotRunAnswer = "{\"error\":\"This tool call was not run.\"}";

    private const string DroppedAnswer =
        "{\"truncated\":true,\"notice\":\"This earlier tool answer was dropped to save space; call the tool again if you need it.\"}";

    private const string LateAnswerNote = "[An earlier tool call has been answered just now; its result is above. Tell the user how it went.]";

    private const int ShortenedPreviewBytes = 8 * 1024;

    private sealed class Call(string id)
    {
        public string Id { get; } = id;
        public int? Answer { get; set; }
    }

    public static List<ChatToolMessage> Prepare(IReadOnlyList<ChatToolMessage> history)
    {
        var turns = new Dictionary<int, List<Call>>();
        var used = new HashSet<int>();   // tool messages placed behind their call, or dropped as a second answer
        for (var i = 0; i < history.Count; i++)
        {
            var m = history[i];
            if (m.Role == "assistant" && m.ToolCalls is { Count: > 0 })
            {
                turns[i] = m.ToolCalls.Select(c => new Call(c.Id ?? "")).ToList();
            }
            else if (m.Role == "tool")
            {
                // The latest turn before this answer that still waits for this id (a provider may repeat ids between turns).
                var id = m.ToolCallId ?? "";
                var call = turns.OrderByDescending(t => t.Key).SelectMany(t => t.Value).FirstOrDefault(c => c.Id == id && c.Answer is null);
                if (call is not null)
                {
                    call.Answer = i;
                    used.Add(i);
                }
                else if (turns.Values.Any(calls => calls.Any(c => c.Id == id)))
                {
                    used.Add(i);
                }
            }
        }

        var result = new List<ChatToolMessage>(history.Count);
        var lastTurnAnswers = new HashSet<ChatToolMessage>(ReferenceEqualityComparer.Instance);
        ChatToolMessage? newest = null;   // the answer the history ends with: what this request is about, wherever its call is
        for (var i = 0; i < history.Count; i++)
        {
            var m = history[i];
            if (turns.TryGetValue(i, out var calls))
            {
                result.Add(m);
                lastTurnAnswers.Clear();
                foreach (var call in calls.Where(c => c.Answer is not null).OrderBy(c => c.Answer))
                    AddAnswer(history[call.Answer!.Value], call.Id);
                foreach (var call in calls.Where(c => c.Answer is null))
                    AddAnswer(new ChatToolMessage { Role = "tool", Content = NotRunAnswer, NotRun = true }, call.Id);
            }
            else if (m.Role == "tool")
            {
                if (!used.Contains(i))
                    result.Add(new ChatToolMessage { Role = "user", Content = "[Result of an earlier tool call]\n" + Capped(m.Content) });
            }
            else if (m.Role == "assistant")
            {
                // No calls: an empty list or an empty turn is refused by the providers.
                if (!string.IsNullOrEmpty(m.Content))
                    result.Add(m.ToolCalls is null ? m : new ChatToolMessage { Role = m.Role, Content = m.Content, ProviderState = m.ProviderState });
            }
            else
            {
                result.Add(m);
            }
        }

        DropOldAnswers(result, lastTurnAnswers, newest);
        if (MovedBackPastLaterTalk(history, turns))
            result.Add(new ChatToolMessage { Role = "user", Content = LateAnswerNote });
        return result;

        void AddAnswer(ChatToolMessage answer, string id)
        {
            var copy = new ChatToolMessage { Role = "tool", ToolCallId = id, Content = Capped(answer.Content), NotRun = answer.NotRun };
            result.Add(copy);
            lastTurnAnswers.Add(copy);
            if (ReferenceEquals(answer, history[^1])) newest = copy;
        }
    }

    // The newest message is the answer to a call after which the conversation already went on (an Allow that came late): moved back to its
    // call, it would leave the request ending with nothing to answer.
    private static bool MovedBackPastLaterTalk(IReadOnlyList<ChatToolMessage> history, Dictionary<int, List<Call>> turns)
    {
        if (history.Count == 0) return false;
        var last = history.Count - 1;
        foreach (var (turn, calls) in turns)
            if (calls.Any(c => c.Answer == last))
                return history.Skip(turn + 1).Take(last - turn - 1).Any(x => x.Role is "user" or "assistant");
        return false;
    }

    private static void DropOldAnswers(List<ChatToolMessage> messages, HashSet<ChatToolMessage> keep, ChatToolMessage? newest)
    {
        long spent = 0;
        for (var i = messages.Count - 1; i >= 0; i--)
        {
            var m = messages[i];
            if (m.Role != "tool") continue;
            spent += Encoding.UTF8.GetByteCount(m.Content ?? "");
            if (spent > ChatToolLimits.HistoryAnswersBytes && !keep.Contains(m) && !ReferenceEquals(m, newest))
                m.Content = DroppedAnswer;
        }
    }

    // An answer stored by an earlier release can be megabytes: what is left of it is valid JSON that says so.
    private static string? Capped(string? content)
    {
        if (content is null || Encoding.UTF8.GetByteCount(content) <= ChatToolLimits.MaxAnswerBytes) return content;
        return JsonSerializer.Serialize(new
        {
            truncated = true,
            notice = "This earlier tool answer was shortened to save space; call the tool again (narrow the path or set a limit) for the rest.",
            preview = ChatToolLimits.StartOf(content, ShortenedPreviewBytes),
        }, ChatToolLimits.Json);
    }
}
