using System.Text.Json;
using BeeMemoryBank.Api.Helpers;
using BeeMemoryBank.Api.Tools;
using BeeMemoryBank.Core.Models;
using BeeMemoryBank.Core.Services;

namespace BeeMemoryBank.Api.Services;

public sealed partial class ChatToolDispatcher
{
    // ── WRITE tools (confirm-gated; never run inline by the tool loop) ──
    //
    // The bodies are ArticleWriteTool, shared with MCP: the same scope-checked ArticleService calls and the same refusals, worded here
    // for the chat. A locked vault is rejected up-front in InvokeAsync for EVERY write — including a metadata-only bee_update_article
    // and bee_delete_article, which still log a DEK-signed event — so nothing here has to re-check it.

    private ArticleWriteTool Writes => new(articleService);

    private async Task<string> SaveArticleAsync(JsonElement args)
    {
        var title = Text(args, "title");
        var treePath = Text(args, "treePath");
        var content = Text(args, "content");
        if (string.IsNullOrWhiteSpace(title)) return ErrorJson("title is required");
        if (string.IsNullOrWhiteSpace(treePath)) return ErrorJson("treePath is required");
        if (content == null) return ErrorJson("content is required");
        var tags = args.TryGetProperty("tags", out var tagsEl) ? ReadTags(tagsEl) : [];

        var written = await Writes.CreateAsync(title, treePath, tags, content);
        return written.Ok
            ? OkJson($"Created article '{written.Article!.Title}' in {written.Article.TreePath}.", written.Article.Id)
            : written.Problem == WriteProblem.Restricted
                ? ErrorJson("Access denied: target folder is restricted.")
                : Refusal(Guid.Empty, written);
    }

    private async Task<string> UpdateArticleAsync(JsonElement args, HttpContext ctx)
    {
        if (!Guid.TryParse(Text(args, "id"), out var id))
            return ErrorJson("id (GUID) is required");

        var title = Text(args, "title");
        var treePath = Text(args, "treePath");
        var content = Text(args, "content");
        // tags: absent → null (keep current); present (even []) → replace (matches MCP).
        List<string>? tags = args.TryGetProperty("tags", out var tagsEl) ? ReadTags(tagsEl) : null;
        if (!TryReadExpectedVersion(args, out var expectedVersion))
            return ErrorJson(VersionConflictMessage.NotAVersion);

        // The chat reads a long article in parts. A new body shorter than one that does not fit in one answer is most likely written
        // from the first part alone, and would cut the rest off. Use the exact same answer-size check as bee_get_article.
        if (content != null
            && await Reads.GetAsync(id, true, CallerIdentity.Extract(ctx)) is { Content: { } body } currentView
            && content.Length < body.Length
            && !ChatToolAnswers.FitsInOneAnswer(ArticleReadTool.ToJson(currentView, true, "", files: null, ChatToolLimits.Json)))
            return ErrorJson("This article is longer than the chat can read at once and the new body is shorter, so rewriting it could cut " +
                             "off text that was not read. Nothing was written. Use bee_replace_in_article or bee_append_to_article.");

        var written = await Writes.UpdateAsync(id, title, treePath, tags, content, expectedVersion);
        return written.Ok ? OkJson($"Updated article {id} ({written.Article!.Title}).", id) : Refusal(id, written);
    }

    // Absent or null asks for no check. Anything else that is given has to be a version: a number or an empty text must
    // refuse the write, as over MCP, not switch the check off.
    private static bool TryReadExpectedVersion(JsonElement args, out string? version)
    {
        version = null;
        if (!args.TryGetProperty("expectedVersion", out var v) || v.ValueKind == JsonValueKind.Null) return true;
        if (v.ValueKind != JsonValueKind.String) return false;
        version = v.GetString();
        return ArticleVersionToken.TryParse(version, out _, out _);
    }

    private async Task<string> AppendToArticleAsync(JsonElement args)
    {
        if (!Guid.TryParse(Text(args, "id"), out var id))
            return ErrorJson("id (GUID) is required");
        var text = Text(args, "text");
        if (string.IsNullOrEmpty(text)) return ErrorJson("text is required");
        if (!TryReadExpectedVersion(args, out var expectedVersion))
            return ErrorJson(VersionConflictMessage.NotAVersion);

        var written = await Writes.AppendAsync(id, text, expectedVersion);
        return written.Ok
            ? OkJson($"Appended to article {id} ({written.Article!.Title}). New size: {written.Number} chars.", id)
            : Refusal(id, written);
    }

