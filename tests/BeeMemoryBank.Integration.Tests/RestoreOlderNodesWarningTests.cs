extern alias WebProject;

using BeeMemoryBank.Core.Models;
using SnapshotsModel = WebProject::BeeMemoryBank.Web.Pages.Admin.SnapshotsModel;
using WhitelistEntryDto = WebProject::BeeMemoryBank.Web.Models.WhitelistEntryDto;

namespace BeeMemoryBank.Integration.Tests;

/// <summary>Before a network restore the dialog names the trusted nodes that run an older version than this one.</summary>
public sealed class RestoreOlderNodesWarningTests
{
    private static WhitelistEntryDto Node(string name, string? version, string status = "A", Guid? id = null) =>
        new(id ?? Guid.NewGuid(), name, "key", null, false, status, DateTime.UtcNow, DateTime.UtcNow, ReportedAppVersion: version);

    [Fact]
    public void OnlyTrustedFullNodesOfAKnownOlderVersionAreNamed()
    {
        var blind = new Guid("b11d0000-0000-8000-8000-000000000001");
        BlindNodeId.IsBlind(blind).Should().BeTrue();
        var nodes = new[]
        {
            Node("old", "2.12.0"),
            Node("older-pre-release", "2.11.3-rc1"),
            Node("same", "2.13.0"),
            Node("newer", "2.14.0"),
            Node("unknown", null),
            Node("gone", "2.10.0", status: "R"),
            Node("blind-copy", "2.10.0", id: blind),
        };

        SnapshotsModel.OlderThan(nodes, "2.13.0").Should().Equal("old (2.12.0)", "older-pre-release (2.11.3-rc1)");
    }
}
