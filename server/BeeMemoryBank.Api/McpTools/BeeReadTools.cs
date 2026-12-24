using System.ComponentModel;
using System.Globalization;
using System.Text.Json;
using System.Text.Encodings.Web;
using BeeMemoryBank.Api.Tools;
using BeeMemoryBank.Core.Interfaces;
using BeeMemoryBank.Core.Services;
using Microsoft.AspNetCore.Http;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace BeeMemoryBank.Api.McpTools;

[McpServerToolType]
public class BeeReadTools(
    ArticleService articleService,
    IArticleVersionRepository versionRepo,
    SessionService session,
    McpResponseManager responseManager,
    MediaService mediaService,
    IMediaRepository mediaRepo,
    IConceptTagRepository conceptTagRepo,
    ArticleDiffService articleDiffService,
    TreeService treeService,
    FolderAccessService folderAccess,
    IHttpContextAccessor httpContextAccessor,
    IImageTranscoder imageTranscoder)
{
    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        WriteIndented = false,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    // Shared by bee_list_articles' updatedAfter and bee_get_article_diff's baselineAt. The result is bound to the
    // query as "yyyy-MM-dd HH:mm:ss.FFFFFFF" (see DapperConfig), the form the stored times have, whatever its Kind:
    // Z-suffixed and bare inputs are already UTC, an explicit offset parses as Local and is converted, or it would be
    // compared as the server machine's local time.
    private static DateTime ParseTimestamp(string input)
    {
        var parsed = DateTime.Parse(input, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind);
        if (parsed.Kind == DateTimeKind.Local) parsed = parsed.ToUniversalTime();
        return parsed;
    }

    [McpServerTool(Name = "bee_list_articles")]
    [Description(
        "List articles, optionally filtered by tree path. Soft-deleted articles are not included.\n" +
        "Returns JSON array: [{ id, title, treePath, status, createdAt, updatedAt, changedAt, version }]. " +
        "'updatedAt' is when the author made the article's last edit; 'changedAt' is when this node saw it change, " +
        "later for an edit that arrived from another node. " +
        "'version' is an opaque text naming the article's current version (the web API's ETag). Compare it with the " +
        "value from an earlier call: a different value means the article was edited since. Pass it as expectedVersion " +
        "to a write so that nothing written in between is lost. " +
        "The treePath filter matches articles whose TreePath equals (or is a descendant of) the given path. " +
        "Omit treePath to list everything. For a tree-structured view with empty folders, use bee_get_tree. " +
        "Optional updatedAfter (ISO-8601) restricts results to articles whose changedAt is strictly greater — " +
        "pass the max changedAt from your previous call to get just the delta.\n" +
        "SCALE: against a large vault this can return tens of thousands of entries. Pass 'limit' " +
        "(+ 'offset' to page further) to fetch one page at a time instead of everything at once — " +
        "pagination is applied by the database, so a limited call is cheap regardless of vault size. " +
        "When 'limit' or 'offset' is supplied, the response is an object " +
        "{ articles: [...], limit, offset, total, truncated } instead of a bare array (more remain " +
        "while offset + articles.length < total, or while truncated=true). Omitting both keeps the " +
        "legacy bare-array response.")]
    public async Task<string> ListArticles(
        [Description("Tree path filter, e.g. '/Work' or '/Work/Dev'. Omit to list all articles.")] string? treePath = null,
        [Description("ISO-8601 timestamp. Return only articles whose changedAt is strictly greater (>) than this. Pass the max changedAt from your previous bee_list_articles call to get just the delta since then.")] string? updatedAfter = null,
        [Description("Max number of articles to return. null = no pagination (return all matching articles). Use with 'offset' to page through large result sets.")] int? limit = null,
        [Description("Number of matching articles to skip before the returned page (for pagination). Only meaningful together with 'limit'. Default 0.")] int offset = 0)
    {
        DateTime? parsedUpdatedAfter = null;
        if (updatedAfter != null)
        {
            try
            {
                parsedUpdatedAfter = ParseTimestamp(updatedAfter);
            }
            catch (Exception ex) when (ex is FormatException or ArgumentException)
            {
                return $"Error: invalid updatedAfter timestamp: {ex.Message}";
            }
        }

        var appliedLimit = limit.HasValue ? Math.Max(1, limit.Value) : (int?)null;
        var appliedOffset = Math.Max(0, offset);

        var articles = await articleService.ListAsync(treePath, parsedUpdatedAfter, appliedLimit, appliedOffset);

        var articleEntries = articles.Select(ArticleReadTool.ListEntry);

        string json;
        if (limit.HasValue || offset != 0)
        {
            // CountAsync is a SQL COUNT(*) against the same WHERE clause -- no row hydration --
            // so the "more remain" check stays cheap regardless of vault size.
            var total = await articleService.CountAsync(treePath, parsedUpdatedAfter);
            json = JsonSerializer.Serialize(new
            {
                articles = articleEntries,
                limit = appliedLimit,
                offset = appliedOffset,
                total,
                truncated = appliedOffset + articles.Count < total
            }, JsonOpts);
        }
        else
        {
            json = JsonSerializer.Serialize(articleEntries, JsonOpts);
        }
        return responseManager.ProcessResponse(json);
    }

    [McpServerTool(Name = "bee_get_article")]
    [Description(
        "Get an article (full body by default). Pass content=false for metadata only.\n" +
        "Returns JSON: { id, title, treePath, tags, relatedCount, relatedStrength, createdAt, updatedAt, version" +
        "[, updatedBy][, content][, files] }. 'tags' is a string array of tag names on the article. 'relatedCount' = how many " +
        "other articles share at least one RARE tag with this one (a tag carried by many articles links nothing " +
        "and is not counted); 'relatedStrength' = total number of rare shared tags across those articles. Both are " +
        "a cheap tags-only summary; bee_get_related gives the ranked list, which also uses meaning. " +
        "'files' is present only when the article has attached files " +
        "(images and attachments), also with content=false: [{ mediaId, fileName, contentType, sizeBytes, " +
        "kind ('image' or 'attachment'), createdAt }] — metadata only, never the file bytes; fetch one with bee_get_file.\n" +
        "'version' is an opaque text naming the article's current version (the web API's ETag), in every form of the " +
        "answer. Compare it with the value from an earlier call: a different value means the article was edited " +
        "since, which content=false tells without reading the body; pass it as expectedVersion to a write so that " +
        "nothing written in between is lost. 'updatedBy' names who made the article's last edit when this " +
        "node knows it: the author on the newest row of bee_get_article_versions, if that row was saved by that very " +
        "edit, which only an edit of the body made here does; for an article mirrored from another node, who edited " +
        "it there as that node reported. It is absent otherwise: after an edit of only the title, path or tags, " +
        "after an edit that arrived from another node, and for an article not yet edited here.\n" +
        "Soft-deleted articles return \"Error: article {id} was deleted\" (distinct from " +
        "\"not found\" for a nonexistent id), for callers with access to the article's folder.")]
    public async Task<string> GetArticle(
        [Description("Article ID (GUID).")] Guid id,
        [Description("Include the decrypted article body as 'content' in the response. Default: true. Pass false for metadata only.")] bool content = true)
    {
        // No ambient HttpContext means this ran outside a real HTTP request (e.g. a test harness
        // that constructs BeeReadTools directly) -- the primary access gate (GetMetadataAsync's
        // CallerScope filter) already applies regardless, so fail OPEN on just this extra
        // defense-in-depth re-check rather than deny every caller we have no way to identify.
        // Every real MCP request has a live HttpContext here.
        var httpCtx = httpContextAccessor.HttpContext;
        var caller = httpCtx != null
            ? BeeMemoryBank.Api.Helpers.CallerIdentity.Extract(httpCtx)
            : new BeeMemoryBank.Api.Helpers.CallerIdentity(null, null, null, true);

        var view = await new ArticleReadTool(articleService, session, folderAccess, conceptTagRepo, versionRepo)
            .GetAsync(id, content, caller);

        if (view.Status == BeeMemoryBank.Api.Helpers.ArticleContentPolicy.Status.NotFound)
            return view.Deleted is { } deleted
                ? $"Error: article {id} was deleted (deletedAt: {deleted.DeletedAt:o})."
                : $"Error: article {id} not found";

        var files = view.Status == BeeMemoryBank.Api.Helpers.ArticleContentPolicy.Status.Ok ? await ListFilesAsync(view.Article!) : null;
        // An agent has no passphrase and must never receive (or accidentally rewrite) the ciphertext of a protected body.
        return responseManager.ProcessResponse(ArticleReadTool.ToJson(view, content,
            "This article is password-protected (second-layer encryption). Its body can only be unlocked by a human in the web/mobile UI; agents cannot read or modify it.",
            files, JsonOpts).ToJsonString(JsonOpts));
    }

    // One entry per media item of the article, metadata only; null (so the field is omitted) when
    // there are none or the article is protected (its files are not offered, see ProtectedArticleFileError).
    // Same source as GET /api/articles/{id}/media, which applies the caller's folder scope.
    private async Task<object[]?> ListFilesAsync(BeeMemoryBank.Core.Models.Article article)
    {
        if (article.Protected)
            return null;
        var media = await mediaService.GetByArticleIdAsync(article.Id);
        if (media.Count == 0)
            return null;
        return media
            .OrderBy(m => m.CreatedAt).ThenBy(m => m.FileName, StringComparer.Ordinal)
            .Select(m => (object)new
            {
                mediaId = m.Id,
                fileName = m.FileName,
                contentType = m.ContentType,
                sizeBytes = m.FileSize,
                kind = m.Kind,
                createdAt = m.CreatedAt
            })
            .ToArray();
    }

    [McpServerTool(Name = "bee_get_tree")]
    [Description(
        "Get the folder/article tree. Unlike bee_list_articles, this includes empty folders too.\n" +
        "Returns JSON: { paths: [{ path, isSystem, isRemote, articles: [{ id, title }] }] }, sorted " +
        "alphabetically by path. Each entry represents one folder and its direct articles (no body/tags " +
        "— fetch with bee_get_article if needed). Soft-deleted folders/articles are excluded.\n" +
        "A folder shown as \"name (2)\" is a second folder that came to the same name on another device; rename it " +
        "like any folder.\n" +
        "Use 'path' to scope the view to one subtree (e.g. '/Work').\n" +
        "SCALE: against a large vault this can return tens of thousands of entries. If this call's " +
        "response looks truncated, or you only need part of the tree, narrow the call rather than " +
        "re-fetching everything: pass 'path' to scope to a subtree, pass 'depth' to limit how many " +
        "levels below 'path' are returned, and/or pass 'limit' + 'offset' to page through the entries. " +
        "When 'depth' or 'limit' is supplied, the response also includes pagination metadata " +
        "({ depth, limit, offset, total, truncated }) so you can tell whether more entries remain " +
        "(more remain while offset + paths.length < total, or while truncated=true).\n" +
        "Omitting depth/limit/offset reproduces the legacy unbounded behavior exactly (the response " +
        "is then just { paths: [...] } with no extra keys). Results are already scoped to the caller's " +
        "accessible folders; depth/limit never expose anything outside that scope.")]
    public async Task<string> GetTree(
        [Description("Path filter, e.g. '/Work'. Shows only that folder and its descendants. Omit for the whole tree.")] string? path = null,
        [Description("Max number of path levels to descend below 'path' (or below root if 'path' is omitted). null = unlimited (legacy behavior). 'path' itself is level 0, its direct children are level 1, etc.")] int? depth = null,
        [Description("Max number of folder+article entries to return in this call, after depth filtering. null = no pagination (return all matching entries). Use with 'offset' to page through large subtrees.")] int? limit = null,
        [Description("Number of matching entries to skip before the returned page (for pagination). Only meaningful together with 'limit'. Default 0.")] int offset = 0)
    {
        var result = await treeService.GetTreePathsAsync(path, depth, limit, offset);

        // Build the paths payload with the EXACT same anonymous shape callers already see,
        // so omitting depth/limit/offset stays byte-for-byte identical for existing clients.
        var pathEntries = result.Paths.Select(ArticleReadTool.TreeEntry);

        // Only attach pagination metadata when the caller actually used a limiting parameter —
        // the no-args call must keep returning exactly { "paths": [...] }.
        string json;
        if (depth.HasValue || limit.HasValue || offset != 0)
        {
            json = JsonSerializer.Serialize(new
            {
                paths = pathEntries,
                depth = result.Depth,
                limit = result.Limit,
                offset = result.Offset,
                total = result.Total,
                truncated = result.Truncated
            }, JsonOpts);
        }
        else
        {
            json = JsonSerializer.Serialize(new { paths = pathEntries }, JsonOpts);
        }
        return responseManager.ProcessResponse(json);
    }

    [McpServerTool(Name = "bee_get_article_versions")]
    [Description(
        "List version history for an article. Returns metadata only (no content).\n" +
        "Versioning is snapshot-before-write: the CURRENT article content lives on the article itself, " +
        "and each saved version is a snapshot of the state that existed BEFORE some later modification.\n" +
        "Consequence: a freshly created article returns [] until its first edit. " +
        "The first edit creates version 1 (content at creation). Every subsequent update/append/prepend/replace " +
        "adds one version. So N edits → N versions (plus the current state on the article).")]
    public async Task<string> GetArticleVersions(
        [Description("Article ID (GUID).")] Guid id)
    {
        var article = await articleService.GetMetadataAsync(id);
        if (article == null)
            return $"Error: article {id} not found";

        var versions = await versionRepo.GetByArticleIdAsync(id);
        var json = JsonSerializer.Serialize(versions.Select(v => new
        {
            id = v.Id,
            versionNumber = v.VersionNumber,
            title = v.Title,
            treePath = v.TreePath,
            createdAt = v.CreatedAt,
            updatedBy = v.UpdatedBy
        }), JsonOpts);
        return responseManager.ProcessResponse(json);
    }

    [McpServerTool(Name = "bee_get_article_version")]
    [Description(
        "Get the decrypted content of one specific historical version of an article.\n" +
        "Get valid versionNumber values from bee_get_article_versions first — passing an unknown number " +
        "returns \"Error: version N not found\". Requires an unlocked session; returns an error message " +
        "if locked.\n" +
        "Returns JSON: { id, versionNumber, title, treePath, content, createdAt, updatedBy }.")]
    [BeeMemoryBank.Api.Helpers.RequiresUnlockedSession]
    public async Task<string> GetArticleVersion(
        [Description("Article ID (GUID).")] Guid id,
        [Description("Version number, as returned by bee_get_article_versions. Starts at 1.")] int versionNumber)
    {
        var article = await articleService.GetMetadataAsync(id);
        if (article == null)
            return $"Error: article {id} not found";
        if (article.Protected)
            return "Error: this article is password-protected (second-layer encryption); version content is locked and cannot be read by agents.";

        var version = await versionRepo.GetAsync(id, versionNumber);
        if (version == null)
            return $"Error: version {versionNumber} not found for article {id}";

        if (!session.IsUnlocked)
            return "Error: session is locked. Unlock first.";

        try
        {
            var content = articleService.DecryptVersionContent(version);

            var json = JsonSerializer.Serialize(new
            {
                id = version.Id,
                versionNumber = version.VersionNumber,
                title = version.Title,
                treePath = version.TreePath,
                content,
                createdAt = version.CreatedAt,
                updatedBy = version.UpdatedBy
            }, JsonOpts);
            return responseManager.ProcessResponse(json);
        }
        catch (Exception ex)
        {
            return $"Error: {ex.Message}";
        }
    }

    [McpServerTool(Name = "bee_get_article_diff")]
    [Description(
        "Return what changed in the article since a point in time. baselineAt is compared against the version " +
        "history (snapshot-before-write: the baseline is the earliest version created after baselineAt). Returns " +
        "markdown-block-level changes ready for bee_replace_in_article, plus a similarity score; unchanged=true " +
        "when nothing changed after baselineAt.")]
    [BeeMemoryBank.Api.Helpers.RequiresUnlockedSession]
    public async Task<string> GetArticleDiff(
        [Description("Article ID (GUID).")] Guid id,
        [Description("ISO-8601 timestamp. The comparison baseline is the article's state as of this moment (see the earliest-version-after-this-time rule in the tool description).")] string baselineAt)
    {
        var article = await articleService.GetMetadataAsync(id);
        if (article == null)
            return $"Error: article {id} not found";
        if (article.Protected)
            return "Error: this article is password-protected (second-layer encryption); version content is locked and cannot be read by agents.";
        if (!session.IsUnlocked)
            return "Error: session is locked. Unlock first.";

        DateTime baselineAtParsed;
        try
        {
            baselineAtParsed = ParseTimestamp(baselineAt);
        }
        catch (Exception ex) when (ex is FormatException or ArgumentException)
        {
            return $"Error: invalid baselineAt timestamp: {ex.Message}";
        }

        string BuildResponse(object? baseline, bool unchanged, double similarity, bool tooLarge, IEnumerable<object> blocks) =>
            responseManager.ProcessResponse(JsonSerializer.Serialize(new
            {
                id,
                baseline,
                current = new { updatedAt = article.UpdatedAt },
                unchanged,
                similarity,
                tooLarge,
                blocks
            }, JsonOpts));

        var baselineVersion = await versionRepo.GetEarliestAfterAsync(id, baselineAtParsed);
        if (baselineVersion == null)
        {
            // A mirrored article keeps no earlier texts, and its time is the owner's: what counts is when the change was
            // seen here. Any other article has a version row for every text it lost, dated by this node.
            var lastChange = article.RemoteSubscriptionId != null ? article.ChangedAt ?? article.UpdatedAt : article.UpdatedAt;
            return lastChange <= baselineAtParsed
                ? BuildResponse(null, unchanged: true, similarity: 1.0, tooLarge: false, blocks: [])
                : BuildResponse(null, unchanged: false, similarity: 0.0, tooLarge: false, blocks: []);
        }

        string baselineContent;
        try
        {
            baselineContent = articleService.DecryptVersionContent(baselineVersion);
        }
        catch (Exception ex)
        {
            return $"Error: {ex.Message}";
        }

        string currentContent;
        try
        {
            currentContent = await articleService.GetContentAsync(id);
        }
        catch (InvalidOperationException ex)
        {
            return $"Error: {ex.Message}";
        }

        var diffResult = articleDiffService.Diff(baselineContent, currentContent);

        return BuildResponse(
            baseline: new { versionNumber = baselineVersion.VersionNumber, createdAt = baselineVersion.CreatedAt },
            unchanged: diffResult.Unchanged,
            similarity: diffResult.Similarity,
            tooLarge: diffResult.TooLarge,
            blocks: diffResult.Blocks.Select(b => new { op = b.Op, heading = b.Heading, old = b.Old, @new = b.New }));
    }

    [McpServerTool(Name = "bee_get_image")]
    [Description(
        "Get an image from an article. Returns the image as an inline image content block.\n" +
        "Images are automatically resized to fit within the size limit.\n" +
        "Use this to view images referenced in article content (markdown image links like ![](/api/media/{id})).")]
    [BeeMemoryBank.Api.Helpers.RequiresUnlockedSession]
    public async Task<IEnumerable<ContentBlock>> GetImage(
        [Description("Media ID (GUID) — extract from image URLs in article content, e.g. /api/media/{id}")] Guid id,
        [Description("Maximum image size in KB (100-1024). Default: 500. Lower values save context tokens.")] int maxSizeKb = 500)
    {
        if (!session.IsUnlocked)
            return [new TextContentBlock { Text = "Error: session is locked. Unlock first." }];

        var media = await mediaRepo.GetByIdAsync(id);
        if (media == null)
            return [new TextContentBlock { Text = $"Error: media {id} not found" }];

        if (media.ArticleId != null)
        {
            var article = await articleService.GetMetadataAsync(media.ArticleId.Value);
            if (article == null)
                return [new TextContentBlock { Text = "Error: access denied" }];
            if (article.Protected)
                return [new TextContentBlock { Text = ProtectedArticleFileError }];
        }

        byte[] data;
        string contentType;
        string fileName;
        try
        {
            var content = await mediaService.GetContentAsync(id);
            if (content == null)
            {
                return [new TextContentBlock { Text = $"Error: media {id} not found or access denied" }];
            }
            (data, contentType, fileName) = content.Value;
        }
        catch (KeyNotFoundException)
        {
            return [new TextContentBlock { Text = $"Error: media {id} not found" }];
        }

        maxSizeKb = Math.Clamp(maxSizeKb, 100, 1024);
        var maxBytes = maxSizeKb * 1024L;

        if (data.Length <= maxBytes)
        {
            return
            [
                new TextContentBlock { Text = $"Image: {fileName} ({contentType}, {data.Length / 1024}KB)" },
                ToImageBlock(data, contentType)
            ];
        }

        if (contentType == "image/svg+xml")
        {
            return
            [
                new TextContentBlock { Text = $"Image: {fileName} ({contentType}, {data.Length / 1024}KB)" },
                new TextContentBlock { Text = System.Text.Encoding.UTF8.GetString(data) }
            ];
        }

        try
        {
            var result = imageTranscoder.ShrinkJpegToFit(data, maxBytes);
            if (result != null)
            {
                return
                [
                    new TextContentBlock { Text = $"Image: {fileName} ({contentType}, {data.Length / 1024}KB → {result.Length / 1024}KB)" },
                    ToImageBlock(result, "image/jpeg")
                ];
            }
        }
        catch
        {
            // the image transcoder couldn't load the image
        }

        return [new TextContentBlock { Text = $"Error: image too large to fit within {maxSizeKb}KB limit" }];
    }

    // Media is wrapped by the master key, not by an article's passphrase, so a file linked to a
    // protected article (attached before it was protected, or received through sync) must not reach an
    // agent. bee_get_image and bee_get_file share this answer.
    private const string ProtectedArticleFileError =
        "Error: this file belongs to a password-protected article and can only be opened by a person in the web or mobile UI.";

    // Largest file bee_get_file returns. The bytes travel base64-encoded inside the tool result and
    // the whole result lands in the client's context, so this bounds that, not storage (uploads go to 20 MB).
    public const long MaxGetFileBytes = 10 * 1024 * 1024;

    // What an LLM API accepts as an image block. Any other file, SVG included, is sent as an embedded
    // resource: an image block with another media type makes the client's next request fail.
    private static readonly HashSet<string> ImageBlockContentTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        "image/png", "image/jpeg", "image/gif", "image/webp"
    };

    [McpServerTool(Name = "bee_get_file")]
    [Description(
        "Get a file attached to an article, as the file itself: nothing is converted, extracted or chunked.\n" +
        "Find files in the 'files' list of bee_get_article and pass the entry's mediaId as 'id'. " +
        "Or pass 'articleId' + 'fileName' instead, never both forms (an error listing the ids comes back when several " +
        "files of the article share that name).\n" +
        "Images (PNG, JPEG, GIF, WEBP) are returned unchanged as an inline image content block; every " +
        "other file as an embedded resource (blob) carrying the file name and its content type. " +
        "Files above 10 MB, and files of a password-protected article, are refused with an error; to look at a " +
        "large image use bee_get_image, which shrinks it.")]
    [BeeMemoryBank.Api.Helpers.RequiresUnlockedSession]
    public async Task<IEnumerable<ContentBlock>> GetFile(
        [Description("Media ID (GUID): the mediaId of an entry in bee_get_article's 'files' list. Omit when passing articleId + fileName.")] Guid? id = null,
        [Description("Article ID (GUID). Pass together with fileName instead of id.")] Guid? articleId = null,
        [Description("File name exactly as listed in the article's 'files'. Pass together with articleId instead of id.")] string? fileName = null)
    {
        if (!session.IsUnlocked)
            return [ErrorBlock("session is locked. Unlock first.")];

        // Exactly one selector form: 'id' alone, or 'articleId' together with 'fileName'. A mix is
        // refused rather than resolved, so a stray second selector can never pick a different file.
        var hasName = !string.IsNullOrEmpty(fileName);
        var byId = id != null && articleId == null && !hasName;
        var byName = id == null && articleId != null && hasName;
        if (!byId && !byName)
            return [ErrorBlock("pass either the media 'id' alone, or 'articleId' together with 'fileName'; not a mix of them.")];

        var mediaId = id;
        if (byName)
        {
            var named = await articleService.GetMetadataAsync(articleId.Value);
            if (named == null)
                return [ErrorBlock($"article {articleId} not found")];
            if (named.Protected)
                return [new TextContentBlock { Text = ProtectedArticleFileError }];

            var matches = (await mediaService.GetByArticleIdAsync(articleId.Value))
                .Where(m => m.FileName == fileName).ToList();
            if (matches.Count == 0)
                return [ErrorBlock($"article {articleId} has no file named '{fileName}'. List its files with bee_get_article.")];
            if (matches.Count > 1)
                return [ErrorBlock($"article {articleId} has {matches.Count} files named '{fileName}'. " +
                    $"Pass the id of the one you want: {string.Join(", ", matches.Select(m => m.Id))}.")];
            mediaId = matches[0].Id;
        }

        // The same access gate as bee_get_image: the media row and its article's folder must be
        // visible to the caller, and a deleted article's files are not served.
        var media = await mediaRepo.GetByIdAsync(mediaId.Value);
        if (media == null)
            return [ErrorBlock($"media {mediaId} not found")];

        if (media.ArticleId != null)
        {
            var article = await articleService.GetMetadataAsync(media.ArticleId.Value);
            if (article == null)
                return [ErrorBlock("access denied")];
            if (article.Protected)
                return [new TextContentBlock { Text = ProtectedArticleFileError }];
        }

        // Refuse before loading and decrypting anything: on the larger of the size the row claims and the
        // size the stored blob really has (the database reports its length without reading it). The
        // decrypted length is checked once more below.
        var size = Math.Max(media.FileSize, await mediaService.GetStoredSizeAsync(media) ?? 0);
        if (size > MaxGetFileBytes)
            return [FileTooLargeBlock(media.FileName, size)];

        var content = await mediaService.GetContentAsync(mediaId.Value);
        if (content == null)
            return [ErrorBlock($"media {mediaId} not found or access denied")];
        var (data, contentType, name) = content.Value;
        if (data.Length > MaxGetFileBytes)
            return [FileTooLargeBlock(name, data.Length)];

        ContentBlock file = ImageBlockContentTypes.Contains(contentType)
            ? ToImageBlock(data, contentType)
            : new EmbeddedResourceBlock
            {
                Resource = BlobResourceContents.FromBytes(
                    data, $"bee-media://{media.Id}/{Uri.EscapeDataString(name)}", contentType)
            };
        return [new TextContentBlock { Text = $"File: {name} ({contentType}, {data.Length} bytes)" }, file];
    }

    private static TextContentBlock ErrorBlock(string message) => new() { Text = $"Error: {message}" };

    private static TextContentBlock FileTooLargeBlock(string fileName, long sizeBytes) =>
        ErrorBlock($"file '{fileName}' is {sizeBytes} bytes, above the {MaxGetFileBytes} bytes " +
                   $"({MaxGetFileBytes / (1024 * 1024)} MB) limit of bee_get_file.");

    private static ImageContentBlock ToImageBlock(byte[] imageBytes, string mimeType)
    {
        var base64 = Convert.ToBase64String(imageBytes);
        return new ImageContentBlock
        {
            Data = new ReadOnlyMemory<byte>(System.Text.Encoding.UTF8.GetBytes(base64)),
            MimeType = mimeType
        };
    }
}
