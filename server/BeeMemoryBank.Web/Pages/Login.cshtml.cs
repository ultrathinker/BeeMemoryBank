using System.Security.Claims;
using BeeMemoryBank.Core.Models;
using BeeMemoryBank.Web.Middleware;
using BeeMemoryBank.Web.Models;
using BeeMemoryBank.Web.Services;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace BeeMemoryBank.Web.Pages;

public class LoginModel(ApiClient api, SignInPatience? patience = null) : PageModel
{
    [BindProperty]
    public string Username { get; set; } = "";

    [BindProperty]
    public string Password { get; set; } = "";

    [BindProperty]
    public string ReturnUrl { get; set; } = "/Tree";

    // Set by /RecoverAccess (?recovered=1) and carried through the form: the person who just reset
    // a password with a recovery key is reminded, after signing in, to issue a fresh one.
    [BindProperty]
    public bool Recovered { get; set; }

    public string? ErrorMessage { get; set; }

    /// <summary>The hint shown after "Show my password hint", or null when there is none to show.</summary>
    public string? ShownHint { get; private set; }

    /// <summary>The one sentence for "no hint" (an unknown name and a user without one read alike).</summary>
    public string? HintMessage { get; private set; }

    /// <summary>True once "Show my password hint" was submitted, so the panel stays open with its answer.</summary>
    public bool HintAttempted { get; private set; }

    /// <summary>True when the node's database is encrypted and closed: the password opens it (docs/design/step-b-spec.md 4.5, 5.6).</summary>
    public bool EncryptedAndClosed { get; private set; }

    /// <summary>Why the node's last try to open its closed database failed, in the node's fixed sentence; null otherwise.</summary>
    public string? LastOpenError { get; private set; }

    private async Task ReadVaultStateAsync()
    {
        var vault = await api.GetVaultStatusAsync();
        EncryptedAndClosed = vault?.IsClosed ?? false;
        // Not while the node is opening again: that try may succeed.
        LastOpenError = vault is { IsClosed: true, State: "Closed" } ? vault.LastOpenError : null;
    }

    public RestoreProgressDto? RestoreProgress { get; set; }
    public DekRotationProgressDto? DekRotationProgress { get; set; }

    /// <summary>
    /// Set when the user comes here from a restore of this node alone: the page then says what that did (the node
    /// is a new one) and what is left to do. Only the one known value counts — it is a link, not a message.
    /// </summary>
    public bool RestoredAsNewNode { get; private set; }

    /// <summary>The identity the node has now; shown beside the notice. Null when the API did not answer.</summary>
    public NodeIdentityDto? RestoredIdentity { get; private set; }

    /// <summary>What a restore that did happen could not finish; empty when there is nothing to say.</summary>
    public string? RestoreWarnings =>
        WarningsToShow(RestoreProgress, RestoredAsNewNode, RestoredAsNewNode ? TempData.Peek("RestoreWarnings") as string : null);

    /// <summary>
    /// After a restore of this node alone the page speaks of that restore only: the progress the node holds is that of an earlier network restore.
    /// </summary>
    public static string? WarningsToShow(RestoreProgressDto? progress, bool restoredAsNewNode, string? ofThisRestore) =>
        restoredAsNewNode ? ofThisRestore
        : progress is { CurrentStep: "Completed", Warnings: { Count: > 0 } warnings } ? string.Join(" ", warnings)
        : null;

    /// <summary>A network restore waits for an answer only a superadmin can give: "continue without backup" is refused to anybody else.</summary>
    public bool RestoreWaitsForSuperadmin => RestoreProgress is { CurrentStep: "NeedsAdminDecision" } && !User.IsInRole(UserRoles.Superadmin);

    /// <summary>The restore card reloads itself, except while it asks for the master password: a reload would take away what is being typed.</summary>
    public bool RestoreCardReloads => RestoreProgress is not { CurrentStep: "NeedsAdminDecision", RequiresMasterPassword: true };

    /// <summary>True when a network restore ended with Failed or Cancelled: the sign-in form stays visible with the notice beside it.</summary>
    public bool RestoreEndedWithNotice => RestoreProgress is { CurrentStep: "Failed" or "Cancelled" };

    /// <summary>True while the progress of a network restore stands where the sign-in form is.</summary>
    public bool ShowsRestore => RestoreProgress is { CurrentStep: not ("Idle" or "Completed" or "Failed" or "Cancelled") } && !RestoreWaitsForSuperadmin;

    public async Task<IActionResult> OnGetAsync(bool restore = false, string? returnUrl = null, bool recovered = false, string? restored = null)
    {
        ReturnUrl = returnUrl ?? "/Tree";
        Recovered = recovered;
        await ReadVaultStateAsync();
        RestoreProgress = await api.GetRestoreProgressAsync();
        DekRotationProgress = await api.GetDekRotationProgressAsync();
        await ShowRestoredNoticeAsync(restored);
        return Page();
    }

    // The form posts back to the same address, query included, so a mistyped password keeps the notice on screen.
    private async Task ShowRestoredNoticeAsync(string? restored)
    {
        if (!string.Equals(restored, RestoreModes.Standalone, StringComparison.Ordinal)) return;
        RestoredAsNewNode = true;
        try { RestoredIdentity = await api.GetIdentityAsync(); }
        catch (HttpRequestException) { /* the notice is still true without the id */ }
    }

