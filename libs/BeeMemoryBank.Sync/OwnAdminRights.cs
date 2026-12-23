using BeeMemoryBank.Core.Interfaces;
using BeeMemoryBank.Core.Models;
using Dapper;

namespace BeeMemoryBank.Sync;

/// <summary>
/// What peers have said about this node's standing (<c>GET /api/sync/my-standing</c>): a peer that does not see it as a
/// superadmin refuses every whitelist change it makes. A node is not in its own whitelist, so this is the only way it
/// knows. Kept in <c>tbl_migration_marker</c>, one row per peer that has answered.
///
/// <para>The node counts as refused only while some peer says no and none says yes: a peer that has not yet heard of a
/// promotion says no for a while, and its word alone must not stop the changes of an administrator.</para>
/// </summary>
public static class OwnAdminRights
{
    private const string Prefix = "peer_refuses_admin:";
    private const string Refuses = "1";
    private const string Accepts = "0";

    /// <summary>Events a peer accepts from a superadmin only, that the lack of that right makes pointless to send.</summary>
    public static bool IsWhitelistChange(string eventType) =>
        eventType is EventTypes.WhitelistAdd or EventTypes.WhitelistUpdate or EventTypes.WhitelistRevoke;

    public static async Task NoteAsync(IDbConnectionFactory db, Guid peer, bool callerIsSuperadmin)
    {
        using var conn = db.CreateConnection();
        await conn.ExecuteAsync("INSERT OR REPLACE INTO tbl_migration_marker (key, value, set_at) VALUES (@key, @value, @at)",
            new { key = Prefix + peer, value = callerIsSuperadmin ? Accepts : Refuses, at = DateTime.UtcNow.ToString("O") });
    }

    /// <summary>Whether this peer would refuse a whitelist change of this node.</summary>
    public static async Task<bool> IsRefusedByAsync(IDbConnectionFactory db, Guid peer)
    {
        if (await RefusingPeerAsync(db) is null) return false;
        using var conn = db.CreateConnection();
        return await conn.ExecuteScalarAsync<string?>("SELECT value FROM tbl_migration_marker WHERE key = @key",
            new { key = Prefix + peer }) == Refuses;
    }

    /// <summary>The name of an active peer that does not see this node as a superadmin while no active peer does, or null.</summary>
    public static async Task<string?> RefusingPeerAsync(IDbConnectionFactory db)
    {
        using var conn = db.CreateConnection();
        var answers = (await conn.QueryAsync<(string Name, string Value)>(
            @"SELECT w.display_name, m.value FROM tbl_whitelist w
              JOIN tbl_migration_marker m ON m.key = @prefix || lower(w.node_id)
              WHERE w.status = 'A' ORDER BY w.display_name",
            new { prefix = Prefix })).AsList();
        return answers.Any(a => a.Value == Accepts) ? null : answers.FirstOrDefault(a => a.Value == Refuses).Name;
    }

    /// <summary>
    /// Removes a peer on this node only and publishes nothing: cut off here at once, while the others keep it until an
    /// administrator removes it. The row keeps the version of its membership: what is done for this node alone invents no
    /// version of the network, so a newer change of an administrator wins over it.
    /// </summary>
    public static async Task RevokeHereAsync(IWhitelistRepository whitelist, Guid nodeId)
    {
        if (await whitelist.GetByNodeIdAsync(nodeId, includeDeleted: true) is { } row)
            await whitelist.RevokeAsync(nodeId, row.VersionOf(WhitelistConcerns.Membership));
    }

    /// <summary>Why a change for the whole network is not made here, in a sentence that says where to make it.</summary>
    public static string Explain(string refusingPeer) =>
        $"{refusingPeer} does not see this device as an administrator of the network and would refuse the change. " +
        "Make it on an administrator device, such as your server.";
}
