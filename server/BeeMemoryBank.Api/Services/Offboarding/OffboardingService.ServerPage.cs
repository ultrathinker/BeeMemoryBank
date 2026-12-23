using System.Data;
using System.Globalization;
using BeeMemoryBank.Api.Services.Providers;
using BeeMemoryBank.Infrastructure.AutoUnlock;
using BeeMemoryBank.Core.Interfaces;
using BeeMemoryBank.Core.Models;
using BeeMemoryBank.Sync;
using Dapper;

namespace BeeMemoryBank.Api.Services.Offboarding;

/// <summary>One thing on a server that somebody could have left. <c>Attention</c>: nobody who is here now is on record for it.</summary>
public sealed record ServerCheckItem(string Label, string Note, bool Attention);

public sealed record ServerCheckSection(string Key, string Title, string Empty, IReadOnlyList<ServerCheckItem> Items);

/// <summary>What an administrator looks through on a shared server before telling the accounts node that it is clean.</summary>
public sealed record ServerCheckView(string Fingerprint, IReadOnlyList<ServerCheckSection> Sections);

/// <summary>
/// The server's own list for "Check every shared server": what only this server can see (its local accounts, the files and keys that open it, the
/// AI providers approved on it) and what it cannot be asked to report, because the report could be signed with a stolen copy of its identity key.
/// </summary>
public sealed partial class OffboardingService
{
    public async Task<ServerCheckView?> ServerCheckAsync(CancellationToken ct = default)
    {
        using var scope = scopes.CreateScope();
        var sp = scope.ServiceProvider;
        if (await sp.GetRequiredService<INodeIdentityRepository>().GetAsync() is not { } identity) return null;
        using var conn = connFactory.CreateConnection();
        // On a shared server an account of its own with a superadmin's role should not exist; on the accounts node it is the normal case.
        var home = await sp.GetRequiredService<IAccountsHomeRepository>().GetAsync();
        var shared = home is not null && home.NodeId != identity.NodeId;
        var userRepo = sp.GetRequiredService<IUserRepository>();
        var users = await userRepo.ListActiveAsync();
        var here = users.Where(u => !u.IsBeingRemoved).ToList();

        // Who a person id (or a local account id) is now; a person who is no longer a superadmin here is marked.
        (string Name, bool Attention) Person(string? personId)
        {
            if (string.IsNullOrEmpty(personId)) return ("not on record", true);
            var account = here.FirstOrDefault(u => string.Equals(u.PersonId.ToString("D"), personId, StringComparison.OrdinalIgnoreCase));
            return account is null ? ("a person who is no longer here", true) : ($"{account.DisplayName} ({account.Username})", account.Role != UserRoles.Superadmin);
        }
        (string Name, bool Attention) Account(int? id) =>
            id is { } n && here.FirstOrDefault(u => u.Id == n) is { } account
                ? ($"{account.DisplayName} ({account.Username})", account.Role != UserRoles.Superadmin)
                : (id is null ? "not on record" : "an account that is gone", true);

        var sections = new List<ServerCheckSection>
        {
            new("accounts", "Accounts made on this server", "No account lives only on this server.",
                await LocalAccountsAsync(sp, conn, users, Person, shared)),
        };

        var agents = (await conn.QueryAsync<string>("SELECT name FROM tbl_agent WHERE status = 'A' AND (owner_user_id IS NULL OR owner_user_id <= 0) ORDER BY id"))
            .Select(name => new ServerCheckItem($"AI agent '{Printable(name)}'", "Nobody is on record as its owner. Delete it on the AI agents page unless you know it.", true)).ToList();
        sections.Add(new("agents", "AI agents without an owner", "None.", agents));

        var keys = (await conn.QueryAsync<(long SlotId, string Type)>(
                @"SELECT slot_id, slot_type FROM tbl_key_slot
                   WHERE (slot_type = 'recovery' AND (owner_user_id IS NULL OR owner_user_id <= 0)) OR slot_type = 'password' ORDER BY slot_id"))
            .Select(k => k.Type == "password"
                ? new ServerCheckItem("The old shared master password (from before user accounts)", "Anybody who knew it can open this server.", true)
                : new ServerCheckItem($"Recovery key #{k.SlotId}", "Nobody is on record as its owner.", true)).ToList();
        sections.Add(new("keys", "Keys without an owner", "None.", keys));

        var unlock = new List<ServerCheckItem>();
        if (sp.GetService<ServerAutoUnlockService>() is { } startUnlocked
            && (await sp.GetRequiredService<IKeySlotRepository>().GetAllAsync()).Any(s => s.SlotType == ServerAutoUnlockService.SlotType))
        {
            var operatorFile = startUnlocked.ConfiguredKeyFilePath is not null;
            var since = (await startUnlocked.EvaluateAsync(ct)).Record?.EnabledAt is { Length: >= 10 } at ? $" Switched on {at[..10]}." : "";
            unlock.Add(new("Start unlocked after a restart is on",
                (operatorFile
                    ? "The key file is one an operator supplied: find out who has a copy, or switch the option off and on again with a new secret."
                    : "The node made the key file and writes a new secret into it when the master key changes.") + since, operatorFile));
        }
        sections.Add(new("start-unlocked", "Start unlocked after a restart", "Off.", unlock));

        var providers = new List<ServerCheckItem>();
        foreach (var provider in await sp.GetRequiredService<ChatProviderRepository>().ListAsync())
        {
            if (provider.IsBuiltIn || provider.ApprovedAt is null) continue;
            var who = provider.ApprovedByPerson is { } pid ? Person(pid) : Account(provider.ApprovedBy);
            providers.Add(new($"'{Printable(provider.Name)}' at {ProviderUrl.DisplayHost(provider.BaseUrl)}",
                $"Approved by {who.Name}. Notes and chats may be sent to it.", who.Attention));
        }
        sections.Add(new("ai-providers", "AI providers approved on this server", "None besides the built-in one.", providers));

        var invites = new List<ServerCheckItem>();
        foreach (var (label, createdBy) in await conn.QueryAsync<(string, string)>(
                     @"SELECT label, created_by FROM tbl_blind_invite
                        WHERE (state = 'issued' AND expires_at > @now) OR (state IN ('redeemed', 'confirming') AND confirm_deadline > @now)
                        ORDER BY invite_id", new { now = DateTime.UtcNow }))
        {
            // Who made an invitation is kept as their account number here ("system" when no person did).
            (string Name, bool Attention) who = int.TryParse(createdBy, NumberStyles.Integer, CultureInfo.InvariantCulture, out var maker) ? Account(maker) : ("the system", false);
            invites.Add(new($"Invitation '{Printable(label)}'", $"Made by {who.Name} and not finished. Withdraw it on the Devices page unless you expect it.", who.Attention));
        }
        sections.Add(new("invitations", "Open invitations", "None.", invites));

        var changes = (await AccessChangesAsync(sp, conn, null))
            .Select(c =>
            {
                var who = c.Actors.Select(a => Account(a)).ToList();
                return new ServerCheckItem(c.Label, $"Changed by {string.Join(", ", who.Select(w => w.Name))}: {c.What}.", who.Any(w => w.Attention));
            }).ToList();
        sections.Add(new("access", "Folder access changed here (the audit log keeps 90 days unless set otherwise)", "No change in the audit log.", changes));

        return new ServerCheckView(NodeKeyTransition.Fingerprint(identity.Ed25519PublicKey), sections);
    }

    private static async Task<List<ServerCheckItem>> LocalAccountsAsync(
        IServiceProvider sp, IDbConnection conn, IReadOnlyList<User> users, Func<string?, (string Name, bool Attention)> person, bool shared)
    {
        var folders = sp.GetRequiredService<IFolderRepository>();
        // A rule whose folder is gone for good keeps its path; that is what it still names.
        async Task<string> RuleAsync(Guid folderId, AclEffect effect, bool readOnly, string? keptPath) =>
            $"{(effect == AclEffect.Allow ? (readOnly ? "read" : "read and write") : "no access to")} " +
            Printable(keptPath ?? (await folders.GetByIdAsync(folderId, includeDeleted: true))?.Path ?? "a folder");

        // Before the password setter was recorded on the account, only the audit log says it.
        var resets = (await conn.QueryAsync<(string Entity, string? Details)>(
                "SELECT entity_id, details FROM tbl_audit_log WHERE action = 'user_password_admin_reset' ORDER BY id"))
            .Where(r => r.Details is not null && ByUser.IsMatch(r.Details))
            .GroupBy(r => r.Entity).ToDictionary(g => g.Key, g => ByUser.Match(g.Last().Details!).Groups[1].Value);

        var items = new List<ServerCheckItem>();
        foreach (var u in users.Where(u => !u.Replicated).OrderBy(u => u.Id))
        {
            var rules = new List<string>();
            foreach (var r in await sp.GetRequiredService<IRoleAclRepository>().GetByRoleNameAsync(u.Role))
                rules.Add(await RuleAsync(r.FolderId, r.Effect, r.IsReadOnly, r.KeptPath));
            foreach (var r in await sp.GetRequiredService<IFolderAclRepository>().GetByUserIdAsync(u.Id))
                rules.Add(await RuleAsync(r.FolderId, r.Effect, r.IsReadOnly, r.KeptPath));

            var attention = shared && u.Role == UserRoles.Superadmin;
            var password = "";
            if (u.PasswordSetBy.Length > 0 && !string.Equals(u.PasswordSetBy, u.PersonId.ToString("D"), StringComparison.OrdinalIgnoreCase))
            {
                var who = person(u.PasswordSetBy);
                password = $" Its password was set by {who.Name}.";
                attention |= who.Attention;
            }
            else if (u.PasswordSetAt is null && resets.TryGetValue(u.Id.ToString(CultureInfo.InvariantCulture), out var actor))
            {
                var who = users.FirstOrDefault(x => x.Id.ToString(CultureInfo.InvariantCulture) == actor && !x.IsBeingRemoved);
                password = $" Its password was reset by {(who is null ? "a person who is no longer here" : $"{who.DisplayName} ({who.Username})")}.";
                attention |= who is null || who.Role != UserRoles.Superadmin;
            }

            items.Add(new($"{u.DisplayName} ({u.Username})",
                $"Role {u.Role}{(u.AccessMode == AccessModes.All ? ", sees the whole vault" : "")}{(rules.Count > 0 ? ": " + string.Join(", ", rules) : "")}.{password}",
                attention));
        }
        return items;
    }
}