    // Case-sensitive substring replace; no match is a no-op.
    private async Task<string> ReplaceInArticleAsync(JsonElement args)
    {
        if (!Guid.TryParse(Text(args, "id"), out var id))
            return ErrorJson("id (GUID) is required");
        var search = Text(args, "search");
        var replace = Text(args, "replace");
        if (string.IsNullOrEmpty(search)) return ErrorJson("search is required");
        if (replace == null) return ErrorJson("replace is required");
        if (search == replace) return ErrorJson("search and replace are identical");
        var expectedCount = Number(args, "expectedCount");
        if (expectedCount < 0) return ErrorJson("expectedCount cannot be negative");
        if (!TryReadExpectedVersion(args, out var expectedVersion))
            return ErrorJson(VersionConflictMessage.NotAVersion);

        var written = await Writes.ReplaceAsync(id, search, replace, expectedVersion, expectedCount);
        if (written.Problem == WriteProblem.CountMismatch)
            return ErrorJson($"expected {expectedCount} occurrence(s) of \"{Truncate(search, 50)}\" in article {id}, found {written.Number}. Nothing was changed.");
        if (!written.Ok) return Refusal(id, written);

        var title = written.Article!.Title;
        var message = written.Number == 0
            ? $"Replaced 0 occurrences of \"{Truncate(search, 50)}\" in article {id} ({title})."
            : $"Replaced {written.Number} occurrence(s) of \"{Truncate(search, 50)}\" → \"{Truncate(replace, 50)}\" in article {id} ({title}).";
        return JsonSerializer.Serialize(new { ok = true, occurrences = written.Number, message, id }, JsonOpts);
    }

    // Keeps the two-step `confirm` flag semantics: the method itself warns when confirm is false and only soft-deletes when true. In the
    // chat flow the confirm endpoint forces confirm=true at execution (the human's Allow click IS the confirmation), so the two-step
    // check stays intact as defense-in-depth without double-prompting the user.
    private async Task<string> DeleteArticleAsync(JsonElement args)
    {
        if (!Guid.TryParse(Text(args, "id"), out var id))
            return ErrorJson("id (GUID) is required");
        var confirm = args.TryGetProperty("confirm", out var cf) && cf.ValueKind == JsonValueKind.True;
        if (!confirm)
            return ErrorJson($"Warning: this will soft-delete article {id}. Set confirm=true to proceed. (In chat the user is asked to approve first.)");

        var written = await Writes.DeleteAsync(id);
        return written.Ok
            ? OkJson($"Deleted article {id} ({written.Article!.Title}). It is hidden from search/lists and can be restored from the web UI.", id)
            : Refusal(id, written);
    }

    // How a write that did not happen is told to the chat model.
    private static string Refusal(Guid id, WriteResult written) => ErrorJson(written.Problem switch
    {
        WriteProblem.NotFound => $"article {id} not found",
        WriteProblem.Protected => "This article is password-protected (second-layer encryption); the AI cannot change its body. A human must edit it in the web/mobile UI.",
        WriteProblem.ReadOnly => $"Access denied: folder '{written.Path}' is read-only for your user.",
        WriteProblem.Restricted => "Access denied: article is in a restricted folder.",
        WriteProblem.NotAVersion => VersionConflictMessage.NotAVersion,
        _ => written.Message ?? "The change was refused.",
    });

