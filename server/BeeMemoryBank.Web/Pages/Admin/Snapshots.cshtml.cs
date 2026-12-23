using BeeMemoryBank.Web.Models;
using BeeMemoryBank.Web.Services;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Mvc.ModelBinding;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Net.Http.Headers;

namespace BeeMemoryBank.Web.Pages.Admin;

[RequireUploadHeaderToken]
[DisableFormValueModelBindingForUpload]
public class SnapshotsModel(ApiClient api) : AdminPageModel(api)
{
    public List<SnapshotDto>? Snapshots { get; private set; }

    /// <summary>The trusted nodes: the restore dialog says how many would forget this node and how many have auto-restore switched on.</summary>
    public List<WhitelistEntryDto>? Whitelist { get; private set; }

    /// <summary>What became of the last restore of the whole network, when it failed: the page where it was started says so.</summary>
    public string? NetworkRestoreFailure { get; private set; }

    /// <summary>
    /// The trusted full nodes that last reported a version older than this one. A network restore is applied by each node with its own code, so it may
    /// not go through there; the dialog names them and leaves the decision to the person.
    /// </summary>
    public IReadOnlyList<string> OlderNodes => OlderThan(Whitelist ?? [], BeeMemoryBank.Hosting.AssemblyVersion.Of(typeof(Program).Assembly));

    public static IReadOnlyList<string> OlderThan(IEnumerable<WhitelistEntryDto> nodes, string current) =>
        Parse(current) is not { } own
            ? []
            : nodes.Where(n => n.Status == "A" && !BeeMemoryBank.Core.Models.BlindNodeId.IsBlind(n.NodeId)
                               && Parse(n.ReportedAppVersion) is { } theirs && theirs < own)
                .Select(n => $"{n.DisplayName} ({n.ReportedAppVersion})")
                .ToList();

    private static Version? Parse(string? version) =>
        Version.TryParse(version?.Split('-', '+')[0], out var parsed) ? parsed : null;

    public async Task OnGetAsync()
    {
        await Task.WhenAll(
            Api.GetSnapshotsAsync().ContinueWith(t => Snapshots = t.Result),
            Api.GetWhitelistAsync().ContinueWith(t => Whitelist = t.Result),
            Api.GetRestoreProgressAsync().ContinueWith(t => NetworkRestoreFailure = t.Result is { CurrentStep: "Failed" } failed ? failed.ErrorMessage : null));
    }

    public async Task<IActionResult> OnPostCreateSnapshotAsync()
    {
        var snap = await Api.CreateSnapshotAsync();
        return snap != null
            ? Back(msg: "Snapshot created")
            : Back(err: "Failed to create snapshot");
    }

    public async Task<IActionResult> OnPostDeleteSnapshotAsync(string fileName)
    {
        var ok = await Api.DeleteSnapshotAsync(fileName);
        return ok
            ? Back(msg: "Snapshot deleted")
            : Back(err: "Failed to delete snapshot");
    }

    public async Task<IActionResult> OnPostUploadSnapshotAsync()
    {
        // Stream multipart part-by-part directly to the API so the uploaded snapshot never sits in the OS temp folder on the Web host.
        if (!MediaTypeHeaderValue.TryParse(Request.ContentType, out var contentType)
            || !contentType.MediaType.Equals("multipart/form-data", StringComparison.OrdinalIgnoreCase)
            || HeaderUtilities.RemoveQuotes(contentType.Boundary).Value is not { Length: > 0 } boundary)
            return BadRequest("Upload failed");

        var parts = new MultipartReader(boundary, Request.Body);
        while (await parts.ReadNextSectionAsync(HttpContext.RequestAborted) is { } part)
        {
            if (!ContentDispositionHeaderValue.TryParse(part.ContentDisposition, out var disposition)
                || !(disposition.FileName.HasValue || disposition.FileNameStar.HasValue))
                continue;
            var name = HeaderUtilities.RemoveQuotes(disposition.FileNameStar.HasValue ? disposition.FileNameStar : disposition.FileName).Value ?? "snapshot.tar.gz";
            var result = await Api.UploadSnapshotAsync(part.Body, name, HttpContext.RequestAborted);
            if (result == null) return BadRequest("Upload failed");
            return new JsonResult(result);
        }

        return BadRequest("Upload failed");
    }

