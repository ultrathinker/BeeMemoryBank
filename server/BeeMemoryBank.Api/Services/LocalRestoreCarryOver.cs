using System.Text.Json;
using BeeMemoryBank.Core.Models;
using BeeMemoryBank.Core.Services;
using Dapper;
using Microsoft.Data.Sqlite;

namespace BeeMemoryBank.Api.Services;

/// <summary>
/// What "restore this node only" takes from the live database into the snapshot's before it replaces it: the removals that happened since (tombstones,
/// and the records of the closed processes with the role and folders of a demotion), the trace of permanent deletions, the folder rules that forbid
/// something or make it read-only (those kept by path included), and the limits: an account or role that sees only listed folders now does not come
/// back seeing the whole vault, and then its list comes with it. An account that was deleted or demoted since does not come back, one that changed its
/// role keeps the role and the rules of its own it has now, and a role made again under an old name comes as it is now. Otherwise a plain allow is not
/// taken: the snapshot says what was permitted then.
/// <para>People are recognised by their person id; where the snapshot's database has none yet (a backup from before 2.12), by account id AND name.</para>
/// </summary>
internal sealed class LocalRestoreCarryOver
{
    public const string OpenRemovalMessage =
        "A superadmin is being removed and that is not finished. Restoring this node now could bring that person back, so finish the removal first " +
        "(Admin, Users) and restore afterwards. Nothing was changed.";

    private sealed record Person(long Id, string Username, string PersonId, long IsActive, string Role, string AccessMode);

    // Set by property, not by constructor: the reader cannot tell the type of a computed column of an empty table.
    private sealed class Kept
    {
        public string Subject { get; set; } = "";
        public string FolderId { get; set; } = "";
        public string FollowsId { get; set; } = "";
        public string FolderPath { get; set; } = "";
        public string Effect { get; set; } = "";
        public long ReadOnly { get; set; }
        public string CreatedAt { get; set; } = "";
    }

    // Set by property for the same reason as Kept below: an all-null column gives the reader no type to match a constructor by.
    private sealed class Role
    {
        public string Name { get; set; } = "";
        public string DisplayName { get; set; } = "";
        public string? Description { get; set; }
        public long IsSystem { get; set; }
        public string BasePolicy { get; set; } = "";
        public string AccessMode { get; set; } = "";
        public string CreatedAt { get; set; } = "";
        public string UpdatedAt { get; set; } = "";
    }

    /// <summary>A live, ordinary account that the snapshot's database has too, with its id there.</summary>
    private sealed record Matched(Person Live, long Id, string RoleThere);

    private sealed record Tombstone(string PersonId, string Outcome, string RemovedAt, string? EventId);

    private sealed record ClosedProcess(
        string ProcessId, string PersonId, long? UserId, string AccountsNodeId, string DriverNodeId, string Target, string? TargetRole,
        string? TargetRulesJson, long AllowOpenRole, long Step, string StateJson, string? ReviewJson, string StartedBy, string StartedAt,
        string UpdatedAt, string? ClosedAt, string? Outcome, long Version, string Origin);

    private sealed record Purge(
        string OccurredAt, long? UserId, long? AgentId, string? SourceNodeId, string EntityType, string EntityIdentifier, string? EntityTitle,
        long DeletedArticles, long DeletedFolders, long DeletedMedia, long LamportTs);

    private List<Person> _people = [];
    private List<Tombstone> _tombstones = [];
    private List<ClosedProcess> _processes = [];
    private List<Purge> _purges = [];
    private List<SnapshotFolderRules.Rule> _rules = [];
    private List<Role> _roles = [];
    private List<string> _listedRoles = [];
    private List<(int Table, Kept Rule)> _kept = [];
    private Dictionary<string, string> _folderPaths = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Refused while a removal is open on this node, whoever started it.</summary>
    public static void RequireNoOpenRemoval(SqliteConnection live)
    {
        if (live.ExecuteScalar<long>("SELECT COUNT(*) FROM tbl_offboarding WHERE closed_at IS NULL") > 0)
            throw new RestoreRefusedException(OpenRemovalMessage);
    }

