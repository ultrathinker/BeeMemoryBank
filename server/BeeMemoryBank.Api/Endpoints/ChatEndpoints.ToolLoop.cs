using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using BeeMemoryBank.Api.Helpers;
using BeeMemoryBank.Api.Models;
using BeeMemoryBank.Api.Services;
using BeeMemoryBank.Api.Services.Providers;
using BeeMemoryBank.Core.Interfaces;
using BeeMemoryBank.Core.Models;
using BeeMemoryBank.Core.Services;
using BeeMemoryBank.Crypto;

namespace BeeMemoryBank.Api.Endpoints;

public static partial class ChatEndpoints
{
    // ── helpers ─────────────────────────────────────────────────────────────────

    // camelCase + relaxed-encoder JSON for the hand-written SSE payloads (JS-idiomatic on the wire,
    // and never double-escapes non-ASCII). Reused by the /stream frames and the conversation DTOs
    // that are read back with ReadFromJsonAsync in PATCH/POST handlers.
    private static readonly JsonSerializerOptions SseJsonOpts = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    // Friendly in-bubble label for a tool call so the UI can show "Searching your vault…" instead of
    // the raw function name. Falls back to a generic "Working…" for anything unexpected.
    private static string ToolLabel(string name) => name switch
    {
        "bee_search" => "Searching your vault…",
        "bee_search_content" => "Reading article bodies…",
        "bee_list_articles" => "Listing articles…",
        "bee_get_tree" => "Reading the tree…",
        "bee_get_article" => "Reading an article…",
        "bee_save_article" => "Preparing to create a note…",
        "bee_update_article" => "Preparing to update a note…",
        "bee_append_to_article" => "Preparing to append…",
        "bee_replace_in_article" => "Preparing to replace text…",
        "bee_delete_article" => "Preparing to delete a note…",
        "bee_insert_image_into_article" => "Preparing to insert an image…",
        "generate_image" => "Generating an image…",
        _ => "Working…"
    };

    // Appends a compact system message after a transcript message that has image attachments,
    // so the model can reference them by id in bee_insert_image_into_article. Ordinals are
    // per-message, in created_at order (matches the visual order in the UI). No-op when the list
    // is empty. The manifest message is in-memory only (never persisted to chat_message) and is
    // regenerated from chat_attachment on every request, so it survives confirm-resume and
    // conversation reopen with zero schema impact.
    private static void AppendAttachmentManifest(
        List<ChatToolMessage> msgs, List<ChatAttachment> atts)
    {
        if (atts.Count == 0) return;
        var lines = atts.Select((a, i) =>
            $"{i + 1}) attachmentId={a.Id} kind={a.Kind} mime={a.Mime}");
        msgs.Add(new ChatToolMessage
        {
            Role = "system",
            Content = "[Images attached to the previous message — use attachmentId with "
                    + "bee_insert_image_into_article to place one into an article]\n"
                    + string.Join("\n", lines)
        });
    }

    // First ~120 chars of the first user message → conversation title. This is
    // stored as-is, permanently, at conversation-creation time — the sidebar's own CSS ellipsis
    // (text-overflow:ellipsis) truncates it further for DISPLAY depending on the sidebar's current
    // width, but it can never show more than what's actually stored here, no matter how wide the
    // user drags the sidebar. 120 (up from an earlier 40) gives real room for that resizing to
    // reveal more text. Truncated on a grapheme-ish boundary (Substring is fine here; titles are
    // display-only).
    private static string TitleFromMessage(string message)
    {
        var trimmed = message.Trim();
        return trimmed.Length <= 120 ? trimmed : trimmed[..120] + "…";
    }

    // Best-effort persistence of a role="tool" result message: never let a chat.db write failure
    // abort the live SSE stream.
    private static async Task SafePersistToolMessage(ChatMessageRepository repo, ILogger logger,
        Guid conversationId, string toolCallId, string content, SessionService session)
    {
        try
        {
            await repo.CreateAsync(new ChatMessage
            {
                Id = Guid.NewGuid(),
                ConversationId = conversationId,
                Role = "tool",
                ContentText = content,
                ToolCallId = toolCallId,
                CreatedAt = DateTime.UtcNow
            }, session);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Failed to persist chat tool message");
        }
    }

    // ── shared streaming tool loop ─────────────────────────────────────────────

