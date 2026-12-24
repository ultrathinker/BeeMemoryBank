using System.ComponentModel;
using BeeMemoryBank.Api.Helpers;
using BeeMemoryBank.Api.Tools;
using BeeMemoryBank.Core.Models;
using BeeMemoryBank.Core.Services;
using Microsoft.Extensions.Logging;
using ModelContextProtocol.Server;

namespace BeeMemoryBank.Api.McpTools;

[McpServerToolType]
public class BeeWriteTools(
    ArticleService articleService,
    BeeMemoryBank.Core.Interfaces.IFolderRepository folderRepo,
    BeeMemoryBank.Core.Interfaces.IArticleRepository articleRepo,
    FolderService folderSvc,
    CopyService copySvc,
    CallerScopeHolder scopeHolder,
    ILogger<BeeWriteTools> logger,
    McpResponseManager responseManager)
{
    private const int LargeContentThreshold = 5000;

    [McpServerTool(Name = "bee_copy_to")]
    [Description(
        "Deep-copy an article OR folder to a target location. Pass an article ID with targetFolderPath, " +
        "or a folder ID with targetParentPath. Result: brand-new article/folder (new GUID, re-encrypted " +
        "with current user's master key, no metadata link to the source). Title/name collisions in target " +
        "are auto-resolved with a ' (N)' suffix. Returns the new ID.")]
    [BeeMemoryBank.Api.Helpers.RequiresUnlockedSession]
    public async Task<string> CopyTo(
        [Description("ID of the article or folder to copy (GUID).")] Guid sourceId,
        [Description("For articles: target folder path. For folders: target parent path. Use '/' for root.")] string targetPath)
    {
        try
        {
            // Distinguish article vs folder by ID lookup order.
            var article = await articleRepo.GetByIdAsync(sourceId);
            if (article != null)
            {
                if (article.Protected)
                    return "Error: this article is password-protected (second-layer encryption); agents cannot copy it. A human can copy it from the web/mobile UI.";
                var newId = await copySvc.CopyArticleAsync(sourceId, targetPath);
                return $"Copied article to {targetPath}. New ID: {newId}";
            }
            var folder = await folderRepo.GetByIdAsync(sourceId);
            if (folder != null)
            {
                var newId = await copySvc.CopyFolderAsync(sourceId, targetPath);
                return $"Copied folder to {targetPath}. New folder ID: {newId}";
            }
            return $"Error: no article or folder found with ID {sourceId}";
        }
        catch (UnauthorizedAccessException ex)
        {
            WriteAclDenial.TryClassify(ex, out var kind, out var path);
            return kind == WriteAclDenialKind.ReadOnly
                ? $"Access denied: target folder '{path}' is read-only for your user."
                : "Access denied: target folder is restricted for this agent.";
        }
        catch (InvalidOperationException ex)
        {
            return $"Error: {ex.Message}";
        }
    }

    [McpServerTool(Name = "bee_save_article")]
    [Description(
        "Create a new article in the knowledge base.\n" +
        "Missing folders in treePath are created automatically — pass '/A/B/C' and A, B, C are created " +
        "as needed. Returns plain-text confirmation with the new article id (not JSON).\n" +
        "IMPORTANT: if content comes from an existing file on disk, DO NOT read it into context. " +
        "Call bee_get_upload_script to get a script that uploads directly from disk (zero context tokens).")]
    [BeeMemoryBank.Api.Helpers.RequiresUnlockedSession]
    public Task<string> SaveArticle(
        [Description("Article title — short and descriptive.")] string title,
        [Description("Tree path where the article belongs, e.g. '/Work/Dev' or '/Personal'. Missing folders are auto-created.")] string treePath,
        [Description("Article content in Markdown format. Stored encrypted.")] string content,
        [Description("Tags for categorization. Pass as a JSON array of strings: [\"tag1\", \"tag2\"]. NOT a comma-separated string. Optional, omit if not needed. Duplicates are ignored.")] List<string> tags = null!,
        [Description(RequestIdDescription)] string? requestId = null) =>
        responseManager.OnceAsync("bee_save_article", requestId, new { title, treePath, content, tags }, async () =>
        {
            var written = await Writes.CreateAsync(title, treePath, tags ?? [], content);
            if (!written.Ok)
                return (written.Problem switch
                {
                    WriteProblem.ReadOnly => ReadOnlyFolder(written.Path),
                    WriteProblem.Restricted => "Access denied: target folder is restricted for this agent.",
                    _ => $"Error: {written.Message}",
                }, false);

            var article = written.Article!;
            var result = $"Created article {article.Id}: {article.Title} in {article.TreePath}";
            if (content.Length > LargeContentThreshold)
                result += $"\n\n💡 Large content ({content.Length} chars). If this came from a file on disk, " +
                          "use bee_get_upload_script next time for zero-context uploads.";
            return (result, true);
        });

    private const string RequestIdDescription =
        "Optional. An id of your choice for this one write. If the same call is repeated with the same requestId within ten minutes " +
        "(a retry after a timeout), nothing is written again and the first answer is returned. Use a new id for every new write.";

    private ArticleWriteTool Writes => new(articleService);

    private static string ReadOnlyFolder(string? path) =>
        $"Access denied: folder '{path}' is read-only for your user. Use bee_copy_to to copy the content into a writable folder.";

    // How a write to an existing article that did not happen is told to an agent.
    private static string Refusal(Guid id, WriteResult written) => written.Problem switch
    {
        WriteProblem.NotFound => $"Error: article {id} not found",
        WriteProblem.Protected => "Error: this article is password-protected (second-layer encryption); agents cannot change its body. A human must edit it in the web/mobile UI.",
        WriteProblem.ReadOnly => ReadOnlyFolder(written.Path),
        WriteProblem.Restricted => "Access denied: article is in a restricted folder for this agent.",
        WriteProblem.NotAVersion => $"Error: {VersionConflictMessage.NotAVersion}",
        _ => $"Error: {written.Message}",
    };

    [McpServerTool(Name = "bee_update_article")]
    [Description(
        "Update an existing article. Content is fully replaced, not appended — read with bee_get_article, " +
        "modify, then save the full content. Only provided fields are updated; omitted fields are untouched.\n" +
        "Side effect: every call that changes content creates a new version snapshotting the PRIOR content " +
        "(see bee_get_article_versions). For cheaper edits without resending the whole body, use " +
        "bee_append_to_article / bee_prepend_to_article / bee_replace_in_article.\n" +
        "Returns plain-text confirmation (not JSON).")]
    [BeeMemoryBank.Api.Helpers.RequiresUnlockedSession]
    public async Task<string> UpdateArticle(
        [Description("Article ID (GUID).")] Guid id,
        [Description("New title. Omit (null) to keep current.")] string? title = null,
        [Description("New tree path. Missing folders are auto-created. Omit (null) to keep current.")] string? treePath = null,
        [Description("New full content in Markdown. Replaces the entire previous body. Omit (null) to keep current.")] string? content = null,
        [Description("New tag list. Replaces ALL current tags. Pass as a JSON array of strings: [\"tag1\", \"tag2\"]. NOT a comma-separated string. Omit to keep current tags. Pass empty array [] to clear every tag.")] List<string> tags = null!,
        [Description(BeeMemoryBank.Api.Helpers.VersionConflictMessage.ParameterDescription)] string? expectedVersion = null)
    {
        var written = await Writes.UpdateAsync(id, title, treePath, tags, content, expectedVersion);
        return written.Ok ? $"Updated article {id}" : Refusal(id, written);
    }

    /// <summary>Why a rename or move cannot be made, in words the caller can act on; null when nothing is in the way.</summary>
    private async Task<string?> FolderPathRefusalAsync(BeeMemoryBank.Core.Models.Folder folder, string newPath)
    {
        var (closedSubfolder, nameTaken) = await folderSvc.PathChangeBlockersAsync(folder.Id, newPath);
        // Which closed folder it is, is not said: the caller may not be allowed to know of it.
        return closedSubfolder ? "Access denied: this folder contains a folder you may not change, so it cannot be renamed or moved."
            : nameTaken ? "Error: a folder with this name already exists there."
            : null;
    }

    [McpServerTool(Name = "bee_move_folder")]
    [Description(
        "Move a folder (and all its articles) to a new parent folder.\n" +
        "Single SQL operation — fast even for folders with hundreds of articles.\n" +
        "Example: bee_move_folder path=/Work/Docs newParentPath=/Archive → folder becomes /Archive/Docs.\n" +
        "The folder name stays the same, only the parent changes.")]
    [BeeMemoryBank.Api.Helpers.RequiresUnlockedSession]
    public async Task<string> MoveFolder(
        [Description("Current full path of the folder to move, e.g. /Work/Docs")] string path,
        [Description("Full path of the destination parent folder, e.g. /Archive")] string newParentPath)
    {
        if (FolderService.MoveParent(newParentPath) is not { } newParent)
            return "Error: " + FolderService.BadMoveParent;

        try
        {
            var folder = await folderRepo.GetByPathAsync(path);
            if (folder == null)
                return $"Error: folder '{path}' not found";

            if (await FolderPathRefusalAsync(folder, await folderSvc.MoveTargetAsync(folder, newParent)) is { } refusal)
                return refusal;
            var newPath = await folderSvc.MoveAsync(folder.Id, newParent);
            return $"Moved folder '{path}' → '{newPath}'";
        }
        catch (UnauthorizedAccessException ex)
        {
            WriteAclDenial.TryClassify(ex, out var kind, out var deniedPath);
            return kind == WriteAclDenialKind.ReadOnly
                ? $"Access denied: folder '{deniedPath}' is read-only for your user. Use bee_copy_to to copy the content into a writable folder."
                : "Access denied: source or destination folder is restricted for this agent.";
        }
        catch (ArgumentException ex)
        {
            return $"Error: {ex.Message}";
        }
    }

    [McpServerTool(Name = "bee_rename_folder")]
    [Description(
        "Rename a folder. All articles and subfolders keep their relative structure.\n" +
        "Single atomic operation — fast even for folders with hundreds of articles.\n" +
        "Example: bee_rename_folder path=/Work/OldName newName=NewName → folder becomes /Work/NewName.")]
    [BeeMemoryBank.Api.Helpers.RequiresUnlockedSession]
    public async Task<string> RenameFolder(
        [Description("Current full path of the folder to rename, e.g. /Work/OldName")] string path,
        [Description("New name for the folder (just the name, not a full path), e.g. NewName")] string newName)
    {
        try
        {
            var folder = await folderRepo.GetByPathAsync(path);
            if (folder == null)
                return $"Error: folder '{path}' not found";

            var parentPath = folder.ParentPath ?? "";
            var resolvedNewPath = parentPath.TrimEnd('/') + "/" + newName;

            if (await FolderPathRefusalAsync(folder, resolvedNewPath) is { } refusal)
                return refusal;
            var renamed = await folderSvc.RenameAsync(folder.Id, newName);
            return $"Renamed folder '{path}' → '{renamed}'";
        }
        catch (UnauthorizedAccessException ex)
        {
            WriteAclDenial.TryClassify(ex, out var kind, out var deniedPath);
            return kind == WriteAclDenialKind.ReadOnly
                ? $"Access denied: folder '{deniedPath}' is read-only for your user. Use bee_copy_to to copy the content into a writable folder."
                : "Access denied: folder is restricted for this agent.";
        }
        catch (ArgumentException ex)
        {
            return $"Error: {ex.Message}";
        }
    }

    [McpServerTool(Name = "bee_delete_article")]
    [Description(
        "Soft-delete an article. Two-step for safety: first call returns a warning, pass confirm=true to execute.\n" +
        "After soft-delete the article disappears from bee_list_articles, bee_get_article, bee_search etc. — " +
        "they all return \"not found\". Data is still on disk and can be restored from the Web UI; there is " +
        "currently NO MCP tool to list or restore soft-deleted articles, so use with care.\n" +
        "Returns plain-text confirmation.")]
    [BeeMemoryBank.Api.Helpers.RequiresUnlockedSession]
    public async Task<string> DeleteArticle(
        [Description("Article ID (GUID).")] Guid id,
        [Description("Must be true to actually delete. Default false = dry-run that returns a warning.")] bool confirm = false)
    {
        if (!confirm)
            return $"Warning: This will soft-delete article {id}. Set confirm=true to proceed.";

        var written = await Writes.DeleteAsync(id);
        return written.Ok ? $"Deleted article {id}" : Refusal(id, written);
    }

    [McpServerTool(Name = "bee_delete_folder")]
    [Description(
        "Soft-delete an empty folder. Refuses with a count of blockers if the folder still contains any " +
        "articles or subfolders — move/delete them first (use bee_get_tree to inspect contents).\n" +
        "Two-step: pass confirm=true to execute. Soft-deleted folders can be restored from the Web UI; " +
        "there is currently NO MCP tool to list or restore soft-deleted folders.\n" +
        "Returns plain-text confirmation.")]
    [BeeMemoryBank.Api.Helpers.RequiresUnlockedSession]
    public async Task<string> DeleteFolder(
        [Description("Full path of the folder to delete, e.g. '/Work/OldProject'.")] string path,
        [Description("Must be true to actually delete. Default false = dry-run that returns a warning.")] bool confirm = false)
    {
        if (!confirm)
            return $"Warning: This will delete folder '{path}'. Set confirm=true to proceed.";

        try
        {
            var folder = await folderRepo.GetByPathAsync(path);
            if (folder == null)
                return $"Error: folder '{path}' not found";

            // Emptiness must be checked against the TRUE contents, not this caller's
            // ACL-filtered view. GetChildrenAsync/ListAsync apply the ambient scope's FilterFolders/
            // FilterArticles -- a folder whose only contents are hidden from this caller (e.g. a
            // deny rule on a descendant subtree) would otherwise read as "empty" and get deleted,
            // silently orphaning the hidden subtree (it stays on disk, but its parent is gone and
            // nothing can navigate to it any more). Swap to System scope for JUST this read; the
            // caller's own authorization to perform the delete is still enforced separately, by
            // folderRepo.SoftDeleteAsync's ACL check on `path` itself below.
            // Read the TRUE contents (see above) — bounded to this read; the caller's own
            // authorization to delete `path` is still enforced separately below.
            var (children, articles) = await scopeHolder.RunAsSystemAsync(async () =>
                (await folderRepo.GetChildrenAsync(path), await articleService.ListAsync(path)));
            if (children.Count > 0 || articles.Count > 0)
            {
                // Report both counts in one message so the caller sees the full picture,
                // not just the first blocker.
                var parts = new List<string>();
                if (children.Count > 0) parts.Add($"{children.Count} subfolder(s)");
                if (articles.Count > 0) parts.Add($"{articles.Count} article(s)");
                return $"Error: folder '{path}' is not empty: {string.Join(" and ", parts)}. Move or delete them first.";
            }

            // FolderService.DeleteAsync, not the repository. The repository call carries the ACL
            // check and nothing else: it emits no folder_delete event, so the folder vanished here
            // and lived on every peer forever, and it skips EnsureDeletableAsync, so an agent
            // could delete a reserved system folder that happened to be empty. The service is the
            // only place that does both.
            await folderSvc.DeleteAsync(folder.Id);
            return $"Deleted folder '{path}'";
        }
        catch (UnauthorizedAccessException ex)
        {
            WriteAclDenial.TryClassify(ex, out var kind, out var deniedPath);
            return kind == WriteAclDenialKind.ReadOnly
                ? $"Access denied: folder '{deniedPath}' is read-only for your user. Use bee_copy_to to copy the content into a writable folder."
                : "Access denied: folder is restricted for this agent.";
        }
        catch (Exception ex)
        {
            return $"Error: {ex.Message}";
        }
    }

    [McpServerTool(Name = "bee_replace_in_article")]
    [Description(
        "Find and replace exact text in a single article, without needing to read its full body first. " +
        "Matching is case-sensitive and substring-based (NOT regex).\n" +
        "Parameter names are 'search' and 'replace' — NOT old_string/new_string or oldString/newString " +
        "(those are local file-editing tool conventions, not this API).\n" +
        "Always returns \"Replaced N occurrence(s) ...\" where N ≥ 0; parse by looking for the leading number. " +
        "When N=0 the article is NOT modified (no version created, no updatedAt change).\n" +
        "Pass expectedCount when you mean a certain number of matches: with any other number nothing is changed.\n" +
        "Swapping search and replace does not undo a replacement if the replacement text was in the article before; the previous " +
        "text is in bee_get_article_versions.\n" +
        "For bulk edits across many articles: use bee_search_content to find candidates, then call this for each.")]
    [BeeMemoryBank.Api.Helpers.RequiresUnlockedSession]
    public async Task<string> ReplaceInArticle(
        [Description("Article ID (GUID).")] Guid id,
        [Description("Exact text to find (case-sensitive).")] string search,
        [Description("Text to replace each occurrence with.")] string replace,
        [Description(BeeMemoryBank.Api.Helpers.VersionConflictMessage.ParameterDescription)] string? expectedVersion = null,
        [Description("Optional. The number of matches you expect: if the article holds another number, nothing is changed and the answer says how many there are.")] int? expectedCount = null)
    {
        if (string.IsNullOrEmpty(search))
            return "Error: search text cannot be empty.";
        if (search == replace)
            return "Error: search and replace texts are identical.";
        if (expectedCount < 0)
            return "Error: expectedCount cannot be negative.";

        var written = await Writes.ReplaceAsync(id, search, replace, expectedVersion, expectedCount);
        if (written.Problem == WriteProblem.CountMismatch)
            return $"Error: expected {expectedCount} occurrence(s) of \"{Truncate(search, 50)}\" in article {id}, found {written.Number}. Nothing was changed.";
        if (!written.Ok)
            return Refusal(id, written);

        // Unified response: "Replaced N occurrence(s)" for any N >= 0 so MCP clients parse one format.
        return written.Number == 0
            ? $"Replaced 0 occurrence(s) of \"{Truncate(search, 50)}\" in article {id} ({written.Article!.Title})."
            : $"Replaced {written.Number} occurrence(s) of \"{Truncate(search, 50)}\" → \"{Truncate(replace, 50)}\" in article {id} ({written.Article!.Title}).";
    }

    private static string Truncate(string s, int maxLen) =>
        s.Length <= maxLen ? s : s[..maxLen] + "...";

    [McpServerTool(Name = "bee_append_to_article")]
    [Description(
        "Append text to the end of an article without reading its full content. Saves tokens — no need to " +
        "fetch and resend the whole body. Use for adding sections, log entries, notes. For editing existing " +
        "text use bee_replace_in_article or bee_update_article.\n" +
        "Side effect: creates a new version snapshotting the PRIOR content.\n" +
        "Returns plain-text confirmation with the new article size.")]
    [BeeMemoryBank.Api.Helpers.RequiresUnlockedSession]
    public Task<string> AppendToArticle(
        [Description("Article ID (GUID).")] Guid id,
        [Description("Text to append at the end. A blank line is inserted between existing content and this text.")] string text,
        [Description(BeeMemoryBank.Api.Helpers.VersionConflictMessage.ParameterDescription)] string? expectedVersion = null,
        [Description(RequestIdDescription)] string? requestId = null) =>
        responseManager.OnceAsync("bee_append_to_article", requestId, new { id, text, expectedVersion }, async () =>
        {
            var written = await Writes.AppendAsync(id, text, expectedVersion);
            return written.Ok
                ? (responseManager.ProcessResponse($"Appended to article {id}. New size: {written.Number} chars."), true)
                : (Refusal(id, written), false);
        });

    [McpServerTool(Name = "bee_prepend_to_article")]
    [Description(
        "Prepend text to the beginning of an article without reading its full content. Saves tokens — no need " +
        "to fetch and resend the whole body. Use for adding summaries, warnings, headers. For editing existing " +
        "text use bee_replace_in_article or bee_update_article.\n" +
        "Side effect: creates a new version snapshotting the PRIOR content.\n" +
        "Returns plain-text confirmation with the new article size.")]
    [BeeMemoryBank.Api.Helpers.RequiresUnlockedSession]
    public async Task<string> PrependToArticle(
        [Description("Article ID (GUID).")] Guid id,
        [Description("Text to insert at the beginning. A blank line is inserted between this text and the existing content.")] string text,
        [Description(BeeMemoryBank.Api.Helpers.VersionConflictMessage.ParameterDescription)] string? expectedVersion = null)
    {
        var written = await Writes.PrependAsync(id, text, expectedVersion);
        return written.Ok
            ? responseManager.ProcessResponse($"Prepended to article {id}. New size: {written.Number} chars.")
            : Refusal(id, written);
    }
}
