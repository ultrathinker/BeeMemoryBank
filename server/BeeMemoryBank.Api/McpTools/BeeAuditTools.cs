using System.ComponentModel;
using System.Text.Json;
using System.Text.Encodings.Web;
using BeeMemoryBank.Api.Helpers;
using BeeMemoryBank.Core.Interfaces;
using BeeMemoryBank.Core.Models;
using BeeMemoryBank.Core.Services;
using ModelContextProtocol.Server;

namespace BeeMemoryBank.Api.McpTools;

[McpServerToolType]
public class BeeAuditTools(
    IEventLogRepository eventRepo,
    IArticleRepository articleRepo,
    IWhitelistRepository whitelistRepo,
    INodeIdentityRepository nodeRepo,
    IHttpContextAccessor httpContextAccessor,
    CallerScopeHolder scopeHolder,
    McpResponseManager responseManager)
{
    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        WriteIndented = false,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    private CallerIdentity GetCaller()
    {
        var ctx = httpContextAccessor.HttpContext;
        return ctx != null ? CallerIdentity.Extract(ctx) : new CallerIdentity(null, null, null, false);
    }

    public const int MaxScannedRowsPerCall = 2000;

    [McpServerTool(Name = "bee_get_log")]
    [Description(
        "Query the activity log. Returns recent operations with actor and node info.\n" +
        "All parameters are optional filters. articleId and eventType filters are applied at the SQL level, " +
        "so limit counts only matching visible rows.\n" +
        "By default only article-tied events plus folder_create/folder_rename/folder_delete are " +
        "returned (article_create/update/delete, comment_*, media_*, folder_*). Pass " +
        "includeAdminEvents=true to also see whitelist_*, " +
        "hard_delete, dek_rotation_*, restore_network, snapshot_checkpoint, etc. " +
        "includeAdminEvents requires superadmin scope; non-superadmin callers receive " +
        "the article-only view regardless of the parameter.\n" +
        "Pagination uses an opaque `cursor` (pass `nextCursor` from the previous response when `hasMore` is true). " +
        "The cursor is encrypted with the node key and bound to your caller identity and filters. " +
        "Scanning is bounded per call; reaching the bound returns `hasMore=true` with a cursor and never reveals hidden event counts.")]
    public async Task<string> GetLog(
        [Description("Filter by article ID (GUID).")] Guid? articleId = null,
        [Description("Filter by event type, e.g. article_create, article_update, article_delete. Applied at SQL level.")] string? eventType = null,
        [Description("Maximum entries to return (default 50, max 200).")] int limit = 50,
        [Description("Visible entries to skip for backwards-compatible pagination when cursor is not supplied.")] int offset = 0,
        [Description("If true AND caller is superadmin, also include non-article events (whitelist, hard_delete, dek_rotation, restore_network, snapshot_checkpoint).")] bool includeAdminEvents = false,
        [Description("Optional opaque pagination cursor returned as nextCursor by a previous bee_get_log call with the same filters.")] string? cursor = null)
    {
        var includeAdmin = includeAdminEvents && GetCaller().IsSuperadmin;
        limit = Math.Clamp(limit, 1, 200);
        offset = Math.Max(0, offset);

        var filterBinding = $"a={articleId?.ToString("D") ?? ""}|t={eventType ?? ""}|adm={(includeAdmin ? "1" : "0")}";
        long? beforeSequenceNum = null;
        if (!string.IsNullOrEmpty(cursor))
        {
            var opened = responseManager.TryOpenCursor(cursor, filterBinding);
            if (!opened.Ok)
                return responseManager.ProcessResponse(JsonSerializer.Serialize(new { error = opened.Error }, JsonOpts));
            beforeSequenceNum = opened.SequenceNum;
        }

        // If filtering by articleId, verify caller visibility up front (returns empty without leaking existence).
        var articleMeta = new Dictionary<Guid, string?>();
        if (articleId.HasValue)
        {
            var target = await articleRepo.GetByIdAsync(articleId.Value, includeDeleted: true);
            if (target is null)
            {
                return responseManager.ProcessResponse(JsonSerializer.Serialize(new
                {
                    entries = Array.Empty<object>(),
                    total = 0,
                    offset,
                    limit,
                    hasMore = false,
                    nextCursor = (string?)null
                }, JsonOpts));
            }
            articleMeta[articleId.Value] = target.Title;
        }

        var nodeNames = new Dictionary<Guid, string>();
        var localIdentity = await nodeRepo.GetAsync();

        async Task<bool> IsVisibleAsync(SyncEvent e)
        {
            // Always show events tied to an article whose metadata we could resolve.
            // Folder events (folder_create/rename/delete) carry no ArticleId but are not
            // admin-sensitive -- show them in the default view like article_* events,
            // subject to the same folder-scope ACL as everything else (EntityId is the
            // folder path for these event types -- see EventLogger.LogFolder*Async).
            // For superadmin + includeAdminEvents=true, also include the remaining
            // non-article events (whitelist, hard_delete, dek_rotation_*, restore_network,
            // snapshot_*).
            if (e.ArticleId.HasValue)
            {
                var aid = e.ArticleId.Value;
                if (!articleMeta.TryGetValue(aid, out var title))
                {
                    var article = await articleRepo.GetByIdAsync(aid, includeDeleted: true);
                    title = article?.Title;
                    articleMeta[aid] = title;
                }
                return title is not null;
            }
            if (e.EventType.StartsWith("folder_", StringComparison.Ordinal))
                return !scopeHolder.Scope.IsAccessDenied(e.EntityId);
            return includeAdmin;
        }

        async Task<string> ResolveNodeNameAsync(Guid nid)
        {
            if (nodeNames.TryGetValue(nid, out var cached)) return cached;
            if (localIdentity != null && nid == localIdentity.NodeId)
                return nodeNames[nid] = localIdentity.DisplayName;
            var entry = await whitelistRepo.GetByNodeIdAsync(nid);
            return nodeNames[nid] = entry?.DisplayName ?? "unknown";
        }

        // Single unified keyset-cursor loop for every filter combination (articleId, eventType, both, neither).
        // Both filters and the cursor are applied in SQL, bounded by MaxScannedRowsPerCall rows per call.
        var visible = new List<SyncEvent>(limit);
        var skipped = 0;
        var hasMore = false;
        long? nextSeq = null;
        var batchSize = Math.Clamp(limit, 50, 200);
        var currentCursor = beforeSequenceNum;
        var scanned = 0;
        var skipTarget = beforeSequenceNum.HasValue ? 0 : offset;

        while (visible.Count < limit && scanned < MaxScannedRowsPerCall)
        {
            var take = Math.Min(batchSize, MaxScannedRowsPerCall - scanned);
            var batch = await eventRepo.GetActivityPageAsync(currentCursor, take, articleId, eventType);

            if (batch.Count == 0)
            {
                hasMore = false;
                nextSeq = null;
                break;
            }

            var reachedEndOfLog = batch.Count < take;
            var stoppedMidBatch = false;
            var lastConsumedSeq = batch[0].SequenceNum;

            for (var i = 0; i < batch.Count; i++)
            {
                var e = batch[i];
                scanned++;
                lastConsumedSeq = e.SequenceNum;
                if (!await IsVisibleAsync(e)) continue;
                if (skipped < skipTarget) { skipped++; continue; }
                visible.Add(e);
                if (visible.Count == limit)
                {
                    var moreInBatch = i < batch.Count - 1;
                    if (moreInBatch || !reachedEndOfLog)
                    {
                        hasMore = true;
                        nextSeq = e.SequenceNum;
                    }
                    stoppedMidBatch = true;
                    break;
                }
            }

            if (stoppedMidBatch) break;

            if (reachedEndOfLog)
            {
                hasMore = false;
                nextSeq = null;
                break;
            }

            currentCursor = lastConsumedSeq;
            if (scanned >= MaxScannedRowsPerCall)
            {
                hasMore = true;
                nextSeq = lastConsumedSeq;
            }
        }

        string? nextCursor = null;
        if (hasMore && nextSeq.HasValue)
        {
            if (!responseManager.TrySealCursor(nextSeq.Value, filterBinding, out nextCursor))
            {
                return responseManager.ProcessResponse(JsonSerializer.Serialize(new
                {
                    error = "Vault is locked. Unlock it, then call bee_get_log again."
                }, JsonOpts));
            }
        }

        var items = new List<object>(visible.Count);
        foreach (var e in visible)
        {
            var nodeName = await ResolveNodeNameAsync(e.NodeId);
            string? artTitle = null;
            if (e.ArticleId.HasValue && articleMeta.TryGetValue(e.ArticleId.Value, out var title))
                artTitle = title;

            items.Add(new
            {
                timestamp = e.CreatedAt,
                eventType = e.EventType,
                articleId = e.ArticleId,
                articleTitle = artTitle,
                nodeId = e.NodeId,
                nodeName,
                actorType = e.ActorType ?? "unknown",
                actorName = e.ActorName,
                viaAgentName = e.ViaAgentName
            });
        }

        var json = JsonSerializer.Serialize(new
        {
            entries = items,
            total = items.Count,
            offset,
            limit,
            hasMore,
            nextCursor
        }, JsonOpts);
        return responseManager.ProcessResponse(json);
    }
}
