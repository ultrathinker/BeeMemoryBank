using System.Text.Json;
using BeeMemoryBank.Web.Models;
using BeeMemoryBank.Web.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace BeeMemoryBank.Web.Pages.Article;

[Authorize]
public class EditModel(ApiClient api) : PageModel
{
    public Guid? ArticleId { get; private set; }
    public string TreePath { get; set; } = "/";
    public string Title { get; set; } = "";
    public new string Content { get; set; } = "";
    public string ConceptTagsRaw { get; set; } = "";
    public DateTime? LastModified { get; private set; }
    // The version of the article the form was filled from: the save is refused when the article has moved on.
    public string? Version { get; private set; }
    // The folder the form was filled with. The save sends the folder only when the person changed it.
    public string OriginalTreePath { get; private set; } = "/";
    // What the server holds, when it differs from the form (after a save that did not go through): the draft and the
    // "unsaved changes" question are judged against it.
    public string SavedTitle { get; private set; } = "";
    public string SavedContent { get; private set; } = "";
    // Set when the article or its text or tags could not be read: the page then shows only this, and no form.
    public string? LoadError { get; private set; }
    // Set when somebody else changed the article while this person was editing it.
    public ArticleConflictDto? Conflict { get; private set; }
    public bool IsNew => ArticleId == null;
    public bool IsProtected { get; private set; }
    // Protected AND not unlockable from the recent-unlock cache → show the passphrase gate.
    public bool IsLocked { get; private set; }
    // Seconds the node still remembers the password of this protected article (null: nothing is remembered, or the article is not protected).
    public int? UnlockExpiresInSeconds { get; private set; }
    // The time this article keeps its password for after each unlock or save: 15 min unless the person chose another (the slider of the strip).
    public int? UnlockDurationSeconds { get; private set; }
    public string? ErrorMessage { get; set; }
    // Existing article: its current file attachments (uploaded straight onto the article).
    public List<MediaDto> Attachments { get; private set; } = [];
    // New article: files uploaded before the article exists, as the JSON the page posts back in
    // the hidden "pendingAttachments" field ([{id,fileName,fileSize}]). Round-tripped so a failed
    // create re-renders the same list instead of silently dropping the uploads.
    public string PendingAttachmentsJson { get; private set; } = "[]";

    private record PendingAttachment(Guid Id, string FileName, long FileSize);
    private static readonly JsonSerializerOptions PendingJsonOpts = new(JsonSerializerDefaults.Web);

    public async Task<IActionResult> OnGetAsync(Guid? id, string? treePath)
    {
        if (id.HasValue)
        {
            ArticleId = id;
            var article = await api.GetArticleAsync(id.Value);
            if (article == null)
                return Unreadable("The article could not be loaded. It may have been removed, or you may no longer have access to it.");

            TreePath = OriginalTreePath = article.TreePath;
            Title = SavedTitle = article.Title;
            LastModified = article.UpdatedAt;
            Version = article.Version;
            IsProtected = article.Protected;

            // Read-only ACL: forward to View page with a one-time flash.
            var perms = await api.GetFolderPermissionsAsync(article.TreePath);
            if (perms != null && perms.IsReadOnly)
            {
                TempData["FlashMessage"] = "This article is in a read-only folder for your user.";
                return Redirect($"/Article/View?id={id.Value}");
            }

            // edit-content returns plaintext for a non-protected article OR for a protected one
            // that was unlocked recently by this user (server-side cache → no re-prompt).
            var ec = await api.GetEditContentAsync(id.Value);
            if (ec is { Unlocked: true })
            {
                Content = ec.Content ?? "";
                UnlockExpiresInSeconds = article.Protected ? ec.UnlockExpiresInSeconds : null;
                UnlockDurationSeconds = article.Protected ? ec.UnlockDurationSeconds : null;
            }
            else if (!article.Protected)
            {
                // Non-protected but the helper failed for some reason — fall back to the normal path. A text that
                // cannot be read gives no form: an empty editor, saved, would replace the article with nothing.
                var c = await api.GetArticleContentAsync(id.Value);
                if (c == null) return Unreadable("The text of the article could not be loaded, so it cannot be edited now. Try again.");
                Content = c.Content;
            }
            // Protected + not unlocked → leave Content empty and show the passphrase gate.
            IsLocked = article.Protected && (ec is null || !ec.Unlocked);
            SavedContent = Content;

            if (article is { Protected: false })
            {
                var media = await api.ListMediaAsync(id.Value) ?? [];
                Attachments = media.Where(m => m.Kind == "attachment").ToList();
            }
            var ct = await api.GetArticleConceptTagsAsync(id.Value);
            if (ct == null) return Unreadable("The tags of the article could not be loaded, so it cannot be edited now. Try again.");
            ConceptTagsRaw = string.Join(", ", ct);
        }
        else
        {
            TreePath = OriginalTreePath = treePath ?? "/";
            // Block creating a new article inside a read-only folder.
            var perms = await api.GetFolderPermissionsAsync(TreePath);
            if (perms != null && perms.IsReadOnly)
            {
                TempData["FlashMessage"] = $"Folder {TreePath} is read-only for your user.";
                return Redirect($"/Folder?path={Uri.EscapeDataString(TreePath)}");
            }
        }
        return Page();
    }