    /// <summary>Everything the shared tool loop needs. Both /stream (after appending+persisting the
    /// user message) and /confirm (after appending+persisting the tool result) build one of these and
    /// call <see cref="RunToolLoopAsync"/>. The continuation is streamed through <see cref="Sse"/>.</summary>
    private sealed record ChatLoopContext(
        HttpContext Ctx,
        ChatToolDispatcher Dispatcher,
        // Threaded through to every chat_message/chat_attachment repo call the loop makes — both
        // encrypt/decrypt under the master DEK. The caller has already checked
        // session.IsUnlocked before entering the loop (decrypting a provider key itself needs
        // the DEK), so this is always unlocked by the time the loop uses it.
        SessionService Session,
        ChatSettingsRepository Repo,
        ChatMessageRepository MsgRepo,
        ChatConversationRepository ConvoRepo,
        ChatAttachmentRepository AttachRepo,
        ILogger Logger,
        // The text model's chain (the default text model, then its fallbacks) and the routes prepared for it this turn.
        ChatRoutes Routes,
        string Model,
        // The effective image-generation model (null when none is configured); generate_image goes to its own provider.
        ChatModelRow? EffectiveImageGen,
        Guid ConversationId,
        List<ChatToolMessage> ConvoMessages,
        CancellationToken Ct,
        Func<string, object, Task> Sse,
        ChatDestructiveOpCounter DestructiveCounter,
        // The effective text model's context-window size (tokens), for the context-fill % metric.
        // Null when unset — ComputeContextFill returns null in that case.
        int? ContextWindow,
        // The conversation owner's user id — auto-approve-writes is per-user, so the loop
        // needs to know WHOSE setting to check, not just whether "someone" turned it on.
        int UserId);

    /// <summary>Computes the context-fill percentage (0–100) from prompt tokens vs the model's
    /// context window. Returns null when either value is missing or the window is invalid.</summary>
    private static int? ComputeContextFill(int? promptTokens, int? contextWindow)
        => promptTokens is int p && contextWindow is int w && w > 0
            ? Math.Clamp((int)Math.Round(p * 100.0 / w), 0, 100)
            : null;

