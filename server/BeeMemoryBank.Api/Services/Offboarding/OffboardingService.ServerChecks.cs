using BeeMemoryBank.Core.Interfaces;
using BeeMemoryBank.Core.Models;
using BeeMemoryBank.Crypto;

namespace BeeMemoryBank.Api.Services.Offboarding;

/// <summary>Where the administrator's check of one shared server stands.</summary>
public sealed record OffboardingServerView(
    Guid NodeId, string NodeName, string State, string Why, string? CheckedBy, DateTime? CheckedAt, bool CanConfirm);

/// <summary>The states of a shared server's check.</summary>
public static class OffboardingServerStates
{
    /// <summary>The server has not finished steps 2 and 3 yet: there is nothing to check.</summary>
    public const string Later = "later";
    public const string Waiting = "waiting";
    /// <summary>Its identity key is another one than the administrator read on it.</summary>
    public const string Changed = "changed";
    public const string Clean = "clean";
}

/// <summary>
/// The check of every shared server before the master key changes. What a server says about itself, and what it signs, can come from whoever holds a
/// copy of its identity seed; so the administrator signs in on each server, looks through it, reads its identity fingerprint there and types it on the
/// node that drives the removal. The new key is sealed only to a shared server whose key is the one read on it.
/// </summary>
public sealed partial class OffboardingService
{
    /// <summary>
    /// The shared servers of this removal that are still in the network: every shared full node now, and every one it has waited for. A node that was
    /// shared once stays on the list whatever its row says since: a stolen key of that node could say anything about it.
    /// </summary>
    private async Task<List<Guid>> SharedServersAsync(IServiceProvider sp, OffboardingRecord record, Guid self)
    {
        var ids = (await SharedFullNodesAsync(sp, self)).ToList();
        ids.AddRange((await new OffboardingStore(connFactory).NodesAsync(record.ProcessId))
            .Where(r => r.Step == OffboardingSteps.SharedNodes).Select(r => r.NodeId));
        var servers = new List<Guid>();
        foreach (var id in ids.Distinct())
            if (!await IsRevokedAsync(sp, id, self)) servers.Add(id);
        return servers;
    }

    private async Task<List<OffboardingServerView>> ServersAsync(IServiceProvider sp, OffboardingRecord record, Guid self, CancellationToken ct)
    {
        var servers = new List<OffboardingServerView>();
        var ids = await SharedServersAsync(sp, record, self);
        if (ids.Count == 0) return servers;

        var store = new OffboardingStore(connFactory);
        var rows = await store.NodesAsync(record.ProcessId);
        var checks = (await store.ChecksAsync(record.ProcessId)).ToDictionary(c => c.NodeId);
        var conflicted = (await ConflictedRecipientsAsync(sp, self)).Select(c => c.NodeId).ToHashSet();
        var whitelist = sp.GetRequiredService<IWhitelistRepository>();
        var rekey = sp.GetRequiredService<IIdentityRekeyStep>();
        var doors = sp.GetRequiredService<ISharedDoorsStep>();
        bool Done(Guid node, int step) => rows.Any(r => r.NodeId == node && r.Step == step && r.State == "confirmed");

        foreach (var id in ids)
        {
            var name = (await whitelist.GetByNodeIdAsync(id, includeDeleted: true))?.DisplayName is { Length: > 0 } display ? display : id.ToString("D");
            var ready = (!rekey.IsAvailable || Done(id, OffboardingSteps.Rekey)) && (!doors.IsAvailable || Done(id, OffboardingSteps.SharedNodes))
                        && !conflicted.Contains(id);
            var check = checks.GetValueOrDefault(id);
            var held = await rekey.CurrentKeyFingerprintAsync(id, ct);
            var (state, why) = check switch
            {
                not null when string.Equals(check.Fingerprint, held, StringComparison.OrdinalIgnoreCase) && !conflicted.Contains(id) =>
                    (OffboardingServerStates.Clean, "Checked."),
                not null => (OffboardingServerStates.Changed,
                    "Its identity key is not the one that was read on it at the check. Sign in there again, read the fingerprint and confirm it again; if " +
                    "it does not match, somebody else may be signing as this server: revoke it (Admin > Devices)."),
                null when ready => (OffboardingServerStates.Waiting,
                    "Sign in on this server, open Admin > People being removed > look through this server, then type here the identity fingerprint that page shows."),
                _ => (OffboardingServerStates.Later, "It is checked once it has its new identity key and the new list of superadmins (steps 2 and 3)."),
            };
            servers.Add(new OffboardingServerView(id, name, state, why, check?.ConfirmedBy, check?.ConfirmedAt,
                ready && state is OffboardingServerStates.Waiting or OffboardingServerStates.Changed));
        }
        return servers;
    }

