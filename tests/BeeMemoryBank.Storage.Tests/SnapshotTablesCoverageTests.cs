using BeeMemoryBank.Storage.Sqlite;
using FluentAssertions;
using Xunit;

namespace BeeMemoryBank.Storage.Tests;

/// <summary>
/// Forces a decision about every table in the schema: does it travel to other nodes, or not?
///
/// <para>Filtering used to work by deny-list — name the secrets, ship the rest — so the answer for
/// any table nobody thought about was "ship it, with its contents". Several went out that way
/// (<c>tbl_remote_api_token</c>, <c>tbl_search_index_key</c>, <c>tbl_dek_rotation_state</c>), and
/// nothing anywhere would have told us. The filter is now an allow-list, which makes the silent
/// default safe, but says nothing about whether a new CONTENT table was remembered — a table left
/// off <see cref="SnapshotTables.Replicated"/> simply never reaches a joining node, and the symptom
/// is missing content on one machine months later.</para>
///
/// <para>So this test enumerates the real schema and requires every table to appear in exactly one
/// of the lists below. Adding a migration with a new table turns this red until someone writes down
/// which kind it is. That is the entire point: the failure is at the keyboard, not in production.</para>
/// </summary>
public class SnapshotTablesCoverageTests
{
    /// <summary>
    /// Tables that stay on the node that owns them. Each entry is a deliberate "no" — node
    /// identity, credentials, per-user state, local bookkeeping, or an index the receiving node
    /// rebuilds for itself.
    /// </summary>
    private static readonly string[] LocalOnly =
    [
        // Identity, keys, accounts — the reason peer packages exist at all.
        "tbl_node_identity", "tbl_key_slot", "tbl_user", "tbl_session",
        "tbl_agent", "tbl_agent_access", "tbl_folder_acl_entry",
        "tbl_role", "tbl_role_folder_acl_entry",
        // Rules that lost their folder row and keep its path (migration 053): the same kind as the two tables above.
        "tbl_folder_acl_path", "tbl_role_folder_acl_path",

        // Credentials this node holds for OTHER people's nodes, and tokens it issued for its own.
        "tbl_remote_account", "tbl_remote_subscription", "tbl_remote_api_token",

        // Keys for host-side stores outside this database (the API's chat.db), wrapped with this
        // node's own DEK. A joiner has its own stores and creates its own keys.
        "tbl_node_data_key",

        // Per-user, and meaningless against another node's user ids.
        "tbl_favorite",

        // The event log and everything describing this node's place in the network. A joiner
        // starts its own history; a restored node must not inherit the originator's positions.
        "tbl_event", "tbl_sync_position", "tbl_sync_push_position", "tbl_sync_quarantine",
        "tbl_whitelist", "tbl_restore_replay_shield", "tbl_restore_event_state",
        "tbl_compaction_log", "tbl_dek_rotation_state",

        // A blind node's own flags (reseed needed, the pairing secret): about this one node, and
        // the pairing secret must never leave it.
        "tbl_blind_state",

        // Audit trails: this node's record of what happened here.
        "tbl_audit_log", "tbl_hard_delete_audit",

        // Search state. Rebuilt locally from the content that IS replicated, and the index key is
        // wrapped with this node's own DEK.
        "tbl_search_index_key", "tbl_search_index_manifest", "tbl_search_segment_tombstone",
        "tbl_article_chunk_embedding",
        // What this node's index and vectors were built from (migration 052): a joiner starts empty and builds its own.
        "tbl_search_state",

        // Events this database already holds the effect of (migration 058): a join snapshot carries the table beside the replicated
        // ones, a restore leaves it alone.
        "tbl_sync_covered_event",
        // Attachment links not made yet (migration 058): travels and stays like the table above.
        "tbl_media_waiting_link",

        // Blind-node recovery bookkeeping (migration 030): retires waiting for their covering box,
        // and which boxes this PC's own slot has already been tried on.
        "tbl_recovery_box_pending_retire", "tbl_recovery_box_check",
        // The mark that a box was retired with the proof of one password (057): this node's own judgement, as the check cache above is.
        "tbl_recovery_box_covered",

        // One-time restore codes a blind node issued (migration 031) — a credential and its log.
        "tbl_blind_restore_code",

        // A blind host's adopted baseline and its blob list (migration 039, step-a-spec 9.1): the baseline itself travels
        // in format-2 packages as encrypted files, never as rows of a snapshot.
        "tbl_baseline", "tbl_baseline_blob",

        // This node's own ways to reach each peer and how each went (migration 044, LAN sync): another node's view of the network is its own.
        "tbl_peer_channel",

        // Which of two competing identity keys of a node this node saw (migration 049, plan WS-D D2): this node's own judgement until a confirm
        // settles it; a joiner learns the settled key from the whitelist and the key history.
        "tbl_node_key_conflict",

        // The invitations this full node made to blind copies (migration 041): bearer-secret hashes, the redeeming device's keys and, until the owner
        // decides, its backup key under this node's DEK. About this one node; a join snapshot or a package empties it (FilterSecretsFrom).
        "tbl_blind_invite",

        // Node-local state of shared-node doors on this node (migration 050): self-ownership, publisher digest/version, pending/applied payload and errors.
        "tbl_shared_doors_state",
        // The removal processes this node drives or follows and what each step waits for (migration 051): the target role and folders of a demotion
        // live only here; other nodes learn the process from its offboarding_state events, never from a snapshot.
        "tbl_offboarding", "tbl_offboarding_node",
        // The administrator's checks of shared servers for one removal (057): entered on the node that drives it, never taken from another.
        "tbl_removal_check",
    ];