    /// <summary>
    /// The streaming tool-call loop, shared by /stream and /confirm. Runs until ONE of:
    /// <list type="bullet">
    /// <item>The model answers with plain text (no tool calls) → persist + emit <c>done</c>.</item>
    /// <item>A WRITE tool call is emitted → emit <c>confirm_required</c> and PAUSE (return). The
    /// confirm endpoint resumes this loop after the user clicks Allow/Deny. Reads in the same batch
    /// before the write have already executed + been persisted.</item>
    /// <item>The per-resume iteration cap is reached → best-effort cap notice + <c>done</c>.</item>
    /// </list>
    /// Owns its own cancellation (no-op on client disconnect) and egress-error handling (error frame).
    /// The per-turn iteration cap is reused from the non-streaming loop; a write-paused turn
    /// can only resume via a human confirmation, so the cap resets per-resume and cannot
    /// spiral on its own.
    /// </summary>
    private static async Task RunToolLoopAsync(ChatLoopContext lc)
    {
        const int maxIterations = 25;
        // Per-turn metrics (persisted only on the final assistant message): wall-clock duration,
        // prompt tokens of the last reporting iteration (≈ context size at the final answer),
        // summed completion tokens across iterations, and how many tool calls were processed.
        var sw = System.Diagnostics.Stopwatch.StartNew();
        int? promptTokensLast = null;
        int? completionTokensTotal = null;
        int toolCallsCount = 0;
        try
        {
            for (int iteration = 0; iteration < maxIterations; iteration++)
            {
                lc.Ct.ThrowIfCancellationRequested();

                // The upstream streaming call goes through multi-key failover and the fallback chain. It
                // tries each available key of the model's provider in priority order, then the next model
                // of the chain; a pre-first-byte failure is recorded on that key and the next is tried. A
                // failure AFTER a delta has reached the client propagates here (no splicing) and is
                // surfaced as an event:error below.
                var (turn, answeredBy) = await StreamWithFailoverAsync(lc);

                // Accumulate per-iteration token usage. promptTokensLast ends up as the prompt size
                // of the last iteration that reported usage (the context size at the final answer);
                // completionTokensTotal sums output across iterations.
                if (turn.PromptTokens is int pt) promptTokensLast = pt;
                if (turn.CompletionTokens is int ctok) completionTokensTotal = (completionTokensTotal ?? 0) + ctok;

                // No tool calls → terminal answer. Persist + emit done.
                if (turn.ToolCalls is null || turn.ToolCalls.Count == 0)
                {
                    var finalContent = string.IsNullOrEmpty(turn.Content) ? "(no response)" : turn.Content;
                    if (turn.FinishReason == "length")
                        finalContent += "\n\n_(The answer was cut off: the model reached its output limit.)_";
                    var finalModel = turn.Model;
                    var finalProvider = answeredBy.ProviderName;
                    var contextWindow = answeredBy.Model.ContextWindow ?? lc.ContextWindow;
                    var messageId = Guid.NewGuid();
                    try
                    {
                        await lc.MsgRepo.CreateAsync(new ChatMessage
                        {
                            Id = messageId,
                            ConversationId = lc.ConversationId,
                            Role = "assistant",
                            ContentText = finalContent,
                            Model = finalModel,
                            Provider = finalProvider,
                            TokensIn = promptTokensLast,
                            TokensOut = completionTokensTotal,
                            ToolCallsCount = toolCallsCount,
                            DurationMs = sw.ElapsedMilliseconds,
                            CreatedAt = DateTime.UtcNow
                        }, lc.Session);
                        await lc.ConvoRepo.TouchAsync(lc.ConversationId);
                    }
                    catch (Exception ex) { lc.Logger.LogWarning(ex, "Failed to persist assistant message"); }

                    await lc.Sse("done", new {
                        content = finalContent, model = finalModel, provider = finalProvider, conversationId = lc.ConversationId, messageId,
                        promptTokens = promptTokensLast,
                        completionTokens = completionTokensTotal,
                        toolCallsCount,
                        durationMs = sw.ElapsedMilliseconds,
                        contextFillPercent = ComputeContextFill(promptTokensLast, contextWindow),
                        contextWindow,
                        createdAt = DateTime.UtcNow
                    });
                    return;
                }

                // Has tool calls → record the assistant tool-call turn (memory + persistence). A call id names one call of the
                // conversation: the confirm card and the stored answers go by it, and some providers repeat ids between turns.
                turn = WithOwnCallIds(turn, lc.ConvoMessages);
                var assistantToolCalls = turn.ToolCalls!.Select(tc => new ChatToolCall
                {
                    Id = tc.Id,
                    Type = "function",
                    Function = new ChatToolCallFunction { Name = tc.Name, Arguments = tc.ArgumentsJson }
                }).ToList();
                var toolCallsJson = JsonSerializer.Serialize(assistantToolCalls, SseJsonOpts);

                // The provider-opaque content of the turn (Anthropic's thinking blocks, Gemini's thought signatures) goes with it: the
                // next round, and /confirm from the stored row, send the turn back as the model wrote it; only the protocol client of the
                // same provider and model uses it (ProviderTurnState).
                lc.ConvoMessages.Add(new ChatToolMessage
                {
                    Role = "assistant",
                    Content = turn.Content,
                    ToolCalls = assistantToolCalls,
                    ProviderState = turn.ProviderState
                });
                var assistantMessageId = Guid.NewGuid();
                try
                {
                    await lc.MsgRepo.CreateAsync(new ChatMessage
                    {
                        Id = assistantMessageId,
                        ConversationId = lc.ConversationId,
                        Role = "assistant",
                        ContentText = string.IsNullOrEmpty(turn.Content) ? null : turn.Content,
                        ToolCallsJson = toolCallsJson,
                        ProviderStateJson = turn.ProviderState?.ToJson(),
                        Model = turn.Model,
                        Provider = answeredBy.ProviderName,
                        CreatedAt = DateTime.UtcNow
                    }, lc.Session);
                }
                catch (Exception ex) { lc.Logger.LogWarning(ex, "Failed to persist assistant tool-call turn"); }

                // Process tool calls in order. Reads execute immediately under the ambient
                // CallerScope; the FIRST write tool call PAUSES the turn behind the confirm gate.
                // Any tool calls after the write in this batch are left for the resumed loop to
                // re-derive (the model re-issues them if still needed) — simplest correct behavior.
                foreach (var tc in turn.ToolCalls)
                {
                    toolCallsCount++; // counts every processed call: reads, writes (incl. auto-approved),
                                      // generate_image, malformed-args ones — all of them.
                    await lc.Sse("tool_call_start", new { tool = tc.Name, callId = tc.Id, label = ToolLabel(tc.Name) });

                    JsonElement args;
                    try
                    {
                        var raw = string.IsNullOrWhiteSpace(tc.ArgumentsJson) ? "{}" : tc.ArgumentsJson;
                        args = JsonDocument.Parse(raw).RootElement.Clone();
                    }
                    catch (JsonException)
                    {
                        var errMsg = "{\"error\":\"malformed arguments JSON\"}";
                        lc.ConvoMessages.Add(new ChatToolMessage { Role = "tool", ToolCallId = tc.Id, Content = errMsg });
                        await SafePersistToolMessage(lc.MsgRepo, lc.Logger, lc.ConversationId, tc.Id, errMsg, lc.Session);
                        await lc.Sse("tool_call_result", new { tool = tc.Name, callId = tc.Id, ok = false, durationMs = 0, error = "malformed arguments JSON" });
                        continue;
                    }

                    // generate_image: needs provider egress + attachment storage + SSE, so it's
                    // handled here (not in the dispatcher). Intercepted before the write-tool check
                    // and before InvokeAsync — the dispatcher has no provider/SSE access.
                    if (tc.Name == "generate_image")
                    {
                        await RunGenerateImageToolAsync(lc, tc, args, assistantMessageId);
                        continue;
                    }

                    if (ChatToolDispatcher.IsWriteTool(tc.Name))
                    {
                        if (await lc.Repo.GetAutoApproveWritesAsync(lc.UserId))
                        {
                            // Auto-approve (opt-in, per-user): skip the human confirm gate
                            // for THIS user's turn and execute immediately, through the SAME defense-in-depth
                            // path /confirm uses (ACL via CallerScope reuse, the destructive-op cap,
                            // the ChatWriteExecItemsKey marker, audit tagging). tool_call_start was
                            // already emitted above for this call.
                            var (autoJson, autoOk, autoErr) = await ExecuteApprovedWriteAsync(
                                lc.Ctx, lc.Dispatcher, lc.DestructiveCounter, lc.ConversationId, tc.Name, tc.ArgumentsJson);
                            var autoArticleId = TryExtractArticleId(autoJson, tc.Name);
                            lc.ConvoMessages.Add(new ChatToolMessage { Role = "tool", ToolCallId = tc.Id, Content = autoJson });
                            await SafePersistToolMessage(lc.MsgRepo, lc.Logger, lc.ConversationId, tc.Id, autoJson, lc.Session);
                            await lc.Sse("confirm_resolved", new { toolCallId = tc.Id, allowed = true, ok = autoOk, error = autoErr, toolName = tc.Name, articleId = autoArticleId });
                            continue;
                        }

                        // CONFIRM GATE: do NOT execute. Emit a short human-readable summary and PAUSE.
                        // The confirm endpoint resolves {allow} and re-enters this loop.
                        var summary = ChatToolDispatcher.SummarizeWriteCall(tc.Name, args);
                        await lc.Sse("confirm_required", new { toolCallId = tc.Id, toolName = tc.Name, argsSummary = summary });
                        return; // turn paused — the SSE stream ends here; /confirm resumes it
                    }

                    // Read tool → execute now.
                    var result = await lc.Dispatcher.InvokeAsync(tc.Name, args, lc.Ctx);
                    await lc.Sse("tool_call_result", new { tool = tc.Name, callId = tc.Id, ok = result.Ok, durationMs = result.DurationMs, error = result.Error });

                    lc.ConvoMessages.Add(new ChatToolMessage { Role = "tool", ToolCallId = tc.Id, Content = result.Json });
                    await SafePersistToolMessage(lc.MsgRepo, lc.Logger, lc.ConversationId, tc.Id, result.Json, lc.Session);
                }
            }

            // Loop cap — best-effort final notice (mirrors /message).
            var capContent = "(reached the maximum number of tool-call rounds without a final answer — try rephrasing)";
            var capMessageId = Guid.NewGuid();
            try
            {
                await lc.MsgRepo.CreateAsync(new ChatMessage
                {
                    Id = capMessageId,
                    ConversationId = lc.ConversationId,
                    Role = "assistant",
                    ContentText = capContent,
                    Model = lc.Model,
                    TokensIn = promptTokensLast,
                    TokensOut = completionTokensTotal,
                    ToolCallsCount = toolCallsCount,
                    DurationMs = sw.ElapsedMilliseconds,
                    CreatedAt = DateTime.UtcNow
                }, lc.Session);
                await lc.ConvoRepo.TouchAsync(lc.ConversationId);
            }
            catch (Exception ex) { lc.Logger.LogWarning(ex, "Failed to persist cap message"); }
            await lc.Sse("done", new {
                content = capContent, model = lc.Model, conversationId = lc.ConversationId, messageId = capMessageId,
                promptTokens = promptTokensLast,
                completionTokens = completionTokensTotal,
                toolCallsCount,
                durationMs = sw.ElapsedMilliseconds,
                contextFillPercent = ComputeContextFill(promptTokensLast, lc.ContextWindow),
                contextWindow = lc.ContextWindow,
                createdAt = DateTime.UtcNow
            });
        }
        catch (OperationCanceledException) when (lc.Ct.IsCancellationRequested)
        {
            // Client disconnected mid-stream — the provider call is already cancelled (the token was
            // forwarded). Nothing to write; the socket is gone. Do NOT rethrow.
        }
        catch (OperationCanceledException)
        {
            // The browser is still there, so this was the provider's side: its answer stalled after content had already reached the
            // client (before that, StreamWithFailoverAsync moves on to the next key and model). Say so instead of going silent.
            try { await lc.Sse("error", new { error = "The provider's answer broke off: " + ModelRouter.NoAnswerInTime }); }
            catch { /* client gone */ }
        }
        catch (AllKeysExhaustedException ex)
        {
            // Every model of the chain failed before emitting anything → surface as an error frame.
            // (Per-key cooldown/disable was already recorded by StreamWithFailoverAsync.)
            try { await lc.Sse("error", new { error = ex.Message }); }
            catch { /* client gone */ }
        }
        catch (ProviderUnavailableException ex)
        {
            // The egress refused a request after content had streamed (it checks before sending, so in practice never).
            try { await lc.Sse("error", new { error = ex.Message }); }
            catch { /* client gone */ }
        }
        catch (ProviderHttpException ex)
        {
            // Mid-stream failure AFTER content already streamed to the client: the failing key's
            // cooldown/error was recorded by StreamWithFailoverAsync; we cannot splice another key's
            // stream in, so surface the error and stop.
            try { await lc.Sse("error", new { error = ex.Message }); }
            catch { /* client gone */ }
        }
        catch (InvalidOperationException ex)
        {
            // Malformed upstream response (empty body / no choices) — not a key failure, no failover.
            try { await lc.Sse("error", new { error = ex.Message }); }
            catch { /* client gone */ }
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException)
        {
            // The provider's stream broke off after content had already reached the client: no other key or model can be spliced in.
            try { await lc.Sse("error", new { error = "The provider's answer broke off: " + ex.Message }); }
            catch { /* client gone */ }
        }
    }