    private async Task<bool> EveryServerCheckedAsync(IServiceProvider sp, OffboardingRecord record, Guid self, CancellationToken ct) =>
        (await ServersAsync(sp, record, self, ct)).All(s => s.State == OffboardingServerStates.Clean);

    /// <summary>
    /// Why the new master key must not be sealed to <paramref name="recipients"/>, or null. Asked with the very keys the envelopes are made for, so
    /// that a key changed since the check gets none.
    /// </summary>
    private async Task<string?> RefusalForRecipientsAsync(IServiceProvider sp, OffboardingRecord record, Guid self,
        IReadOnlyList<DekEnvelope.Recipient> recipients, CancellationToken ct)
    {
        var whitelist = sp.GetRequiredService<IWhitelistRepository>();
        if (await ConflictedRecipientsAsync(sp, self) is { Count: > 0 } conflicted) return ConflictSentence(conflicted);
        foreach (var server in await ServersAsync(sp, record, self, ct))
        {
            if (!recipients.Any(r => r.NodeId == server.NodeId)) continue;
            var sealedTo = recipients.First(r => r.NodeId == server.NodeId).Ed25519PublicKey;
            var row = await whitelist.GetByNodeIdAsync(server.NodeId);
            if (server.State != OffboardingServerStates.Clean || row is null || !row.Ed25519PublicKey.AsSpan().SequenceEqual(sealedTo))
                return $"The shared server \"{server.NodeName}\" has not been checked with the identity key it has now.";
        }
        return null;
    }

    /// <summary>
    /// The administrator's word that a shared server is clean, with the identity fingerprint read on that server. Refused when it is not the key this
    /// node holds for it.
    /// </summary>
    public async Task ConfirmServerAsync(Guid processId, Guid nodeId, string fingerprint, int actorUserId, CancellationToken ct = default)
    {
        await Gate.WaitAsync(ct);
        try
        {
            var store = new OffboardingStore(connFactory);
            var record = await store.GetAsync(processId) ?? throw new OffboardingRefusedException("There is no such removal.", 404);
            if (!record.IsOpen) throw new OffboardingRefusedException("This removal is closed.");
            using var scope = scopes.CreateScope();
            var sp = scope.ServiceProvider;
            var self = (await sp.GetRequiredService<INodeIdentityRepository>().GetAsync())?.NodeId;
            if (self is null || record.DriverNodeId != self || record.Origin != "local")
                throw new OffboardingRefusedException("This removal is driven by another node: confirm there, or take it over.");
            var server = (await ServersAsync(sp, record, self.Value, ct)).FirstOrDefault(s => s.NodeId == nodeId)
                ?? throw new OffboardingRefusedException("That is not a shared server this removal checks.", 404);
            if (!server.CanConfirm && server.State != OffboardingServerStates.Clean) throw new OffboardingRefusedException(server.Why);

            var typed = new string((fingerprint ?? "").Where(c => !char.IsWhiteSpace(c) && c != ':').ToArray()).ToLowerInvariant();
            var held = await sp.GetRequiredService<IIdentityRekeyStep>().CurrentKeyFingerprintAsync(nodeId, ct);
            if (typed.Length == 0 || !string.Equals(typed, held, StringComparison.OrdinalIgnoreCase))
            {
                await AuditAsync(sp, "offboarding_server_mismatch", processId,
                    $"A fingerprint typed for '{Printable(server.NodeName)}' ({nodeId}) is not the key this node holds for it (user #{actorUserId}).");
                throw new OffboardingRefusedException(
                    "That is not the identity key this node holds for this server. Read it again on the server itself (Admin > Identity key). If it still " +
                    "differs, somebody else may be signing as this server: revoke it (Admin > Devices).");
            }
            var actor = await sp.GetRequiredService<IUserRepository>().GetByIdAsync(actorUserId);
            var who = actor is null ? "a local caller" : $"{actor.DisplayName} ({actor.Username})";
            await store.SaveCheckAsync(processId, nodeId, typed, who);
            await AuditAsync(sp, "offboarding_server_checked", processId,
                $"Shared server '{Printable(server.NodeName)}' ({nodeId}) confirmed clean by {Printable(who)}, identity key {typed}.");
        }
        finally
        {
            Gate.Release();
        }
        await AdvanceAsync(processId, ct);
    }
}
