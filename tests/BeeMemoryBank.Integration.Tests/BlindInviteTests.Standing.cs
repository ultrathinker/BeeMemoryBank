using System.Net;
using BeeMemoryBank.Api.Services;
using BeeMemoryBank.Core.Interfaces;
using BeeMemoryBank.Core.Models;
using BeeMemoryBank.Storage.Sqlite;
using BeeMemoryBank.Sync;
using Dapper;
using Microsoft.Extensions.DependencyInjection;

namespace BeeMemoryBank.Integration.Tests;

/// <summary>
/// A hub the others refuse as an administrator writes no whitelist event for an invitation: an interrupted confirmation is not
/// finished while that holds, and one that is undone takes its device out on the hub only, and says so.
/// </summary>
public sealed partial class BlindInviteTests
{
    [Fact]
    public async Task OnARefusedHub_AnInterruptedConfirmationIsNotFinished_AndAddsNoEvent()
    {
        await world.ResetAsync();
        var (issued, device, _) = await RedeemedAsync();
        (await ConfirmAndCrashAtAsync(issued.InviteId, "begun")).StatusCode.Should().Be(HttpStatusCode.InternalServerError);
        var peer = await RefuseTheHubAsync();
        try
        {
            await world.Service<BlindInviteService>().ReconcileAsync();
            await world.Service<BlindInviteService>().ReconcileAsync();

            (await EventCountAsync(EventTypes.WhitelistAdd, device.NodeId)).Should().Be(0);
            (await RowStateAsync(issued.InviteId)).Should().Be("confirming");
            (await AuditAsync()).Count(a => a.Action == "invite_confirm_held" && a.Details.Contains("administrator device")).Should().Be(1);
        }
        finally
        {
            await ForgetRefusalAsync(peer);
        }
    }

    [Fact]
    public async Task OnARefusedHub_AnUndoneConfirmationRemovesTheDeviceHereOnly_AndSaysSo()
    {
        await world.ResetAsync();
        var (issued, device, _) = await RedeemedAsync();
        (await ConfirmAndCrashAtAsync(issued.InviteId, "whitelisted")).StatusCode.Should().Be(HttpStatusCode.InternalServerError);
        var peer = await RefuseTheHubAsync();
        try
        {
            world.Clock.Offset = TimeSpan.FromHours(73);
            await world.Service<BlindInviteService>().ReconcileAsync();

            (await EventCountAsync(EventTypes.WhitelistRevoke, device.NodeId)).Should().Be(0);
            (await IsActivePeerAsync(device.NodeId)).Should().BeFalse("the device is cut off here all the same");
            (await RowStateAsync(issued.InviteId)).Should().Be("expired");
            (await AuditAsync()).Should().Contain(a => a.Action == "invite_revoked_here_only" && a.Details.Contains("administrator device"));
        }
        finally
        {
            await ForgetRefusalAsync(peer);
        }
    }

    [Fact]
    public async Task OnARefusedHub_TheLineSayingWhyIsWrittenEvenAfterTheFirstTryFailed()
    {
        await world.ResetAsync();
        var (issued, _, _) = await RedeemedAsync();
        (await ConfirmAndCrashAtAsync(issued.InviteId, "begun")).StatusCode.Should().Be(HttpStatusCode.InternalServerError);
        var peer = await RefuseTheHubAsync();
        using var conn = world.Service<DbConnectionFactory>().CreateConnection();
        try
        {
            await conn.ExecuteAsync(
                "CREATE TRIGGER trg_test_no_audit BEFORE INSERT ON tbl_audit_log WHEN NEW.action = 'invite_confirm_held' BEGIN SELECT RAISE(ABORT, 'busy'); END");
            await Record.ExceptionAsync(() => world.Service<BlindInviteService>().ReconcileAsync());
            await conn.ExecuteAsync("DROP TRIGGER trg_test_no_audit");

            await world.Service<BlindInviteService>().ReconcileAsync();

            (await AuditAsync()).Count(a => a.Action == "invite_confirm_held").Should().Be(1);
        }
        finally
        {
            await conn.ExecuteAsync("DROP TRIGGER IF EXISTS trg_test_no_audit");
            await ForgetRefusalAsync(peer);
        }
    }

    /// <summary>A peer of the hub that said, the last time it was asked, that the hub is no administrator.</summary>
    private async Task<Guid> RefuseTheHubAsync()
    {
        var peer = Guid.NewGuid();
        using var scope = world.Hub.Services.CreateScope();
        await scope.ServiceProvider.GetRequiredService<IWhitelistRepository>().CreateAsync(new WhitelistEntry
        {
            NodeId = peer, DisplayName = "The server", Ed25519PublicKey = new byte[32], Status = "A",
            CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow,
        });
        await OwnAdminRights.NoteAsync(world.Service<DbConnectionFactory>(), peer, callerIsSuperadmin: false);
        return peer;
    }

    private async Task ForgetRefusalAsync(Guid peer)
    {
        using var conn = world.Service<DbConnectionFactory>().CreateConnection();
        await conn.ExecuteAsync("DELETE FROM tbl_migration_marker WHERE key LIKE 'peer_refuses_admin:%'");
        await conn.ExecuteAsync("DELETE FROM tbl_whitelist WHERE lower(node_id) = lower(@peer)", new { peer = peer.ToString() });
    }
}