    /// <summary>STREAMING failover for ONE iteration of the tool loop, over the keys of each model's provider and then the models of the
    /// fallback chain. If an attempt fails BEFORE it has streamed any content delta, the failure is recorded (disable/cooldown/transient) and
    /// the SAME request is retried with the next key, then with the next model (failover before the first byte; mid-stream splicing is
    /// explicitly out of scope). If an attempt fails AFTER a delta has already been forwarded to the client, the exception propagates to
    /// <see cref="RunToolLoopAsync"/> (→ an <c>event: error</c> frame) — another stream cannot be spliced into text the user has already seen.
    /// Throws <see cref="AllKeysExhaustedException"/> when no model of the chain could even start; returns the assembled turn and the route
    /// that produced it (which model of which provider answered) otherwise. Records success on the key that produced the stream.</summary>
    private static async Task<(ToolCompletionResult Turn, ModelRoute Route)> StreamWithFailoverAsync(ChatLoopContext lc)
    {
        var tools = ChatToolDispatcher.ToolDefinitions;
        var router = lc.Routes.Router;
        var failures = new List<string>();
        // What the provider is sent: every call answered, notes after the answers, old answers within their budget.
        var messages = ChatConversationNormalizer.Prepare(lc.ConvoMessages);

        foreach (var model in lc.Routes.Chain)
        {
            lc.Ct.ThrowIfCancellationRequested();
            var (route, problem) = await lc.Routes.GetAsync(model);
            if (route is null)
            {
                failures.Add(problem!.Message);
                continue;
            }

            string? last = null;
            foreach (var key in route.Keys)
            {
                lc.Ct.ThrowIfCancellationRequested();

                // True once ANY delta for THIS attempt has been forwarded to the client. A failure after
                // this point can no longer be retried (the user has seen partial output) → rethrow.
                var emittedThisAttempt = false;
                try
                {
                    var turn = await route.Client.StreamWithToolsAsync(
                        route.Call(key), messages, tools,
                        async (delta, token) =>
                        {
                            emittedThisAttempt = true;
                            await lc.Sse("delta", new { text = delta });
                        },
                        lc.Ct);

                    // Stream completed cleanly on this key → record success and hand the turn back to the loop.
                    await router.RecordKeySuccessAsync(key);
                    return (turn, route);
                }
                catch (ProviderHttpException ex) when (ModelRouter.IsRequestError(ex.StatusCode))
                {
                    // The provider refused the request itself (400/404/413/422), not the key: no other key of it is tried and the key
                    // is not marked; the chain's next model may accept the request. After a delta the loop says so.
                    if (emittedThisAttempt) throw;
                    last = ex.Message;
                    break;
                }
                catch (ProviderHttpException ex)
                {
                    // Record the circuit-breaker decision regardless, then: if nothing streamed yet, retry
                    // the next key; otherwise propagate (no splicing into already-shown output).
                    await router.RecordKeyOutcomeAsync(key, ModelRouter.ClassifyKeyFailure(ex.StatusCode), ex.Message);
                    if (emittedThisAttempt) throw; // mid-stream failure → loop emits event:error
                    last = ex.Message;
                }
                catch (Exception ex) when (ex is HttpRequestException or IOException)
                {
                    // Transport, or the body broke off — not the key's fault: note it, retry next, no cooldown.
                    await router.RecordTransportErrorAsync(key, ex.Message);
                    if (emittedThisAttempt) throw;
                    last = ex.Message;
                }
                catch (OperationCanceledException) when (ModelRouter.IsNoAnswerInTime(lc.Ct))
                {
                    // The HTTP client's timeout while the browser is still there: the provider stalled. Before the first delta that is a
                    // transport failure of this key like any other (the next key, then the next model); after it, the loop says so.
                    await router.RecordTransportErrorAsync(key, ModelRouter.NoAnswerInTime);
                    if (emittedThisAttempt) throw;
                    last = ModelRouter.NoAnswerInTime;
                }
                catch (ProviderUnavailableException ex)
                {
                    // The egress refused this provider (nothing was sent): no other key of it would fare better.
                    if (emittedThisAttempt) throw;
                    last = ex.Message;
                    break;
                }
            }
            failures.Add(last ?? "All configured API keys failed.");
        }

        throw new AllKeysExhaustedException(ModelRouter.Summarize(failures));
    }

