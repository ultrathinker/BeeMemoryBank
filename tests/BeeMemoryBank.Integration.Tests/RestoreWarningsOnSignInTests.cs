extern alias WebProject;

using LoginModel = WebProject::BeeMemoryBank.Web.Pages.LoginModel;
using RestoreProgressDto = WebProject::BeeMemoryBank.Web.Models.RestoreProgressDto;

namespace BeeMemoryBank.Integration.Tests;

/// <summary>Which restore's warnings the sign-in page shows.</summary>
public sealed class RestoreWarningsOnSignInTests
{
    private static readonly RestoreProgressDto EarlierNetworkRestore = new(null, "Completed", 100, null, null, false, ["of the network"]);

    [Fact]
    public void AfterARestoreOfThisNode_TheWarningsAreThatRestoresOnly()
    {
        LoginModel.WarningsToShow(EarlierNetworkRestore, restoredAsNewNode: true, "of this node").Should().Be("of this node");
        LoginModel.WarningsToShow(EarlierNetworkRestore, restoredAsNewNode: true, null).Should().BeNull();
        LoginModel.WarningsToShow(EarlierNetworkRestore, restoredAsNewNode: false, null).Should().Be("of the network");
    }

    // The page stands still only while a password is being asked for: a reload would take away what is being typed.
    [Theory]
    [InlineData("NeedsAdminDecision", true, false)]
    [InlineData("NeedsAdminDecision", false, true)]
    [InlineData("ApplyingSnapshot", false, true)]
    public void TheRestoreCard_ReloadsUnlessItAsksForThePassword(string step, bool asksForPassword, bool reloads)
    {
        var page = new LoginModel(null!) { RestoreProgress = new RestoreProgressDto(null, step, 10, null, null, asksForPassword) };

        page.RestoreCardReloads.Should().Be(reloads);
    }

    [Theory]
    [InlineData("Failed")]
    [InlineData("Cancelled")]
    public void FailedAndCancelledRestore_KeepTheSignInFormVisible_WithANotice(string step)
    {
        var page = new LoginModel(null!) { RestoreProgress = new RestoreProgressDto(null, step, 10, "stopped", "disk error", false) };

        page.ShowsRestore.Should().BeFalse();
        page.RestoreEndedWithNotice.Should().BeTrue();
    }
}