    public async Task<IActionResult> OnPostContinueWithoutBackupAsync(Guid eventId, string masterPassword)
    {
        var (ok, wrongPassword) = await api.ContinueRestoreWithoutBackupAsync(eventId, masterPassword);
        if (!ok)
        {
            ErrorMessage = wrongPassword ? "Invalid master password" : "The restore could not be continued. See the server log.";
            RestoreProgress = await api.GetRestoreProgressAsync();
            DekRotationProgress = await api.GetDekRotationProgressAsync();
            return Page();
        }
        return RedirectToPage("/Login", new { restore = true });
    }

    /// <summary>
    /// "Show my password hint": asks the node for the hint of <paramref name="hintUsername"/>. Anonymous by design;
    /// the node - not this page - decides whether there is a hint, and answers an unknown name and a user without
    /// one identically. The hint is rendered with Razor's encoding (it is text a person or an admin typed).
    /// </summary>
    public async Task<IActionResult> OnPostShowHintAsync(string hintUsername)
    {
        HintAttempted = true;
        Username = hintUsername ?? "";
        ReturnUrl = "/Tree";
        await ReadVaultStateAsync();
        RestoreProgress = await api.GetRestoreProgressAsync();
        DekRotationProgress = await api.GetDekRotationProgressAsync();

        hintUsername = hintUsername?.Trim() ?? "";
        if (hintUsername.Length == 0)
        {
            HintMessage = "Enter your username to see the hint you wrote for it.";
            return Page();
        }

        var result = await api.LookupPasswordHintAsync(hintUsername, HttpContext.Connection.RemoteIpAddress?.ToString());
        switch (result.Outcome)
        {
            case PasswordHintLookupOutcome.Found:
                ShownHint = result.Hint;
                break;
            case PasswordHintLookupOutcome.NoHint:
                HintMessage = result.Message ?? "No hint is available for this account. Use a recovery key, or ask an administrator to reset the password.";
                break;
            case PasswordHintLookupOutcome.TooManyAttempts:
                HintMessage = "Too many attempts. Try again in a few minutes.";
                break;
            case PasswordHintLookupOutcome.Invalid:
                HintMessage = result.Message ?? "Enter your username to see the hint you wrote for it.";
                break;
            default:
                HintMessage = "The node could not be reached or is busy. Try again in a moment.";
                break;
        }
        return Page();
    }

    public async Task<IActionResult> OnPostAsync()
    {
        if (string.IsNullOrWhiteSpace(Username) || string.IsNullOrWhiteSpace(Password))
        {
            ErrorMessage = "Please enter username and password.";
            RestoreProgress = await api.GetRestoreProgressAsync();
            DekRotationProgress = await api.GetDekRotationProgressAsync();
            await ShowRestoredNoticeAsync(Request.Query["restored"]);
            return Page();
        }

        var result = await api.LoginAsync(Username, Password, patience?.Wait);

        if (!result.Success)
        {
            if (result.IsBusy) HttpContext.Items[PublicRateLimitMiddleware.NotAnAttempt] = true;
            if (result.IsLocked)
                ErrorMessage = "Server is locked. Contact administrator.";
            else
                ErrorMessage = result.Error ?? "Invalid username or password.";
            await ReadVaultStateAsync();
            RestoreProgress = await api.GetRestoreProgressAsync();
            DekRotationProgress = await api.GetDekRotationProgressAsync();
            await ShowRestoredNoticeAsync(Request.Query["restored"]);
            return Page();
        }

        await WebSignIn.SignInAsync(HttpContext, result);

        // If a legacy "master password" slot was migrated into a synthetic admin user during
        // this very login, stash a one-shot banner so the user understands why they're now
        // signed in under a different (synthetic) username.
        if (!string.IsNullOrEmpty(result.MigratedSyntheticUsername))
        {
            TempData["MigrationBanner"] =
                $"This node was upgraded: the legacy master-password slot was promoted to a regular " +
                $"user named '{result.MigratedSyntheticUsername}'. Rename it via Profile if you'd like.";
        }

        // After a recovery-key reset the old recovery keys are not touched, but the person has just
        // shown that the card is in someone's hands: nudge toward a fresh key. The role check is the
        // page's own gate for the link (Issue new recovery key is a superadmin action).
        if (Recovered && result.Role == UserRoles.Superadmin)
        {
            TempData["RecoveryKeyReminder"] =
                "You signed in after resetting the password with a recovery key. If the card with that " +
                "key was lost or seen by someone else, issue a new one: Admin \u2192 Recovery keys \u2192 Issue new recovery key.";
        }

        // A superadmin who signs in while a restore waits for a decision lands on the question.
        if (result.Role == UserRoles.Superadmin && (await api.GetRestoreProgressAsync())?.CurrentStep == "NeedsAdminDecision")
            return LocalRedirect("/Login?restore=true");

        if (!string.IsNullOrEmpty(ReturnUrl) && !Url.IsLocalUrl(ReturnUrl))
            ReturnUrl = "/Tree";
        return LocalRedirect(string.IsNullOrEmpty(ReturnUrl) ? "/Tree" : ReturnUrl);
    }
}
