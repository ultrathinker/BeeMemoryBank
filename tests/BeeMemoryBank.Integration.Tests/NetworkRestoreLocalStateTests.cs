using BeeMemoryBank.Api.Services;
using BeeMemoryBank.Core.Services;
using BeeMemoryBank.Core.Models;
using BeeMemoryBank.Crypto;
using BeeMemoryBank.Storage.Sqlite;
using BeeMemoryBank.Sync;
using BeeMemoryBank.Vault.Metadata;
using Dapper;

namespace BeeMemoryBank.Integration.Tests;

/// <summary>
/// What a network restore must leave alone: it replaces the replicated content of a node, never what the node keeps about itself and its peers
/// (read positions of their logs, folder rules, the current metadata keys), and a failure of it leaves the live database as it was.
/// </summary>
[Collection(HeavyOperationCollection.Name)]
public sealed class NetworkRestoreLocalStateTests(SealedNodeTemplate template) : IClassFixture<SealedNodeTemplate>
{
    private static SnapshotService Restorer(SealedNode node) => new(node.Dir, node.Factory, node.NodeRepo, new NullLamportClock(),
        replayShieldRepo: new RestoreReplayShieldRepository(node.Factory), whitelistRepo: new WhitelistRepository(node.Factory),
        keys: new SessionSnapshotKeyOperations(node.Session));

    private static RestoreNetworkEventPayload Payload() => new("hash", "ts", 1, "exp", "https://example.invalid/x", false);

    private static async Task<SyncEvent> RestoreEventAsync(SealedNode node) => new()
    {
        EventId = Guid.NewGuid(), NodeId = (await node.NodeRepo.GetAsync())!.NodeId, LamportTs = 100, EventType = "restore_network", ProtocolVersion = 1,
        CreatedAt = DateTime.UtcNow,
    };

    private static void Execute(SealedNode node, string sql, object? args = null)
    {
        using var c = node.Factory.CreateConnection();
        c.Execute(sql, args);
    }

    private static T Scalar<T>(SealedNode node, string sql, object? args = null)
    {
        using var c = node.Factory.CreateConnection();
        return c.ExecuteScalar<T>(sql, args)!;
    }

    private static void Folder(SealedNode node, Guid id, string path, string status = "A")
    {
        var name = path[(path.LastIndexOf('/') + 1)..];
        var parent = path.LastIndexOf('/') == 0 ? null : path[..path.LastIndexOf('/')];
        Execute(node,
            @"INSERT INTO tbl_folder (id, path, name, parent_path, status, lamport_ts, created_at, updated_at)
              VALUES (@id, @path, @name, @parent, @status, 5, '2026-01-01T00:00:00Z', '2026-01-01T00:00:00Z')",
            new { id, path, name, parent, status });
    }

    // ------------------------------------------------------------ read positions (B1)