    public async Task<IActionResult> OnPostInitiateNetworkRestoreAsync(string fileName, string? masterPassword)
    {
        // Restoring every node is the most destructive thing this page offers: the password is asked for
        // again, as it is for a restore of this node alone.
        if (string.IsNullOrEmpty(masterPassword))
            return new JsonResult(new { error = "Enter the master password to confirm the restore." }) { StatusCode = 400 };

        var (ok, eventId, error) = await Api.InitiateNetworkRestoreAsync(fileName, masterPassword);
        if (!ok) return new JsonResult(new { error }) { StatusCode = 400 };
        return new JsonResult(new { eventId });
    }

    public async Task<IActionResult> OnGetDownloadSnapshotAsync(string fileName)
    {
        var result = await Api.DownloadSnapshotAsync(fileName);
        if (result == null || !result.IsSuccessStatusCode)
            return Back(err: "Failed to download snapshot");

        var stream = await result.Content.ReadAsStreamAsync();
        return new FileStreamResult(new DisposingStreamWrapper(stream, result), "application/gzip") { FileDownloadName = fileName };
    }

    /// <summary>
    /// Restores this node only: it becomes a new node (the network restore has its own handler). On success the
    /// user lands on the sign-in page, which says what happened — the vault is locked after a restore, and the
    /// node is a new one that the other devices have to be joined to again.
    /// </summary>
    public async Task<IActionResult> OnPostRestoreSnapshotAsync(
        string fileName, string? masterPassword, bool createBackupFirst = true, string? mode = null)
    {
        // Nothing but a restore of this node is served here, and a value nobody defined is refused rather than read as the default.
        if (!RestoreModes.IsStandalone(mode))
            return Back(err: "Unknown restore mode. Restoring the whole network is started from the Restore dialog with that option chosen.");
        if (string.IsNullOrEmpty(masterPassword))
            return Back(err: "Enter the master password to confirm the restore.");

        var (ok, error, _, warnings) = await Api.RestoreSnapshotAsync(fileName, masterPassword, createBackupFirst, RestoreModes.Standalone);
        if (ok)
        {
            if (warnings.Count > 0) TempData["RestoreWarnings"] = string.Join(" ", warnings);
            return RedirectToPage("/Login", new { restored = RestoreModes.Standalone });
        }
        return Back(err: error ?? "Restore failed");
    }

    // Match DefaultPageHandlerMethodSelector.GetHandlerName: route value when non-empty, otherwise the first query value.
    private static bool IsUploadSnapshotHandler(ActionContext context)
    {
        var routeHandler = context.RouteData.Values.TryGetValue("handler", out var rv) ? rv?.ToString() : null;
        var handler = !string.IsNullOrEmpty(routeHandler)
            ? routeHandler
            : context.HttpContext.Request.Query["handler"].FirstOrDefault();
        return string.Equals(handler, "UploadSnapshot", StringComparison.OrdinalIgnoreCase);
    }

    // Runs after role authorization (Order 0) and before ValidateAntiforgeryToken (Order 1000):
    // if the request omits the RequestVerificationToken header, reject with 400 before antiforgery
    // calls ReadFormAsync() and buffers a large snapshot into the OS temp folder.
    [AttributeUsage(AttributeTargets.Class)]
    private sealed class RequireUploadHeaderTokenAttribute : Attribute, IAuthorizationFilter, IOrderedFilter
    {
        public int Order => 500;

        public void OnAuthorization(AuthorizationFilterContext context)
        {
            var req = context.HttpContext.Request;
            if (!HttpMethods.IsPost(req.Method)) return;
            if (!IsUploadSnapshotHandler(context)) return;
            if (string.IsNullOrWhiteSpace(req.Headers["RequestVerificationToken"]))
                context.Result = new BadRequestObjectResult("Upload failed");
        }
    }

    // Razor Pages' form value providers read Request.Form (buffering uploaded files in the OS temp folder)
    // whenever HasFormContentType is true, even for a parameterless handler. Disable them only for UploadSnapshot
    // so OnPostUploadSnapshotAsync can stream Request.Body directly to the API.
    [AttributeUsage(AttributeTargets.Class)]
    private sealed class DisableFormValueModelBindingForUploadAttribute : Attribute, IResourceFilter
    {
        public void OnResourceExecuting(ResourceExecutingContext context)
        {
            if (!IsUploadSnapshotHandler(context))
                return;
            var factories = context.ValueProviderFactories;
            factories.RemoveType<FormValueProviderFactory>();
            factories.RemoveType<FormFileValueProviderFactory>();
            factories.RemoveType<JQueryFormValueProviderFactory>();
        }

        public void OnResourceExecuted(ResourceExecutedContext context) { }
    }
}