    // Inserts a chat attachment image into an article: uploads the blob into the article media store
    // (MediaService — same path as POST /api/media) and appends/creates the markdown reference.
    // Attachment ownership is enforced by the user-scoped repo lookup; article/media write ACL is
    // enforced at the repository layer (MediaRepository.EnsureWriteAllowedAsync + ArticleRepository
    // scope checks throw UnauthorizedAccessException / ReadOnlyAccessException), which is caught here
    // and surfaced as a graceful tool result.
    private async Task<string> InsertImageIntoArticleAsync(JsonElement args, HttpContext ctx)
    {
        if (!args.TryGetProperty("attachmentId", out var attEl) || !Guid.TryParse(attEl.GetString(), out var attachmentId))
            return ErrorJson("attachmentId (GUID) is required");

        Guid? articleId = args.TryGetProperty("articleId", out var aEl) && Guid.TryParse(aEl.GetString(), out var aid) ? aid : null;
        var title = args.TryGetProperty("title", out var tEl) ? tEl.GetString() : null;
        var treePath = args.TryGetProperty("treePath", out var tpEl) ? tpEl.GetString() : null;
        var caption = args.TryGetProperty("caption", out var cEl) ? cEl.GetString() : null;

        var newArticle = articleId is null;
        if (newArticle && (string.IsNullOrWhiteSpace(title) || string.IsNullOrWhiteSpace(treePath)))
            return ErrorJson("Provide either articleId (existing article) or title + treePath (new article).");
        if (!newArticle && (title != null || treePath != null))
            return ErrorJson("Provide articleId OR title+treePath, not both.");

        // Ownership: the attachment must belong to a conversation of the calling user.
        var (userId, _, _) = CallerIdentity.Extract(ctx);
        if (userId is null) return ErrorJson("Unauthorized");
        var attachment = await attachRepo.GetByIdForUserAsync(attachmentId, userId.Value, session);
        if (attachment?.Blob is not { Length: > 0 })
            return ErrorJson($"attachment {attachmentId} not found (use an attachmentId from the attachment manifest or a generate_image result, copied exactly)");

        try
        {
            var fileName = "chat-image-" + attachmentId.ToString("N") + ExtensionForMime(attachment.Mime);
            var alt = string.IsNullOrWhiteSpace(caption) ? "image" : caption!.Trim();

            if (newArticle)
            {
                // New-article orphan-avoidance: upload the image as an ORPHAN media row FIRST
                // (articleId: null — MediaRepository skips the article ACL/scope check when there is
                // no article yet), THEN create the article with the image markdown already embedded in
                // its initial content. ArticleService.CreateAsync calls LinkOrphanMediaAsync, which
                // binds the orphan media referenced in the body to the newly created article. On any
                // failure between the two steps only an invisible orphan media blob remains — never a
                // visible empty article.
                var media = await mediaService.CreateAsync(fileName, attachment.Mime, attachment.Blob!, null);
                var figureMd = $"![{alt}](/api/media/{media.Id})";
                var created = await articleService.CreateAsync(title!, treePath!, [], figureMd);
                return JsonSerializer.Serialize(new
                {
                    ok = true,
                    message = $"Created article '{created.Title}' in {created.TreePath} with the inserted image ({figureMd}).",
                    id = created.Id,          // "id" so TryExtractArticleId gives the UI an open-article link
                    mediaId = media.Id,
                    mediaUrl = $"/api/media/{media.Id}"
                }, JsonOpts);
            }

            // Existing-article branch: resolve the target, reject protected bodies, then upload media
            // bound to the resolved article and append the figure markdown.
            var article = await articleService.GetMetadataAsync(articleId!.Value);
            if (article == null) return ErrorJson($"article {articleId} not found");
            if (article.Protected)
                return ErrorJson("This article is password-protected (second-layer encryption); the AI cannot change its body.");

            var existingMedia = await mediaService.CreateAsync(fileName, attachment.Mime, attachment.Blob!, article.Id);
            var existingFigureMd = $"![{alt}](/api/media/{existingMedia.Id})";
            try
            {
                // AppendAsync always inserts the blank-line separator; an empty body would gain a
                // leading one, so that case still goes through UpdateAsync with the exact text.
                var existing = await articleService.GetContentAsync(article.Id);
                if (string.IsNullOrEmpty(existing))
                    await articleService.UpdateAsync(article.Id, null, null, null, existingFigureMd);
                else
                    await articleService.AppendAsync(article.Id, existingFigureMd);
            }
            catch
            {
                // Compensate: don't leave an orphan media blob if the body update failed.
                try { await mediaService.DeleteAsync(existingMedia.Id); } catch { /* best effort */ }
                throw;
            }

            return JsonSerializer.Serialize(new
            {
                ok = true,
                message = $"Inserted image into article {article.Id} ({article.Title}) as {existingFigureMd}.",
                id = article.Id,          // "id" so TryExtractArticleId gives the UI an open-article link
                mediaId = existingMedia.Id,
                mediaUrl = $"/api/media/{existingMedia.Id}"
            }, JsonOpts);
        }
        catch (UnauthorizedAccessException ex)
        {
            WriteAclDenial.TryClassify(ex, out var kind, out var path);
            return kind == WriteAclDenialKind.ReadOnly
                ? ErrorJson($"Access denied: folder '{path}' is read-only for your user.")
                : ErrorJson("Access denied: target folder is restricted.");
        }
        catch (KeyNotFoundException) { return ErrorJson($"article {articleId} not found"); }
        catch (ArgumentException ex) { return ErrorJson(ex.Message); }        // MediaService size/type limits
        catch (InvalidOperationException ex) { return ErrorJson(ex.Message); }

        static string ExtensionForMime(string mime) => mime.ToLowerInvariant() switch
        {
            "image/png" => ".png", "image/jpeg" => ".jpg", "image/webp" => ".webp",
            "image/gif" => ".gif", "image/svg+xml" => ".svg", _ => ".img"
        };
    }
}