    [Fact]
    public async Task The_read_positions_of_the_peers_logs_are_the_peers_numbers_and_stay_as_they_are()
    {
        using var node = await SealedNode.CreateAsync(template);
        var service = Restorer(node);
        var snapshot = await service.CreateAsync(filterSecrets: false, sign: false);
        var ahead = Guid.NewGuid();
        var behind = Guid.NewGuid();
        Execute(node, "INSERT INTO tbl_sync_position (remote_node_id, last_sequence_num, updated_at) VALUES (@ahead, 8500, '2026-01-01T00:00:00Z'), (@behind, 320, '2026-01-01T00:00:00Z')",
            new { ahead, behind });
        // This node's own log numbers events of the peer "behind" far above what it has read of that peer's log.
        Execute(node,
            @"INSERT INTO tbl_event (event_id, sequence_num, node_id, lamport_ts, event_type, payload, signature, protocol_version, created_at)
              VALUES (@id, 9000, @behind, 1, 'article_create', '{}', zeroblob(64), 3, 'now')", new { id = Guid.NewGuid(), behind });

        await service.ApplyNetworkRestoreAsync(service.GetSnapshotPath(snapshot.FileName), Payload(), await RestoreEventAsync(node));

        var positions = new SyncPositionRepository(node.Factory);
        (await positions.GetAsync(ahead))!.LastSequenceNum.Should().Be(8500, "the peer's log was not replaced: the position in it is still right");
        (await positions.GetAsync(behind))!.LastSequenceNum.Should().Be(320, "a position is the peer's number, never a number of this node's log");
    }

    // ------------------------------------------------------------ a snapshot of an earlier release

    /// <summary>
    /// A release without the history of names and the writers' tags takes a snapshot without their tables. What the node
    /// has recorded in them describes the content the restore replaces, and refers to articles that may be gone.
    /// </summary>
    [Fact]
    public async Task A_snapshot_without_a_table_leaves_that_table_empty()
    {
        using var node = await SealedNode.CreateAsync(template);
        var service = Restorer(node);
        string[] tables = ["tbl_article_tag_origin", "tbl_name_operation"];
        var schema = tables.SelectMany(table =>
        {
            using var c = node.Factory.CreateConnection();
            return c.Query<string>("SELECT sql FROM sqlite_master WHERE tbl_name = @table AND sql IS NOT NULL ORDER BY type DESC", new { table }).ToList();
        }).ToList();
        foreach (var table in tables)
            Execute(node, $"DROP TABLE {table}");
        var snapshot = await service.CreateAsync(filterSecrets: false, sign: false);
        foreach (var statement in schema)
            Execute(node, statement);
        var article = Guid.NewGuid();
        Execute(node,
            "INSERT INTO tbl_article (id, title, tree_path, status, created_at, updated_at) VALUES (@article, 't', '/', 'A', @now, @now)",
            new { article, now = DateTime.UtcNow });
        Execute(node, "INSERT INTO tbl_article_tag_origin (article_id, name, lamport_ts) VALUES (@article, 'todo', 7)", new { article });
        Execute(node, "INSERT INTO tbl_name_operation (kind, subject, target, lamport_ts) VALUES ('tag_rename', 'todo', 'tasks', 8)");

        await service.ApplyNetworkRestoreAsync(service.GetSnapshotPath(snapshot.FileName), Payload(), await RestoreEventAsync(node));

        Scalar<long>(node, "SELECT COUNT(*) FROM tbl_article WHERE id = @article", new { article }).Should().Be(0);
        Scalar<long>(node, "SELECT COUNT(*) FROM tbl_article_tag_origin").Should().Be(0);
        Scalar<long>(node, "SELECT COUNT(*) FROM tbl_name_operation").Should().Be(0);
    }

    [Fact]
    public async Task A_snapshot_of_release_2_13_is_restored_with_its_folders_articles_and_rules()
    {
        using var node = await SealedNode.CreateAsync(template);
        var service = Restorer(node);
        List<string> folders, articles, rules;
        using (var conn = node.Factory.CreateConnection())
        {
            await conn.ExecuteAsync(PreHistoryBank.WithoutTheHistory + PreHistoryBank.TheLedgerToo);
            await PreHistoryBank.FillAsync(conn);
            folders = (await conn.QueryAsync<string>(PreHistoryBank.Folders)).ToList();
            articles = (await conn.QueryAsync<string>(PreHistoryBank.ArticlesBefore)).ToList();
            rules = (await conn.QueryAsync<string>(PreHistoryBank.Rules)).ToList();
        }
        var snapshot = await service.CreateAsync(filterSecrets: false, sign: false);
        // The node that restores has been updated.
        await new MigrationRunner(node.Factory).RunMigrationsAsync();

        await service.ApplyNetworkRestoreAsync(service.GetSnapshotPath(snapshot.FileName), Payload(), await RestoreEventAsync(node));

        for (var computed = 0; computed < 2; computed++)
        {
            using (var conn = node.Factory.CreateConnection())
            {
                (await conn.QueryAsync<string>(PreHistoryBank.Folders)).Should().Equal(folders);
                (await conn.QueryAsync<string>(PreHistoryBank.ArticlesAfter)).Should().Equal(articles);
                (await conn.QueryAsync<string>(PreHistoryBank.Rules)).Should().Equal(rules);
            }
            await new FolderRepository(node.Factory, new CallerScopeHolder()).RebuildFoldersAsync();
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task The_stand_in_above_a_mirror_is_not_restored_as_a_folder(bool mirrorGone)
    {
        using var node = await SealedNode.CreateAsync(template);
        var service = Restorer(node);
        var team = await RenamedFolderOverAMirror.MakeAsync(node.Factory, mirrorGone);
        var snapshot = await service.CreateAsync(filterSecrets: false, sign: false);

        await service.ApplyNetworkRestoreAsync(service.GetSnapshotPath(snapshot.FileName), Payload(), await RestoreEventAsync(node));

        RenamedFolderOverAMirror.IsAsItWas(node.Factory, team, mirrorGone);
    }

    // ------------------------------------------------------------ waiting attachments

    [Fact]
    public async Task An_attachment_whose_article_the_snapshot_has_is_linked_by_the_restore()
    {
        using var node = await SealedNode.CreateAsync(template);
        var service = Restorer(node);
        var article = Guid.NewGuid();
        Execute(node,
            "INSERT INTO tbl_article (id, title, tree_path, status, created_at, updated_at) VALUES (@article, 't', '/', 'A', @now, @now)",
            new { article, now = DateTime.UtcNow });
        var media = new BeeMemoryBank.Core.Models.Media
        {
            Id = Guid.NewGuid(), FileName = "a.png", ContentType = "image/png", FileSize = 3, EncryptedDek = [1], DekIV = [2], IV = [3],
            Status = "A", LamportTs = 1, UploadedBy = BeeMemoryBank.Core.Models.Media.AwaitingByCreate(article), CreatedAt = DateTime.UtcNow,
        };
        await new MediaRepository(node.Factory, new CallerScopeHolder()).CreateAsync(media);
        var snapshot = await service.CreateAsync(filterSecrets: false, sign: false);

        await service.ApplyNetworkRestoreAsync(service.GetSnapshotPath(snapshot.FileName), Payload(), await RestoreEventAsync(node));

        (await new MediaRepository(node.Factory, new CallerScopeHolder()).GetByIdAsync(media.Id))!.ArticleId.Should().Be(article);
    }

    // ------------------------------------------------------------ metadata keys (B9)

    [Fact]
    public async Task A_snapshot_from_before_a_rotation_keeps_the_current_metadata_key()
    {
        using var node = await SealedNode.CreateAsync(template);
        var service = Restorer(node);
        var first = AddMetadataKey(node, generation: 1);
        var snapshot = await service.CreateAsync(filterSecrets: false, sign: false);
        var newest = AddMetadataKey(node, generation: 2);

        await service.ApplyNetworkRestoreAsync(service.GetSnapshotPath(snapshot.FileName), Payload(), await RestoreEventAsync(node));

        var after = new MetadataKeyRing(node.Factory, node.Session);
        after.Current!.Generation.Should().Be(2, "the node goes on writing under the newest key, not under the one the rotation retired");
        after.CanOpen(newest).Should().BeTrue("an event of a node that has not restored yet is sealed under it");
        after.CanOpen(first).Should().BeTrue();
    }

    /// <summary>A metadata key of the given generation wrapped under the node's master key; returns its id.</summary>
    private static string AddMetadataKey(SealedNode node, int generation)
    {
        var (mek, row) = MetadataKeyCrypto.Create(generation, node.CopyDek());
        Array.Clear(mek);
        Execute(node,
            @"INSERT INTO tbl_metadata_key (key_id, generation, dek_fingerprint, epoch_hint, wrapped, iv, author_node_id, created_at, lamport_ts, event_id)
              VALUES (@KeyId, @Generation, @DekFingerprint, 0, @Wrapped, @Iv, 'author', '2026-01-01T00:00:00Z', 50, @Event)",
            new { row.KeyId, row.Generation, row.DekFingerprint, row.Wrapped, row.Iv, Event = Guid.NewGuid() });
        return row.KeyId;
    }

    // ------------------------------------------------------------ folder rules (A-04)

    private sealed record Rule(string Subject, string Effect, long ReadOnly, string Path);

    /// <summary>The rules of the user and the role as the access checks see them: what each one forbids or permits, by path.</summary>
    private static List<Rule> Rules(SealedNode node)
    {
        using var c = node.Factory.CreateConnection();
        return c.Query<Rule>(
            @"SELECT 'user:' || a.user_id AS Subject, a.effect AS Effect, a.is_read_only AS ReadOnly, f.path AS Path
                FROM tbl_folder_acl_entry a LEFT JOIN tbl_folder f ON f.id = a.folder_id
              UNION ALL
              SELECT 'role:' || r.role_name, r.effect, r.is_read_only, f.path
                FROM tbl_role_folder_acl_entry r LEFT JOIN tbl_folder f ON f.id = r.folder_id").AsList();
    }

    private static void UserRule(SealedNode node, long userId, Guid folderId, string effect, bool readOnly = false) =>
        Execute(node, "INSERT INTO tbl_folder_acl_entry (user_id, folder_id, effect, is_read_only, created_at) VALUES (@userId, @folderId, @effect, @readOnly, '2026-01-01T00:00:00Z')",
            new { userId, folderId, effect, readOnly });

    private static void RoleRule(SealedNode node, Guid folderId, string effect, bool readOnly = false) =>
        Execute(node, "INSERT INTO tbl_role_folder_acl_entry (role_name, folder_id, effect, is_read_only, created_at) VALUES ('user', @folderId, @effect, @readOnly, '2026-01-01T00:00:00Z')",
            new { folderId, effect, readOnly });

    [Theory]
    [InlineData("deny", false)]
    [InlineData("allow", false)]
    [InlineData("allow", true)]
    public async Task A_rule_on_a_folder_the_snapshot_does_not_have_keeps_its_path_on_a_deleted_folder(string effect, bool readOnly)
    {
        using var node = await SealedNode.CreateAsync(template);
        var service = Restorer(node);
        var snapshot = await service.CreateAsync(filterSecrets: false, sign: false);
        var folderId = Guid.NewGuid();
        Folder(node, folderId, "/Created-after-the-snapshot");
        var userId = Scalar<long>(node, "SELECT id FROM tbl_user LIMIT 1");
        UserRule(node, userId, folderId, effect, readOnly);
        RoleRule(node, folderId, effect, readOnly);
        var before = Rules(node);

        await service.ApplyNetworkRestoreAsync(service.GetSnapshotPath(snapshot.FileName), Payload(), await RestoreEventAsync(node));

        Rules(node).Should().BeEquivalentTo(before, "no rule is dropped and nothing a rule says changes");
        Scalar<string>(node, "SELECT status FROM tbl_folder WHERE path = '/Created-after-the-snapshot'").Should().Be("D",
            "the folder is not in the restored content: the rule stays on a deleted row of its path");
    }

    [Theory]
    [InlineData("deny", false)]
    [InlineData("allow", false)]
    [InlineData("allow", true)]
    public async Task A_rule_on_a_folder_with_another_id_in_the_snapshot_follows_the_path(string effect, bool readOnly)
    {
        using var node = await SealedNode.CreateAsync(template);
        var service = Restorer(node);
        var inSnapshot = Guid.NewGuid();
        Folder(node, inSnapshot, "/Made-implicitly");
        var snapshot = await service.CreateAsync(filterSecrets: false, sign: false);
        // The same folder, made on this node by saving an article into it: its own id (every node gives such a folder its own).
        Execute(node, "DELETE FROM tbl_folder WHERE id = @inSnapshot", new { inSnapshot });
        var local = Guid.NewGuid();
        Folder(node, local, "/Made-implicitly");
        var userId = Scalar<long>(node, "SELECT id FROM tbl_user LIMIT 1");
        UserRule(node, userId, local, effect, readOnly);
        RoleRule(node, local, effect, readOnly);
        var before = Rules(node);

        await service.ApplyNetworkRestoreAsync(service.GetSnapshotPath(snapshot.FileName), Payload(), await RestoreEventAsync(node));

        Rules(node).Should().BeEquivalentTo(before);
        Scalar<long>(node, "SELECT COUNT(*) FROM tbl_folder_acl_entry WHERE folder_id = @inSnapshot", new { inSnapshot }).Should().Be(1);
        Scalar<long>(node, "SELECT COUNT(*) FROM tbl_role_folder_acl_entry WHERE folder_id = @inSnapshot", new { inSnapshot }).Should().Be(1);
    }

    [Fact]
    public async Task Two_rules_that_meet_on_one_folder_leave_the_stricter_one()
    {
        using var node = await SealedNode.CreateAsync(template);
        var service = Restorer(node);
        var inSnapshot = Guid.NewGuid();
        Folder(node, inSnapshot, "/Two");
        var snapshot = await service.CreateAsync(filterSecrets: false, sign: false);
        Execute(node, "DELETE FROM tbl_folder WHERE id = @inSnapshot", new { inSnapshot });
        var deleted = Guid.NewGuid();
        var live = Guid.NewGuid();
        Folder(node, deleted, "/Two", "D");
        Folder(node, live, "/Two");
        var userId = Scalar<long>(node, "SELECT id FROM tbl_user LIMIT 1");
        UserRule(node, userId, deleted, "allow", readOnly: true);
        UserRule(node, userId, live, "allow", readOnly: false);

        await service.ApplyNetworkRestoreAsync(service.GetSnapshotPath(snapshot.FileName), Payload(), await RestoreEventAsync(node));

        Rules(node).Should().ContainSingle(r => r.Path == "/Two").Which.ReadOnly.Should().Be(1, "read-only wins where two rules become one");
    }

    [Fact]
    public async Task After_a_rename_a_deny_protects_both_the_path_and_the_content_it_followed_and_an_allow_only_its_path()
    {
        using var node = await SealedNode.CreateAsync(template);
        var service = Restorer(node);
        var denied = Guid.NewGuid();
        var allowed = Guid.NewGuid();
        Folder(node, denied, "/HR");
        Folder(node, allowed, "/Drafts");
        var snapshot = await service.CreateAsync(filterSecrets: false, sign: false);
        Execute(node, "UPDATE tbl_folder SET path = '/Public', name = 'Public' WHERE id = @denied", new { denied });
        Execute(node, "UPDATE tbl_folder SET path = '/Shared', name = 'Shared' WHERE id = @allowed", new { allowed });
        var userId = Scalar<long>(node, "SELECT id FROM tbl_user LIMIT 1");
        UserRule(node, userId, denied, "deny");
        UserRule(node, userId, allowed, "allow");

        await service.ApplyNetworkRestoreAsync(service.GetSnapshotPath(snapshot.FileName), Payload(), await RestoreEventAsync(node));

        var rules = Rules(node);
        rules.Where(r => r.Effect == "deny").Select(r => r.Path).Should().BeEquivalentTo(["/Public", "/HR"],
            "the deny stays where it was said, and also goes with the content the restore moved back");
        rules.Where(r => r.Effect == "allow").Select(r => r.Path).Should().BeEquivalentTo(["/Shared"], "an allow never widens to another path");
    }

    // Read-only is a mark on an allow. A restore that moves the ruled folder back must not lose the mark, and must not give reading to anybody for it.
    [Theory]
    [InlineData("user", "none")]
    [InlineData("user", "same")]
    [InlineData("user", "role")]
    [InlineData("role", "none")]
    [InlineData("role", "same")]
    [InlineData("role", "own")]
    public async Task Read_only_on_a_renamed_folder_still_stops_writing_where_its_content_went_and_gives_no_reading(string subject, string broadAccess)
    {
        using var node = await SealedNode.CreateAsync(template);
        var service = Restorer(node);
        var department = Guid.NewGuid();
        var hr = Guid.NewGuid();
        Folder(node, department, "/Dept");
        Folder(node, hr, "/Dept/HR");
        var snapshot = await service.CreateAsync(filterSecrets: false, sign: false);
        Execute(node, "UPDATE tbl_folder SET path = '/Public', name = 'Public', parent_path = NULL WHERE id = @hr", new { hr });

        var person = await Access.UserAsync(node.Factory, "reader");
        var colleague = await Access.UserAsync(node.Factory, "colleague");
        if (subject == "user") UserRule(node, person, hr, "allow", readOnly: true);
        else RoleRule(node, hr, "allow", readOnly: true);
        // Who else lets the person into /Dept (and so into the folder once it is back under it).
        if (broadAccess == "role" || (broadAccess == "same" && subject == "role")) RoleRule(node, department, "allow");
        else if (broadAccess != "none") UserRule(node, person, department, "allow");

        await service.ApplyNetworkRestoreAsync(service.GetSnapshotPath(snapshot.FileName), Payload(), await RestoreEventAsync(node));

        var access = await Access.OfAsync(node.Factory, person);
        access.CanWrite("/Dept/HR/a").Should().BeFalse("the content was read-only before the restore");
        access.CanRead("/Dept/HR/a").Should().Be(broadAccess != "none", "a restore gives no reading that nothing gave");
        if (broadAccess != "none")
            access.CanWrite("/Dept/Other/a").Should().BeTrue("the mark covers the folder it was on, nothing else");
        if (broadAccess == "own")
            (await Access.OfAsync(node.Factory, colleague)).CanRead("/Dept/HR/a").Should().BeFalse("one person's own access is not the role's");
    }

    // ------------------------------------------------------------ failures (B11)

    private static byte[] LiveBytes(SealedNode node)
    {
        using var stream = new FileStream(Path.Combine(node.Dir, "beememorybank.db"), FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var memory = new MemoryStream();
        stream.CopyTo(memory);
        return memory.ToArray();
    }

    [Fact]
    public async Task A_failure_before_the_commit_leaves_the_live_database_alone_and_ends_while_the_caller_holds_a_connection()
    {
        using var node = await SealedNode.CreateAsync(template);
        var service = Restorer(node);
        var notAnArchive = Path.Combine(node.Dir, "not-an-archive.tar.gz");
        File.WriteAllText(notAnArchive, "this is not a snapshot");
        using var held = node.Factory.CreateConnection();
        held.Execute("UPDATE tbl_node_identity SET display_name = 'Written just before'");
        var before = LiveBytes(node);
        // Whatever would wait for the caller's own connection waits for ever here: the run below ends only when nothing does.
        service.LiveSwapDrainTimeout = TimeSpan.FromHours(1);

        var run = async () => await service.ApplyNetworkRestoreAsync(notAnArchive, Payload(), await RestoreEventAsync(node))
            .WaitAsync(TimeSpan.FromMinutes(2));

        (await run.Should().ThrowAsync<Exception>()).Which.Should().NotBeOfType<TimeoutException>(
            "there is nothing to undo, so nothing waits for the connection the caller holds");
        LiveBytes(node).Should().Equal(before, "the live database was not replaced");
        Scalar<string>(node, "SELECT display_name FROM tbl_node_identity").Should().Be("Written just before");
    }

    [Fact]
    public async Task A_failure_to_move_the_attachments_after_the_commit_is_a_warning_and_the_restore_stands()
    {
        using var node = await SealedNode.CreateAsync(template);
        var service = Restorer(node);
        var media = Path.Combine(node.Dir, "media");
        Directory.CreateDirectory(media);
        var attachment = Guid.NewGuid();
        File.WriteAllBytes(Path.Combine(media, attachment.ToString("D") + ".enc"), [1, 2, 3]);
        var snapshot = await service.CreateAsync(filterSecrets: false, sign: false);
        Directory.Delete(media, recursive: true);
        File.WriteAllText(media, "a file where the media folder belongs");
        Execute(node, "UPDATE tbl_node_identity SET display_name = 'Written after the snapshot'");
        Folder(node, Guid.NewGuid(), "/Only-local");

        var outcome = await service.ApplyNetworkRestoreAsync(service.GetSnapshotPath(snapshot.FileName), Payload(), await RestoreEventAsync(node));

        outcome.Warnings.Should().NotBeEmpty("the administrator hears that the attachments are not in place");
        Scalar<long>(node, "SELECT COUNT(*) FROM tbl_folder WHERE path = '/Only-local'").Should().Be(0, "the database was restored");
    }

    // ------------------------------------------------------------ the clock

    [Fact]
    public async Task What_is_written_after_a_restore_is_above_every_version_the_restore_brought()
    {
        using var node = await SealedNode.CreateAsync(template);
        Folder(node, Guid.NewGuid(), "/Far");
        Execute(node, "UPDATE tbl_folder SET lamport_ts = 5000 WHERE path = '/Far'");
        var clock = new LamportClock();
        var service = new SnapshotService(node.Dir, node.Factory, node.NodeRepo, clock,
            replayShieldRepo: new RestoreReplayShieldRepository(node.Factory), whitelistRepo: new WhitelistRepository(node.Factory),
            keys: new SessionSnapshotKeyOperations(node.Session));
        var snapshot = await service.CreateAsync(filterSecrets: false, sign: false);

        await service.ApplyNetworkRestoreAsync(service.GetSnapshotPath(snapshot.FileName), Payload(), await RestoreEventAsync(node));

        clock.Current.Should().BeGreaterThanOrEqualTo(5000);
        using var c = node.Factory.CreateConnection();
        LamportFloor.Read(c).Should().BeGreaterThanOrEqualTo(5000, "the event log need not carry it after a restart");
    }
}