    // A call the model gave no id, or one already used in this conversation, gets one of its own. The turn's provider state names the
    // calls by the model's ids, so it cannot go with a turn whose ids changed.
    private static ToolCompletionResult WithOwnCallIds(ToolCompletionResult turn, List<ChatToolMessage> conversation)
    {
        var taken = conversation.SelectMany(m => m.ToolCalls ?? []).Select(c => c.Id).ToHashSet(StringComparer.Ordinal);
        var changed = false;
        var calls = turn.ToolCalls!.Select(c =>
        {
            if (!string.IsNullOrEmpty(c.Id) && taken.Add(c.Id)) return c;
            changed = true;
            return c with { Id = "call_" + Guid.NewGuid().ToString("N") };
        }).ToList();
        return changed ? turn with { ToolCalls = calls, ProviderState = null } : turn;
    }

    /// <summary>Forces <c>confirm=true</c> on a delete tool call's args. bee_delete_article keeps its
    /// two-step <c>confirm</c> check (warns unless true); the human's Allow click satisfies it, so we
    /// set it here and let the dispatcher's own check pass — defense-in-depth, no double-prompt.</summary>
    private static JsonElement EnsureConfirmTrue(JsonElement args)
    {
        var node = (args.ValueKind == JsonValueKind.Object
            ? JsonNode.Parse(args.GetRawText())
            : JsonNode.Parse("{}")) as JsonObject ?? new JsonObject();
        node["confirm"] = true;
        return JsonDocument.Parse(node.ToJsonString()).RootElement.Clone();
    }

