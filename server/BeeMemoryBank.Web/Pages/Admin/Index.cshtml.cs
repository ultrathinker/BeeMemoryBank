using BeeMemoryBank.Web.Models;
using BeeMemoryBank.Web.Services;
using Microsoft.AspNetCore.Mvc;

namespace BeeMemoryBank.Web.Pages.Admin;

/// <summary>
/// <c>/Admin</c>: the list of the pages of the Admin area (<see cref="AdminPageCatalog"/>), grouped under headings. It loads only what it warns about: a master
/// password another node changed, data-key rotations other nodes started, devices a restore left waiting. Everything else is on the page of its block.
/// </summary>
public class IndexModel(ApiClient api) : AdminPageModel(api)
{
    /// <summary>Devices a restore kept inactive until a superadmin confirms them (no anchor vouched for them).</summary>
    public List<RestoredPeerDto> RestoredPeers { get; private set; } = [];

    /// <summary>The removals of superadmins still open (release 2.12.0): the banner of the index while one is (plan E5).</summary>
    public List<OffboardingDto> OpenRemovals { get; private set; } = [];

    public async Task OnGetAsync()
    {
        await Task.WhenAll(
            LoadMasterPasswordNoticeAsync(),
            LoadRecoveryKeyStatusAsync(),
            LoadPeerPendingRotationsAsync(),
            Api.GetRestoredPeersAsync().ContinueWith(t => RestoredPeers = t.Result),
            Api.GetOffboardingsAsync().ContinueWith(t => OpenRemovals = (t.Result ?? []).Where(r => r.Open).ToList()),
            LoadPreUpdateCopyAsync());
    }

    public Task<IActionResult> OnPostDismissPasswordNoticeAsync() => DismissPasswordNoticeAsync();

    public Task<IActionResult> OnPostDismissPreUpdateCopyNoticeAsync() => DismissPreUpdateCopyNoticeAsync();

    public Task<IActionResult> OnPostDismissRecoveryKeyNoticeAsync() => DismissRecoveryKeyNoticeAsync();

    public Task<IActionResult> OnPostPeerAcceptDekRotationAsync(string eventId) => PeerAcceptDekRotationAsync(eventId);

    public Task<IActionResult> OnPostPeerRejectDekRotationAsync(string eventId) => PeerRejectDekRotationAsync(eventId);
}
