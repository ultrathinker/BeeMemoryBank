using BeeMemoryBank.Web.Services;
using Microsoft.AspNetCore.Mvc;

namespace BeeMemoryBank.Web.Pages.Admin;

public class SoftwareUpdatesModel(ApiClient api) : AdminPageModel(api)
{
    public string? CurrentVersion { get; private set; }

    public string VersionLabel => "v" + (CurrentVersion ?? "unknown");

    public async Task OnGetAsync() => await Task.WhenAll(
        Api.GetServerVersionAsync().ContinueWith(t => CurrentVersion = t.Result),
        LoadPreUpdateCopyAsync());

    public Task<IActionResult> OnPostDismissPreUpdateCopyNoticeAsync() => DismissPreUpdateCopyNoticeAsync();
}