    /// <summary>Executes ONE approved write tool call under full defense-in-depth — shared by
    /// /confirm (human clicked Allow) and RunToolLoopAsync's auto-approve path (superadmin opted
    /// out of the confirm gate). Handles, in order: the atomic destructive-op cap reservation
    /// (never both check-then-act), argument parsing (graceful on malformed JSON), forcing
    /// bee_delete_article's confirm=true (the caller's approval — human click or the auto-approve
    /// setting — IS the confirmation), and the ChatWriteExecItemsKey marker that
    /// ChatToolDispatcher.InvokeAsync requires before it will run ANY write tool. Never throws —
    /// always returns a graceful tool-result JSON, exactly like the tools themselves.</summary>
    private static async Task<(string Json, bool Ok, string? Error)> ExecuteApprovedWriteAsync(
        HttpContext ctx, ChatToolDispatcher dispatcher, ChatDestructiveOpCounter destructiveCounter,
        Guid conversationId, string toolName, string? argumentsJson)
    {
        // Args must be parsed BEFORE the destructive-op check now: bee_update_article is only
        // destructive when it actually carries a content payload (see IsDestructiveTool), so
        // whether this call counts against the cap depends on what's inside argumentsJson, not
        // just the tool's name.
        JsonElement execArgs;
        bool parsed;
        try
        {
            var raw = string.IsNullOrWhiteSpace(argumentsJson) ? "{}" : argumentsJson;
            execArgs = JsonDocument.Parse(raw).RootElement.Clone();
            parsed = true;
        }
        catch (JsonException)
        {
            execArgs = default;
            parsed = false;
        }

        if (!parsed)
            return ("{\"error\":\"malformed arguments JSON\"}", false, "malformed arguments JSON");

        bool isDestructive = ChatToolDispatcher.IsDestructiveTool(toolName, execArgs);
        bool reservedDestructive = isDestructive && destructiveCounter.TryReserve(conversationId);
        bool capRefused = isDestructive && !reservedDestructive;

        if (capRefused)
        {
            var msg = $"Destructive operation cap reached for this conversation (max {destructiveCounter.Cap} destructive calls). Start a new conversation to continue.";
            return (JsonSerializer.Serialize(new { error = msg }, SseJsonOpts), false, msg);
        }

        // The caller's approval (human Allow click, or the auto-approve setting) satisfies
        // bee_delete_article's confirm=true two-step requirement — avoids double-prompting.
        if (toolName == "bee_delete_article")
            execArgs = EnsureConfirmTrue(execArgs);

        ctx.Items[ChatToolDispatcher.ChatWriteExecItemsKey] = true;
        try
        {
            var result = await dispatcher.InvokeAsync(toolName, execArgs, ctx);
            if (reservedDestructive && (!result.Ok || result.Json.Contains("\"error\"")))
                destructiveCounter.Release(conversationId);
            return (result.Json, result.Ok, result.Error);
        }
        finally
        {
            ctx.Items.Remove(ChatToolDispatcher.ChatWriteExecItemsKey);
        }
    }