    [Fact]
    public void EveryTableInTheSchema_IsClassified()
    {
        var schemaTables = ReadSchemaTableNames();
        schemaTables.Should().NotBeEmpty("the migrations must have produced a schema to check");

        var classified = new HashSet<string>(
            SnapshotTables.Replicated
                .Concat(SnapshotTables.SchemaMeta)
                .Concat(SnapshotTables.StrippedByDropping)
                .Concat(LocalOnly),
            StringComparer.OrdinalIgnoreCase);

        var unclassified = schemaTables.Where(t => !classified.Contains(t)).ToList();

        unclassified.Should().BeEmpty(
            "every table has to be either replicated to peers or deliberately kept local. " +
            "Add each of these to SnapshotTables.Replicated (content other nodes need) or to " +
            "LocalOnly in this test (node-local), and say why in a comment");
    }

    [Fact]
    public void NoTableIsBothReplicatedAndLocal()
    {
        var replicated = new HashSet<string>(SnapshotTables.Replicated, StringComparer.OrdinalIgnoreCase);

        // A table in both lists means two people answered the question differently, which is how
        // the three drifted copies of this list came about in the first place.
        replicated.Overlaps(LocalOnly).Should().BeFalse();
        replicated.Overlaps(SnapshotTables.StrippedByDropping).Should().BeFalse();
        replicated.Overlaps(SnapshotTables.SchemaMeta).Should().BeFalse();
    }

    [Fact]
    public void BlobsAreImportedFirst()
    {
        // Article bodies and versions address their ciphertext by hash into tbl_blob. Import it
        // later and a crash mid-import leaves bodies whose bytes are not there yet; the row looks
        // fine and reads as empty. The list is used as an ordered import plan, so this is a
        // property of the list itself, not of any one caller.
        SnapshotTables.Replicated[0].Should().Be("tbl_blob");
    }

    [Fact]
    public void ContentTablesPeersDependOn_AreReplicated()
    {
        // Pins the drift that started this: two of the three copies of the list omitted comments
        // and article history, so joiners silently received neither.
        SnapshotTables.Replicated.Should().Contain("tbl_comment");
        SnapshotTables.Replicated.Should().Contain("tbl_article_version");
        SnapshotTables.Replicated.Should().Contain("tbl_article_body");
    }

    [Fact]
    public void TheControlTables_AreExactlyTheClearRecoveryAndKeyTables_AndAllReplicated()
    {
        // step-a-spec 8.4: control.db of a format-2 package holds these and nothing else; a table added here travels
        // in clear beside the encrypted baseline, so the list is pinned.
        SnapshotTables.Control.Should().BeEquivalentTo(new[]
        {
            "tbl_metadata_key", "tbl_metadata_activation",
            "tbl_recovery_box", "tbl_dek_retired_link", "tbl_state_anchor", "tbl_sealed_secret",
            // The retired identity keys (migration 049, plan WS-D D4): public keys, counters, event ids and signatures, nothing human-authored.
            "tbl_node_key_history",
        });
        SnapshotTables.Replicated.Should().Contain(SnapshotTables.Control);
    }

    private static List<string> ReadSchemaTableNames()
    {
        using var factory = DbConnectionFactory.CreateInMemory($"snapshot_tables_{Guid.NewGuid():N}");
        var runner = new MigrationRunner(factory);
        runner.RunMigrationsAsync().GetAwaiter().GetResult();

        using var conn = factory.CreateConnection();
        using var cmd = conn.CreateCommand();
        // FTS shadow tables are an implementation detail of a virtual table the receiving node
        // creates for itself; they are never imported or filtered by name.
        cmd.CommandText = @"SELECT name FROM sqlite_master
                            WHERE type = 'table'
                              AND name NOT LIKE 'sqlite_%'
                              AND name NOT LIKE 'fts_%'
                              AND name NOT LIKE '%_fts%'";
        using var reader = cmd.ExecuteReader();

        var names = new List<string>();
        while (reader.Read()) names.Add(reader.GetString(0));
        return names;
    }
}