    private IActionResult Unreadable(string why)
    {
        LoadError = why;
        return Page();
    }

    public async Task<IActionResult> OnPostAsync(
        Guid? id, string? treePath, string title, string? content, string? conceptTags,
        string? passphrase = null, string? hint = null, string? pendingAttachments = null,
        string? version = null, string? originalTreePath = null)
    {
        var body = content ?? "";

        ArticleId = id;
        TreePath = treePath ?? "/";
        OriginalTreePath = originalTreePath ?? TreePath;
        Version = version;
        Title = title ?? "";
        Content = body;
        ConceptTagsRaw = conceptTags ?? "";

        var ctList = string.IsNullOrWhiteSpace(conceptTags)
            ? new List<string>()
            : conceptTags.Split(',').Select(t => t.Trim()).Where(t => t.Length > 0).ToList();

        if (id.HasValue)
        {
            // A form sends every line ending as CR LF: a text that differs from the stored one in that alone was not
            // edited, and is not sent.
            var stored = await api.GetEditContentAsync(id.Value);
            var text = stored is { Unlocked: true, Content: not null } && SameLines(stored.Content, body) ? null : body;
            var (updated, status, error, conflict) = await api.SaveArticleAsync(
                id.Value, title, TreePath == OriginalTreePath ? null : TreePath, text, ctList, version);
            if (updated != null)
                return Redirect($"/Article/View?id={id.Value}&saved=1");

            if (conflict != null)
            {
                // Nothing was written. The form keeps what was typed; saving it now is a choice made with both in view.
                Conflict = conflict;
                Version = conflict.CurrentVersion;
                if (TreePath == OriginalTreePath) TreePath = conflict.CurrentTreePath;
                OriginalTreePath = conflict.CurrentTreePath;
                SavedTitle = conflict.CurrentTitle;
                SavedContent = conflict.CurrentContent ?? "";
                return Page();
            }

            ErrorMessage = FriendlyError(status, error, "save");
            var saved = await api.GetArticleAsync(id.Value);
            SavedTitle = saved?.Title ?? "";
            SavedContent = saved is { Protected: false } ? (await api.GetArticleContentAsync(id.Value))?.Content ?? "" : "";
            return Page();
        }
        else
        {
            var pending = ParsePending(pendingAttachments);
            PendingAttachmentsJson = JsonSerializer.Serialize(pending, PendingJsonOpts);
            var (article, status, error) = await api.CreateArticleWithErrorAsync(
                title, treePath ?? "/", body,
                string.IsNullOrWhiteSpace(passphrase) ? null : passphrase,
                string.IsNullOrWhiteSpace(hint) ? null : hint,
                pending.Count > 0 ? pending.Select(p => p.Id).ToList() : null,
                ctList);
            if (article != null)
                return Redirect($"/Article/View?id={article.Id}&saved=1");
            ErrorMessage = FriendlyError(status, error, "create");
            return Page();
        }
    }

    private static bool SameLines(string first, string second) =>
        first.ReplaceLineEndings("\n") == second.ReplaceLineEndings("\n");

    private static List<PendingAttachment> ParsePending(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return [];
        try
        {
            return (JsonSerializer.Deserialize<List<PendingAttachment>>(json, PendingJsonOpts) ?? [])
                .Where(p => p.Id != Guid.Empty)
                .DistinctBy(p => p.Id)
                .ToList();
        }
        catch (JsonException)
        {
            return [];
        }
    }

    private static string FriendlyError(int status, string? error, string verb)
    {
        if (status == 403)
            return error ?? $"You don't have permission to {verb} this article.";
        if (status == 401)
            return "Your session has expired. Please log in again.";
        if (!string.IsNullOrWhiteSpace(error)) return error!;
        return $"Failed to {verb} article (HTTP {status}).";
    }
}