    /// <summary>Pulls the article <c>id</c> out of a write tool's result JSON (SaveArticleAsync /
    /// UpdateArticleAsync / AppendToArticleAsync / ReplaceInArticleAsync all include it via OkJson)
    /// so the UI can render a direct "open article" link. Never for bee_delete_article — the
    /// article is gone (hidden), a link would 404. Tolerates malformed/error JSON (no "id") by
    /// returning null — never throws.</summary>
    private static string? TryExtractArticleId(string toolResultJson, string toolName)
    {
        if (toolName == "bee_delete_article") return null;
        try
        {
            using var doc = JsonDocument.Parse(toolResultJson);
            if (doc.RootElement.TryGetProperty("id", out var idEl) && idEl.ValueKind == JsonValueKind.String)
                return idEl.GetString();
        }
        catch (JsonException) { /* no id present — not every tool result carries one */ }
        return null;
    }

    /// <summary>Request body for the confirm endpoint. <c>toolCallId</c>+<c>allow</c> are required;
    /// <c>systemPrompt</c> lets the client forward the same instructions used for the original turn
    /// so the resumed completion stays consistent. The server resolves the model internally (never
    /// trusts client input) and resolves name/args from the transcript.</summary>
    public record ChatConfirmRequest(
        [property: JsonPropertyName("toolCallId")] string ToolCallId,
        [property: JsonPropertyName("allow")] bool Allow,
        [property: JsonPropertyName("systemPrompt")] string? SystemPrompt);
}
