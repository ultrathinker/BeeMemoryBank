using BeeMemoryBank.Web.Models;
using BeeMemoryBank.Web.Services;
using Microsoft.AspNetCore.Mvc;

namespace BeeMemoryBank.Web.Pages.Admin;

/// <summary>"Server check": this server's own list for the check of every shared server in a removal. Read-only; the confirmation is entered on the accounts node.</summary>
public class ServerCheckModel(ApiClient api) : AdminPageModel(api)
{
    public ServerCheckDto? Report { get; private set; }

    public async Task<IActionResult> OnGetAsync()
    {
        Report = await Api.GetServerCheckAsync();
        if (Report is null) ErrorMessage = "The check could not be read now.";
        return Page();
    }
}