    public static LocalRestoreCarryOver ReadFrom(SqliteConnection live)
    {
        RequireNoOpenRemoval(live);
        return new LocalRestoreCarryOver
        {
            _people = live.Query<Person>(
                "SELECT id AS Id, username AS Username, person_id AS PersonId, is_active AS IsActive, role AS Role, access_mode AS AccessMode FROM tbl_user").AsList(),
            _roles = live.Query<Role>(
                @"SELECT name AS Name, display_name AS DisplayName, description AS Description, is_system AS IsSystem, base_policy AS BasePolicy,
                         access_mode AS AccessMode, created_at AS CreatedAt, updated_at AS UpdatedAt FROM tbl_role").AsList(),
            _listedRoles = live.Query<string>("SELECT name FROM tbl_role WHERE access_mode <> @all", new { all = AccessModes.All }).AsList(),
            _kept = SnapshotFolderRules.KeptTables.SelectMany((table, index) => live.Query<Kept>(
                $@"SELECT CAST({table.Subject} AS TEXT) AS Subject, folder_id AS FolderId, follows_id AS FollowsId, folder_path AS FolderPath,
                          effect AS Effect, is_read_only AS ReadOnly, created_at AS CreatedAt
                     FROM {table.Table}").Select(rule => (index, rule))).ToList(),
            _tombstones = live.Query<Tombstone>(
                "SELECT person_id AS PersonId, outcome AS Outcome, removed_at AS RemovedAt, event_id AS EventId FROM tbl_removed_person").AsList(),
            _processes = live.Query<ClosedProcess>(
                @"SELECT process_id AS ProcessId, person_id AS PersonId, user_id AS UserId, accounts_node_id AS AccountsNodeId,
                         driver_node_id AS DriverNodeId, target AS Target, target_role AS TargetRole, target_rules_json AS TargetRulesJson,
                         allow_open_role AS AllowOpenRole, step AS Step, state_json AS StateJson, review_json AS ReviewJson, started_by AS StartedBy,
                         started_at AS StartedAt, updated_at AS UpdatedAt, closed_at AS ClosedAt, outcome AS Outcome, version AS Version,
                         origin AS Origin
                    FROM tbl_offboarding WHERE closed_at IS NOT NULL").AsList(),
            _purges = live.Query<Purge>(
                @"SELECT occurred_at AS OccurredAt, user_id AS UserId, agent_id AS AgentId, source_node_id AS SourceNodeId, entity_type AS EntityType,
                         entity_identifier AS EntityIdentifier, entity_title AS EntityTitle, deleted_articles AS DeletedArticles,
                         deleted_folders AS DeletedFolders, deleted_media AS DeletedMedia, lamport_ts AS LamportTs
                    FROM tbl_hard_delete_audit").AsList(),
            _rules = SnapshotFolderRules.Read(live, null),
            _folderPaths = live.Query<(string Id, string Path)>("SELECT id, path FROM tbl_folder")
                .ToDictionary(f => f.Id, f => f.Path, StringComparer.OrdinalIgnoreCase),
        };
    }

    /// <summary>The accounts of a database that have no person id (all of them in one from before 2.12). Asked before the migrations give them one.</summary>
    public static IReadOnlyList<long> AccountsWithoutPersonId(SqliteConnection staged) =>
        staged.ExecuteScalar<long>("SELECT COUNT(*) FROM pragma_table_info('tbl_user') WHERE name = 'person_id'") == 0
            ? staged.Query<long>("SELECT id FROM tbl_user").AsList()
            : staged.Query<long>("SELECT id FROM tbl_user WHERE person_id = ''").AsList();

    /// <summary>
    /// Writes it all into the snapshot's database (brought up to the current schema), in the transaction that prepares that database. Returns the
    /// account ids of the live database that no longer name the same person there (or nobody).
    /// </summary>
    public IReadOnlyCollection<long> WriteTo(SqliteConnection staged, SqliteTransaction tx, IReadOnlyList<long> accountsWithoutPersonId)
    {
        AdoptPersonIds(staged, tx, accountsWithoutPersonId);
        var accounts = staged.Query<(long Id, string PersonId)>("SELECT id, person_id FROM tbl_user", transaction: tx)
            .Where(a => a.PersonId.Length > 0)
            .GroupBy(a => a.PersonId, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First().Id, StringComparer.OrdinalIgnoreCase);

        foreach (var tombstone in _tombstones)
            staged.Execute(
                @"INSERT OR REPLACE INTO tbl_removed_person (person_id, outcome, removed_at, event_id)
                  VALUES (@PersonId, @Outcome, @RemovedAt, @EventId)", tombstone, tx);

        var matched = OrdinaryInBoth(staged, tx, accounts);
        var replacedRoles = TakeRolesMadeSince(staged, tx, matched);

        // Superadmins in the snapshot that this node has demoted since: the demotion is applied to them again after the restore, and it
        // must give them what they have now (role, rules, and the whole vault only if they see it now), not what a record said then.
        var demoted = matched.Where(m => IsSuperadmin(m.RoleThere)).ToList();
        var demotedSince = demoted.GroupBy(m => m.Live.PersonId, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First().Live, StringComparer.OrdinalIgnoreCase);

        var moved = matched.Where(m => !IsSuperadmin(m.RoleThere) && !string.Equals(m.RoleThere, m.Live.Role, StringComparison.OrdinalIgnoreCase)
                                       && RoleThere(staged, tx, m.Live.Role)).ToList();
        foreach (var account in moved)
            staged.Execute("UPDATE tbl_user SET role = @role WHERE id = @id", new { role = account.Live.Role, id = account.Id }, tx);

        // Their own rules are the ones they have now. What the snapshot holds of their own is from another role, or from before a promotion (a
        // superadmin's rows stay and do nothing, until the person is not one any more).
        foreach (var account in demoted.Concat(moved))
            staged.Execute(
                "DELETE FROM tbl_folder_acl_entry WHERE user_id = @id; DELETE FROM tbl_folder_acl_path WHERE user_id = @id", new { id = account.Id }, tx);

        foreach (var process in _processes)
        {
            var current = process.Target == "demote" ? demotedSince.GetValueOrDefault(process.PersonId) : null;
            staged.Execute(
                @"INSERT OR REPLACE INTO tbl_offboarding (process_id, person_id, user_id, accounts_node_id, driver_node_id, target, target_role,
                      target_rules_json, allow_open_role, step, state_json, review_json, started_by, started_at, updated_at, closed_at, outcome,
                      version, origin)
                  VALUES (@ProcessId, @PersonId, @UserId, @AccountsNodeId, @DriverNodeId, @Target, @TargetRole, @TargetRulesJson, @AllowOpenRole,
                      @Step, @StateJson, @ReviewJson, @StartedBy, @StartedAt, @UpdatedAt, @ClosedAt, @Outcome, @Version, @Origin)",
                process with
                {
                    UserId = accounts.TryGetValue(process.PersonId, out var id) ? id : null,
                    // Without rules in the record the demotion leaves the rules that are there: the ones carried over.
                    TargetRulesJson = current is null ? OnStagedFolders(staged, tx, process.TargetRulesJson) : null,
                    TargetRole = current is not null && RoleThere(staged, tx, current.Role) ? current.Role : process.TargetRole,
                    AllowOpenRole = current is null ? process.AllowOpenRole : IsLimited(current) ? 0 : 1,
                }, tx);
        }

        CloseProcessesStillOpen(staged, tx);
        RecordDemotions(staged, tx, demoted);
        RecordDeletions(staged, tx, accounts);

        foreach (var purge in _purges)
            staged.Execute(
                @"INSERT INTO tbl_hard_delete_audit (occurred_at, user_id, agent_id, source_node_id, entity_type, entity_identifier, entity_title,
                      deleted_articles, deleted_folders, deleted_media, lamport_ts)
                  SELECT @OccurredAt, @UserId, @AgentId, @SourceNodeId, @EntityType, @EntityIdentifier, @EntityTitle,
                      @DeletedArticles, @DeletedFolders, @DeletedMedia, @LamportTs
                   WHERE NOT EXISTS (SELECT 1 FROM tbl_hard_delete_audit WHERE entity_type = @EntityType AND entity_identifier = @EntityIdentifier
                                        AND lamport_ts = @LamportTs AND occurred_at = @OccurredAt)", purge, tx);

        var (limitedPeople, limitedRoles) = KeepLimits(staged, tx, accounts);
        limitedPeople.UnionWith(demoted.Concat(moved).Select(account => account.Id));
        limitedRoles.UnionWith(replacedRoles);
        WriteRules(staged, tx, accounts, limitedPeople, limitedRoles);

        return _people
            .Where(p => !accounts.TryGetValue(p.PersonId, out var id) || id != p.Id)
            .Select(p => p.Id)
            .ToList();
    }

    private List<Matched> OrdinaryInBoth(SqliteConnection staged, SqliteTransaction tx, IReadOnlyDictionary<string, long> accounts) =>
        _people.Where(p => p.IsActive != 0 && !IsSuperadmin(p.Role) && accounts.ContainsKey(p.PersonId))
            .Select(p => new Matched(p, accounts[p.PersonId],
                staged.ExecuteScalar<string?>("SELECT role FROM tbl_user WHERE id = @id", new { id = accounts[p.PersonId] }, tx) ?? ""))
            .ToList();

    /// <summary>
    /// The roles those accounts hold now that the snapshot's database does not have: none of that name, or an earlier one that was deleted since
    /// (another creation time). They come as they are now, and their rules are replaced by the live ones. Returns their names.
    /// </summary>
    private List<string> TakeRolesMadeSince(SqliteConnection staged, SqliteTransaction tx, IReadOnlyList<Matched> matched)
    {
        var taken = new List<string>();
        foreach (var role in _roles.Where(r => matched.Any(m => string.Equals(m.Live.Role, r.Name, StringComparison.OrdinalIgnoreCase))))
        {
            var createdThere = staged.ExecuteScalar<string?>("SELECT created_at FROM tbl_role WHERE name = @Name", new { role.Name }, tx);
            if (createdThere == role.CreatedAt) continue;

            staged.Execute(
                "DELETE FROM tbl_role_folder_acl_entry WHERE role_name = @Name; DELETE FROM tbl_role_folder_acl_path WHERE role_name = @Name",
                new { role.Name }, tx);
            staged.Execute(
                @"INSERT INTO tbl_role (name, display_name, description, is_system, base_policy, access_mode, created_at, updated_at)
                  VALUES (@Name, @DisplayName, @Description, @IsSystem, @BasePolicy, @AccessMode, @CreatedAt, @UpdatedAt)
                  ON CONFLICT(name) DO UPDATE SET display_name = excluded.display_name, description = excluded.description,
                      base_policy = excluded.base_policy, access_mode = excluded.access_mode, created_at = excluded.created_at,
                      updated_at = excluded.updated_at", role, tx);
            taken.Add(role.Name);
        }
        return taken;
    }

    /// <summary>
    /// A demotion that no removal recorded (a superadmin demoted by hand) leaves nothing for the restored node to repeat, and the snapshot's
    /// superadmin would stay one. It is recorded like the last step of a removal, so the same code takes the rights, the doors and the agents.
    /// </summary>
    private void RecordDemotions(SqliteConnection staged, SqliteTransaction tx, IReadOnlyList<Matched> demoted)
    {
        var now = DateTime.UtcNow.ToString("O");
        // The staged database already carries the identity the restored node takes: the record is its own.
        var self = staged.ExecuteScalar<string?>("SELECT lower(node_id) FROM tbl_node_identity LIMIT 1", transaction: tx) ?? "";
        foreach (var account in demoted)
        {
            var person = account.Live.PersonId;
            if (_processes.Any(p => p.Target == "demote" && string.Equals(p.PersonId, person, StringComparison.OrdinalIgnoreCase))) continue;
            if (staged.ExecuteScalar<long>("SELECT COUNT(*) FROM tbl_removed_person WHERE person_id = @person COLLATE NOCASE AND outcome = 'deleted'",
                    new { person }, tx) > 0) continue;

            staged.Execute("INSERT OR IGNORE INTO tbl_removed_person (person_id, outcome, removed_at) VALUES (@person, 'demoted', @now)",
                new { person, now }, tx);
            staged.Execute(
                @"INSERT INTO tbl_offboarding (process_id, person_id, user_id, accounts_node_id, driver_node_id, target, target_role,
                      allow_open_role, step, started_at, updated_at, closed_at, outcome)
                  VALUES (@process, @person, @id, @self, @self, 'demote', @role, @open, 6, @now, @now, @now, 'demoted')",
                new
                {
                    process = Guid.NewGuid().ToString("D"), person, id = account.Id, self, role = account.Live.Role,
                    open = IsLimited(account.Live) ? 0 : 1, now,
                }, tx);
        }
    }

    /// <summary>An account deleted since the snapshot does not come back: it is deleted again, the way a removed person is.</summary>
    private void RecordDeletions(SqliteConnection staged, SqliteTransaction tx, IReadOnlyDictionary<string, long> accounts)
    {
        var active = _people.Where(p => p.IsActive != 0).Select(p => p.PersonId).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var now = DateTime.UtcNow.ToString("O");
        foreach (var person in _people.Where(p => p.IsActive == 0 && accounts.ContainsKey(p.PersonId) && !active.Contains(p.PersonId)))
            staged.Execute(
                @"INSERT INTO tbl_removed_person (person_id, outcome, removed_at) VALUES (@PersonId, 'deleted', @now)
                  ON CONFLICT(person_id) DO UPDATE SET outcome = 'deleted' WHERE tbl_removed_person.outcome = 'demoted'",
                new { person.PersonId, now }, tx);
    }

    private void AdoptPersonIds(SqliteConnection staged, SqliteTransaction tx, IReadOnlyList<long> without)
    {
        foreach (var id in without)
        {
            var name = staged.ExecuteScalar<string?>("SELECT username FROM tbl_user WHERE id = @id", new { id }, tx);
            var live = _people.FirstOrDefault(p => p.Id == id && string.Equals(NameOf(p), name, StringComparison.OrdinalIgnoreCase));
            if (live is { PersonId.Length: > 0 })
                staged.Execute("UPDATE tbl_user SET person_id = @PersonId WHERE id = @id", new { live.PersonId, id }, tx);
        }
    }

    // A deleted account is renamed to "name_del_xxx" to release the name.
    private static string NameOf(Person person) =>
        person.IsActive == 0 && person.Username.LastIndexOf("_del_", StringComparison.Ordinal) is var at and > 0
            ? person.Username[..at]
            : person.Username;

    /// <summary>A demotion names its folders by id, which may be another id in the snapshot's content: the live folder of the same path is named.</summary>
    private string? OnStagedFolders(SqliteConnection staged, SqliteTransaction tx, string? rulesJson)
    {
        if (string.IsNullOrEmpty(rulesJson) || JsonSerializer.Deserialize<List<DemotionFolderRule>>(rulesJson) is not { } rules) return rulesJson;
        var mapped = rules.Select(rule =>
        {
            if (!_folderPaths.TryGetValue(rule.FolderId.ToString(), out var path)) return rule;
            var there = staged.ExecuteScalar<string?>("SELECT id FROM tbl_folder WHERE path = @path AND status = 'A' LIMIT 1", new { path }, tx);
            return there is null ? rule : rule with { FolderId = Guid.Parse(there) };
        }).ToList();
        return JsonSerializer.Serialize(mapped);
    }

    /// <summary>
    /// A removal the snapshot holds as open is not open any more (the live database has none open): left as it is, nobody could finish it on this new
    /// node, and it would keep the tombstone of its person from being applied. It ends the way it was meant to.
    /// </summary>
    private static void CloseProcessesStillOpen(SqliteConnection staged, SqliteTransaction tx)
    {
        var now = DateTime.UtcNow.ToString("O");
        staged.Execute(
            @"INSERT OR IGNORE INTO tbl_removed_person (person_id, outcome, removed_at)
              SELECT person_id, CASE target WHEN 'demote' THEN 'demoted' ELSE 'deleted' END, @now
                FROM tbl_offboarding WHERE closed_at IS NULL", new { now }, tx);
        staged.Execute(
            @"UPDATE tbl_offboarding SET closed_at = @now, updated_at = @now, step = 6,
                     outcome = CASE target WHEN 'demote' THEN 'demoted' ELSE 'deleted' END
               WHERE closed_at IS NULL", new { now }, tx);
    }

    /// <summary>
    /// Limits to what is listed every account and role of the snapshot that is limited now and would not be there. Only ever limits: what was
    /// opened since the snapshot stays as the snapshot has it. Returns the accounts (by their id there) and the roles it limited.
    /// </summary>
    private (HashSet<long> People, HashSet<string> Roles) KeepLimits(SqliteConnection staged, SqliteTransaction tx, IReadOnlyDictionary<string, long> accounts)
    {
        var roles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var name in _listedRoles)
            if (staged.Execute("UPDATE tbl_role SET access_mode = @listed, base_policy = 'closed' WHERE name = @name AND access_mode <> @listed",
                    new { name, listed = AccessModes.Listed }, tx) > 0)
                roles.Add(name);

        var people = new HashSet<long>();
        foreach (var person in _people)
        {
            // A superadmin sees everything whatever the account says.
            if (IsSuperadmin(person.Role)) continue;
            if (!accounts.TryGetValue(person.PersonId, out var id)) continue;

            var there = staged.QuerySingle<(string Role, string Mode, string? RoleMode)>(
                @"SELECT u.role, u.access_mode, r.access_mode FROM tbl_user u LEFT JOIN tbl_role r ON r.name = u.role WHERE u.id = @id",
                new { id }, tx);
            var ownNow = person.AccessMode != AccessModes.All;
            var limitedNow = IsLimited(person);
            var ownThere = there.Mode != AccessModes.All;
            var limitedThere = ownThere || (there.RoleMode is not null && there.RoleMode != AccessModes.All);
            // A superadmin there is demoted again after the restore: the list has to be in place for that.
            if ((ownNow && !ownThere) || (limitedNow && (!limitedThere || IsSuperadmin(there.Role))))
            {
                staged.Execute("UPDATE tbl_user SET access_mode = @listed WHERE id = @id", new { id, listed = AccessModes.Listed }, tx);
                people.Add(id);
            }
        }
        return (people, roles);
    }

    private void WriteRules(SqliteConnection staged, SqliteTransaction tx, IReadOnlyDictionary<string, long> accounts, IReadOnlySet<long> limitedPeople,
        IReadOnlySet<string> limitedRoles)
    {
        var carried = new List<SnapshotFolderRules.Rule>();
        foreach (var rule in SnapshotFolderRules.InPlacingOrder(_rules))
        {
            object subject;
            if (rule.SubjectColumn == "user_id")
            {
                if (IdThere(accounts, Convert.ToInt64(rule.Subject)) is not { } id) continue;
                if (rule.Effect == "allow" && rule.ReadOnly == 0 && !limitedPeople.Contains(id)) continue;
                subject = id;
            }
            else
            {
                if (!RoleThere(staged, tx, (string)rule.Subject)) continue;
                if (rule.Effect == "allow" && rule.ReadOnly == 0 && !limitedRoles.Contains((string)rule.Subject)) continue;
                subject = rule.Subject;
            }

            carried.Add(rule with { Subject = subject });

            // Already said, at least as strictly, for this path. An allow on a deleted folder gives nothing, so it does not say one that gives.
            if (staged.ExecuteScalar<long>(
                    $@"SELECT COUNT(*) FROM {rule.Table} a JOIN tbl_folder f ON f.id = a.folder_id
                        WHERE a.{rule.SubjectColumn} = @subject AND a.effect = @effect AND f.path = @path AND a.is_read_only >= @readOnly
                          AND (@effect = 'deny' OR @givesNothing OR f.status = 'A')",
                    new { subject, effect = rule.Effect, path = rule.Folder.Path, readOnly = rule.ReadOnly, givesNothing = rule.GivesNothing }, tx) > 0) continue;

            SnapshotFolderRules.Place(staged, tx, rule with { Subject = subject });
        }
        // Also the ones the snapshot already says for the live path: the folder they were written on may be elsewhere in it.
        SnapshotFolderRules.FollowContent(staged, tx, carried);
        WriteKeptRules(staged, tx, accounts);
    }

    private void WriteKeptRules(SqliteConnection staged, SqliteTransaction tx, IReadOnlyDictionary<string, long> accounts)
    {
        foreach (var (table, rule) in _kept)
        {
            object subject;
            if (table == 0)
            {
                if (IdThere(accounts, long.Parse(rule.Subject, System.Globalization.CultureInfo.InvariantCulture)) is not { } id) continue;
                subject = id;
            }
            else
            {
                if (!RoleThere(staged, tx, rule.Subject)) continue;
                subject = rule.Subject;
            }

            var (name, column) = SnapshotFolderRules.KeptTables[table];
            staged.Execute(
                $@"INSERT OR IGNORE INTO {name} ({column}, folder_id, follows_id, folder_path, effect, is_read_only, created_at)
                   VALUES (@subject, @FolderId, @FollowsId, @FolderPath, @Effect, @ReadOnly, @CreatedAt)",
                new { subject, rule.FolderId, rule.FollowsId, rule.FolderPath, rule.Effect, rule.ReadOnly, rule.CreatedAt }, tx);
        }
        SnapshotFolderRules.FollowKept(staged, tx);
    }

    private static bool IsSuperadmin(string? role) => string.Equals(role, UserRoles.Superadmin, StringComparison.OrdinalIgnoreCase);

    /// <summary>Whether a live account sees only listed folders, by what it says itself or by what its role says.</summary>
    private bool IsLimited(Person person) =>
        person.AccessMode != AccessModes.All || _listedRoles.Contains(person.Role, StringComparer.OrdinalIgnoreCase);

    /// <summary>The id the person of a live account has in the snapshot's database, or nothing when they are not in it.</summary>
    private long? IdThere(IReadOnlyDictionary<string, long> accounts, long liveId) =>
        _people.FirstOrDefault(p => p.Id == liveId) is { } person && accounts.TryGetValue(person.PersonId, out var id) ? id : null;

    private static bool RoleThere(SqliteConnection staged, SqliteTransaction tx, string name) =>
        staged.ExecuteScalar<long>("SELECT COUNT(*) FROM tbl_role WHERE name = @name", new { name }, tx) > 0;
}
