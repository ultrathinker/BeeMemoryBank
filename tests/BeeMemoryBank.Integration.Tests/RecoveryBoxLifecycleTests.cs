using System.Net.Http.Json;
using BeeMemoryBank.Api.Services.Recovery;
using BeeMemoryBank.Core.Interfaces;
using BeeMemoryBank.Core.Models;
using BeeMemoryBank.Core.Services;
using BeeMemoryBank.Crypto;
using BeeMemoryBank.Storage.Sqlite;
using BeeMemoryBank.Sync;
using Dapper;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace BeeMemoryBank.Integration.Tests;

/// <summary>
/// Strong box, cleanup and their triggers (plan 6.3, 6.5, 6.6). The host is a PC with ~1.8 GiB free,
/// so strong boxes use the 512 MiB preset and the tests stay reasonably quick.
/// </summary>
[Collection(HeavyOperationCollection.Name)]
public class RecoveryBoxLifecycleTests : IAsyncLifetime
{
    private const string Password = "RecoveryPass1";
    private const long FreeBytes = 1_900L << 20;

    private RecoveryFactory _factory = new(RecoveryHostKind.Pc, FreeBytes);
    private HttpClient _client = null!;

    public async Task InitializeAsync()
    {
        await WaitForTheHeavyQueueAsync();
        _client = _factory.CreateClient();
        await _factory.InitializeNodeAsync(password: Password);
        // Unlocked directly, not through /login: the login trigger would start a build of its own
        // in the background and race the test's explicit ones.
        await _factory.Services.GetRequiredService<SessionService>().UnlockAsync(Password);
    }

    public Task DisposeAsync()
    {
        _client.Dispose();
        _factory.Dispose();
        return Task.CompletedTask;
    }

    // --- policy -----------------------------------------------------------------------------

    [Theory]
    [InlineData(RecoveryHostKind.Pc, 8L << 30, "s1024t4")]
    [InlineData(RecoveryHostKind.Pc, 1_900L << 20, "s512t6")]
    [InlineData(RecoveryHostKind.Pc, 1L << 30, null)]
    [InlineData(RecoveryHostKind.Hub, 4L << 30, "s1024t4")]
    [InlineData(RecoveryHostKind.Hub, 3L << 30, "s512t6")]
    [InlineData(RecoveryHostKind.Hub, 1L << 30, null)]
    [InlineData(RecoveryHostKind.Phone, 16L << 30, null)]
    public void Policy_PresetByHostAndMemory(RecoveryHostKind host, long available, string? expected)
    {
        StrongBoxPolicy.ChoosePreset(host, available).Should().Be(expected);
    }

    // --- strong box -------------------------------------------------------------------------

    [Fact]
    public async Task Login_WithABlindNodePaired_BuildsAStrongBoxThatOpensToTheCurrentKey()
    {
        await AddPeerAsync(BlindNodeId.NewId(), "Blind");

        await Triggers().OnSuperadminLogin(await AdminAsync(), Password);

        var box = (await OwnStrongBoxesAsync()).Should().ContainSingle().Subject;
        box.KdfPreset.Should().Be("s512t6");
        box.DekFingerprint.Should().Be(CurrentFingerprint());
        var opened = await HeavyDerivationQueue.RunAsync(() =>
            RecoveryBoxCrypto.Unwrap(Password, box.KdfPreset, box.Salt, box.Wrapped, box.Iv));
        opened.Should().Equal(CurrentDek());
    }

    [Fact]
    public async Task Login_WithoutBlindNode_BuildsNothing()
    {
        await AddPeerAsync(Guid.NewGuid(), "Laptop");

        await Triggers().OnSuperadminLogin(await AdminAsync(), Password);

        (await OwnStrongBoxesAsync()).Should().BeEmpty();
    }

    [Fact]
    public async Task Login_WhenAStrongBoxForTheCurrentKeyExists_DoesNotBuildAnother()
    {
        await AddPeerAsync(BlindNodeId.NewId(), "Blind");
        await Triggers().OnSuperadminLogin(await AdminAsync(), Password);

        await Triggers().OnSuperadminLogin(await AdminAsync(), Password);

        (await OwnStrongBoxesAsync(includeRetired: true)).Should().HaveCount(1);
    }

    [Fact]
    public async Task Phone_NeverBuildsAStrongBox()
    {
        _client.Dispose();
        _factory.Dispose();
        _factory = new RecoveryFactory(RecoveryHostKind.Phone, 16L << 30);
        _client = _factory.CreateClient();
        await _factory.InitializeNodeAsync(password: Password);
        await _factory.Services.GetRequiredService<SessionService>().UnlockAsync(Password);
        await AddPeerAsync(BlindNodeId.NewId(), "Blind");

        await Triggers().OnSuperadminLogin(await AdminAsync(), Password);

        (await OwnStrongBoxesAsync()).Should().BeEmpty();
    }

    [Fact]
    public async Task LoginEndpoint_StartsTheBuild()
    {
        await AddPeerAsync(BlindNodeId.NewId(), "Blind");

        (await _client.PostAsJsonAsync("/api/session/login", new { username = "admin", password = Password }))
            .EnsureSuccessStatusCode();

        (await WaitUntilAsync(async () => (await OwnStrongBoxesAsync()).Count == 1)).Should().BeTrue();
    }

    [Fact]
    public async Task PasswordChange_BuildsAStrongBoxUnderTheNewPassword()
    {
        await AddPeerAsync(BlindNodeId.NewId(), "Blind");
        const string newPassword = "ChangedPass2";

        (await _client.PostAsJsonAsync("/api/keys/change-password", new { oldPassword = Password, newPassword, passwordHint = "A test hint" }))
            .EnsureSuccessStatusCode();

        (await WaitUntilAsync(async () => (await OwnStrongBoxesAsync()).Count == 1)).Should().BeTrue();
        var box = (await OwnStrongBoxesAsync()).Single();
        var opened = await HeavyDerivationQueue.RunAsync(() =>
            RecoveryBoxCrypto.TryUnwrap(newPassword, box.KdfPreset, box.Salt, box.Wrapped, box.Iv));
        opened.Should().Equal(CurrentDek());
    }

    [Fact]
    public async Task RotationAccepted_PublishesDeviceBox_ChainLink_AndStrongBox_ForTheNewKey()
    {
        await AddPeerAsync(BlindNodeId.NewId(), "Blind");
        var oldFp = CurrentFingerprint();

        var propose = await _client.PostAsJsonAsync("/api/dek-rotation/propose", new { masterPassword = Password });
        propose.EnsureSuccessStatusCode();
        var commitEventId = (await propose.Content.ReadFromJsonAsync<System.Text.Json.JsonElement>())
            .GetProperty("commitEventId").GetGuid().ToString();
        (await _client.PostAsJsonAsync("/api/dek-rotation/accept", new { commitEventId, masterPassword = Password }))
            .EnsureSuccessStatusCode();
        (await WaitUntilAsync(() => Task.FromResult(CurrentFingerprint() != oldFp))).Should().BeTrue();
        var newFp = CurrentFingerprint();
        var me = await MyNodeIdAsync();

        (await WaitUntilAsync(async () => (await OwnStrongBoxesAsync()).Any(b => b.DekFingerprint == newFp)))
            .Should().BeTrue("a strong box for the new key is built right after accept");
        using var conn = Db().CreateConnection();
        (await conn.ExecuteScalarAsync<long>(
            @"SELECT COUNT(*) FROM tbl_recovery_box WHERE kind = 'device' AND status = 'A'
              AND author_node_id = @Me COLLATE NOCASE AND dek_fingerprint = @Fp", new { Me = me, Fp = newFp }))
            .Should().Be(1, "the initiator's rewrapped slot is published as its device box");
        var link = await conn.QuerySingleAsync<(string Old, byte[] Wrapped, byte[] Iv)>(
            @"SELECT old_fingerprint, wrapped, iv FROM tbl_dek_retired_link
              WHERE commit_id = @C COLLATE NOCASE AND author_node_id = @Me COLLATE NOCASE AND new_fingerprint = @New",
            new { C = commitEventId, Me = me, New = newFp });
        link.Old.Should().Be(oldFp);
        DekFingerprint.Of(MasterKeyManager.UnwrapMasterDek(link.Wrapped, link.Iv, CurrentDek())).Should().Be(oldFp);
    }

    // --- cleanup ----------------------------------------------------------------------------

    [Fact]
    public async Task Cleanup_RetiresDeviceBoxesWithTheSamePasswordAndKey_KeepsTheOthers_AndReportsThem()
    {
        var phone1 = await AddPeerAsync(Guid.NewGuid(), "Phone1");
        var phone2 = await AddPeerAsync(Guid.NewGuid(), "Phone2");
        var covering = await PlantOwnStrongBoxAsync();
        var samePassword = await PlantDeviceBoxAsync(phone1, Password);
        var otherPassword = await PlantDeviceBoxAsync(phone2, "OtherPass9");

        var retired = await Cleanup().RunAsync(await AdminSlotAsync(), Password);

        retired.Should().BeEquivalentTo([samePassword]);
        (await StatusOfAsync(samePassword)).Should().Be(("R", covering));
        (await StatusOfAsync(otherPassword)).Should().Be(("A", (string?)null));

        _client.DefaultRequestHeaders.Add("X-User-Id", (await AdminAsync()).Id.ToString());
        var status = await _client.GetFromJsonAsync<RecoveryStatus>("/api/recovery/status");
        status!.DevicesWithOtherPassword.Should().Equal("Phone2");
        status.StrongBoxes.Should().Be(1);
        status.DeviceBoxes.Should().Be(1);
        status.CurrentKeyHasStrongBox.Should().BeTrue();
    }

    [Fact]
    public async Task Cleanup_RemembersWhatItTried()
    {
        var phone = await AddPeerAsync(Guid.NewGuid(), "Phone");
        await PlantOwnStrongBoxAsync();
        var box = await PlantDeviceBoxAsync(phone, "OtherPass9");
        await Cleanup().RunAsync(await AdminSlotAsync(), Password);

        using var conn = Db().CreateConnection();
        (await conn.QuerySingleOrDefaultAsync<long?>(
            "SELECT opens FROM tbl_recovery_box_check WHERE box_id = @B COLLATE NOCASE AND slot_id = @S",
            new { B = box, S = await AdminSlotAsync() })).Should().Be(0, "the answer is remembered as 'does not open'");
    }

    [Fact]
    public async Task Cleanup_WithoutOwnStrongBoxForTheCurrentKey_RetiresNothing()
    {
        var phone = await AddPeerAsync(Guid.NewGuid(), "Phone");
        var box = await PlantDeviceBoxAsync(phone, Password);

        var retired = await Cleanup().RunAsync(await AdminSlotAsync(), Password);

        retired.Should().BeEmpty();
        (await StatusOfAsync(box)).Status.Should().Be("A");
    }

    [Fact]
    public async Task Cleanup_OnlyOnAPc()
    {
        _client.Dispose();
        _factory.Dispose();
        _factory = new RecoveryFactory(RecoveryHostKind.Hub, 8L << 30);
        _client = _factory.CreateClient();
        await _factory.InitializeNodeAsync(password: Password);
        await _factory.Services.GetRequiredService<SessionService>().UnlockAsync(Password);
        var phone = await AddPeerAsync(Guid.NewGuid(), "Phone");
        await PlantOwnStrongBoxAsync();
        var box = await PlantDeviceBoxAsync(phone, Password);

        (await Cleanup().RunAsync(await AdminSlotAsync(), Password)).Should().BeEmpty();
        (await StatusOfAsync(box)).Status.Should().Be("A");
    }

    // --- two superadmins on one machine -------------------------------------------------

    /// <summary>One strong box per node is made from one person's password: the other person keeps a box of their own.</summary>
    [Fact]
    public async Task Two_superadmins_on_one_pc_each_password_still_opens_the_copy()
    {
        const string BobPassword = "BobsPassword1";
        await AddPeerAsync(BlindNodeId.NewId(), "Blind");
        using (var scope = _factory.Services.CreateScope())
            await scope.ServiceProvider.GetRequiredService<UserService>()
                .CreateUserAsync("bob", "Bob", BobPassword, UserRoles.Superadmin, passwordHint: "his hint");

        await Triggers().OnSuperadminLogin(await AdminAsync(), Password);
        (await WaitUntilAsync(async () => (await OwnStrongBoxesAsync()).Count == 1)).Should().BeTrue();
        await Triggers().OnSuperadminLogin(await AdminAsync(), Password);
        await Triggers().OnSuperadminLogin(await BobAsync(), BobPassword);
        await Triggers().OnSuperadminLogin(await AdminAsync(), Password);
        await Triggers().OnSuperadminLogin(await BobAsync(), BobPassword);

        var dbPath = new SqliteConnectionStringBuilder(Db().DatabaseId).DataSource;
        (await ActiveBoxesThePasswordOpensAsync(Password)).Should().NotBeEmpty("the first person's password opens the copy");
        (await ActiveBoxesThePasswordOpensAsync(BobPassword)).Should().NotBeEmpty("and so does the second person's");

        async Task<User> BobAsync()
        {
            using var scope = _factory.Services.CreateScope();
            return (await scope.ServiceProvider.GetRequiredService<IUserRepository>().GetByUsernameAsync("bob"))!;
        }
    }

    private async Task<List<string>> ActiveBoxesThePasswordOpensAsync(string password)
    {
        using var conn = Db().CreateConnection();
        var boxes = (await conn.QueryAsync<(string Id, string Preset, byte[] Salt, byte[] Wrapped, byte[] Iv)>(
            "SELECT box_id, kdf_preset, salt, wrapped, iv FROM tbl_recovery_box WHERE status = 'A'")).ToList();
        var opened = new List<string>();
        foreach (var b in boxes)
            if (await HeavyDerivationQueue.RunAsync(() => RecoveryBoxCrypto.TryUnwrap(password, b.Preset, b.Salt, b.Wrapped, b.Iv)) is not null)
                opened.Add(b.Id);
        return opened;
    }

    // --- the old password after a change ------------------------------------------------

    [Fact]
    public async Task AfterPasswordChangeAndCleanup_TheOldPasswordOpensNothingInACopyOfTheDatabase()
    {
        // The recovery tables and the event log are what a blind node stores and backs up; this node
        // writes the same rows and events a blind node applies. A copy of either kind is the attacker's:
        // the database files as they lie on disk, and a VACUUM INTO copy as a backup holds it.
        await AddPeerAsync(BlindNodeId.NewId(), "Blind");
        await Triggers().OnSuperadminLogin(await AdminAsync(), Password);
        var oldBox = (await OwnStrongBoxesAsync()).Should().ContainSingle().Subject;

        const string newPassword = "ChangedPass2";
        (await _client.PostAsJsonAsync("/api/keys/change-password", new { oldPassword = Password, newPassword, passwordHint = "A test hint" }))
            .EnsureSuccessStatusCode();
        (await WaitUntilAsync(async () => (await OwnStrongBoxesAsync()).Any(b => b.BoxId != oldBox.BoxId)))
            .Should().BeTrue("the change builds a strong box under the new password");
        // The next superadmin login runs the cleanup; then the scrub the sync scheduler runs every cycle.
        await Triggers().OnSuperadminLogin(await AdminAsync(), newPassword);
        await StoredEventRepair.RetryPendingScrubAsync(
            _factory.Services.GetRequiredService<IServiceScopeFactory>(), NullLogger.Instance);

        var dbPath = new SqliteConnectionStringBuilder(Db().DatabaseId).DataSource;
        var dir = Directory.CreateTempSubdirectory("bmb-f7-").FullName;
        try
        {
            var fileCopy = Path.Combine(dir, "files.db");
            CopyShared(dbPath, fileCopy);
            if (File.Exists(dbPath + "-wal")) CopyShared(dbPath + "-wal", fileCopy + "-wal");
            var backupCopy = Path.Combine(dir, "backup.db");
            using (var conn = Db().CreateConnection())
                await conn.ExecuteAsync("VACUUM INTO @P", new { P = backupCopy });

            foreach (var copy in new[] { fileCopy, backupCopy })
                (await BoxesThePasswordOpensAsync(copy, Password)).Should().BeEmpty(
                    $"no row or logged event in {Path.GetFileName(copy)} may open to the old password");

            // The bytes themselves, raw or as the base64 an event carries, are nowhere in the files.
            var raw = File.ReadAllBytes(fileCopy)
                .Concat(File.Exists(fileCopy + "-wal") ? File.ReadAllBytes(fileCopy + "-wal") : []).ToArray();
            raw.AsSpan().IndexOf(oldBox.Wrapped).Should().Be(-1, "the old box's wrapped key is gone from the file");
            raw.AsSpan().IndexOf(System.Text.Encoding.UTF8.GetBytes(Convert.ToBase64String(oldBox.Wrapped)))
                .Should().Be(-1, "and so is its event's copy of it");

            // The new password still recovers the vault from the same copy.
            (await BoxesThePasswordOpensAsync(backupCopy, newPassword)).Should().NotBeEmpty();
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(dir, recursive: true);
        }
    }

    /// <summary>The attacker: every box row, whatever its status, and every logged box event, tried with the password.</summary>
    private static async Task<List<string>> BoxesThePasswordOpensAsync(string dbPath, string password)
    {
        var candidates = new List<(string Id, string Kind, string Preset, byte[] Salt, byte[] Wrapped, byte[] Iv)>();
        using (var conn = new SqliteConnection($"Data Source={dbPath};Mode=ReadOnly;Pooling=False"))
        {
            await conn.OpenAsync();
            candidates.AddRange((await conn.QueryAsync<(string, string, string, byte[], byte[], byte[])>(
                "SELECT box_id, kind, kdf_preset, salt, wrapped, iv FROM tbl_recovery_box")));
            foreach (var payload in await conn.QueryAsync<string>(
                "SELECT payload FROM tbl_event WHERE event_type = 'recovery_box_set'"))
            {
                var p = System.Text.Json.JsonSerializer.Deserialize<BeeMemoryBank.Sync.RecoveryBoxSetPayload>(payload)!;
                candidates.Add(("event:" + p.BoxId, p.Kind, p.KdfPreset,
                    Convert.FromBase64String(p.Salt), Convert.FromBase64String(p.Wrapped), Convert.FromBase64String(p.Iv)));
            }
        }

        var opened = new List<string>();
        foreach (var c in candidates.Where(c => RecoveryBoxKdf.IsWellFormed(c.Kind, c.Salt, c.Wrapped, c.Iv)))
        {
            var dek = await HeavyDerivationQueue.RunAsync(() =>
                RecoveryBoxCrypto.TryUnwrap(password, c.Preset, c.Salt, c.Wrapped, c.Iv));
            if (dek != null) opened.Add(c.Id);
        }
        return opened;
    }

    /// <summary>Copies a file the node holds open (SQLite shares it for reading and writing).</summary>
    private static void CopyShared(string from, string to)
    {
        using var src = new FileStream(from, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var dst = File.Create(to);
        src.CopyTo(dst);
    }

    // --- helpers ----------------------------------------------------------------------------

    private RecoveryTriggers Triggers() => _factory.Services.GetRequiredService<RecoveryTriggers>();
    private RecoveryCleanupService Cleanup() => _factory.Services.GetRequiredService<RecoveryCleanupService>();
    private DbConnectionFactory Db() => _factory.Services.GetRequiredService<DbConnectionFactory>();
    private byte[] CurrentDek() => _factory.Services.GetRequiredService<SessionService>().GetMasterDek();
    private string CurrentFingerprint() => DekFingerprint.Of(CurrentDek());

    private async Task<User> AdminAsync()
    {
        using var scope = _factory.Services.CreateScope();
        return (await scope.ServiceProvider.GetRequiredService<IUserRepository>().GetByUsernameAsync("admin"))!;
    }

    private async Task<int> AdminSlotAsync() => (await AdminAsync()).KeySlotId!.Value;

    private async Task<Guid> AddPeerAsync(Guid nodeId, string name)
    {
        using var scope = _factory.Services.CreateScope();
        await scope.ServiceProvider.GetRequiredService<IWhitelistRepository>().CreateAsync(new WhitelistEntry
        {
            NodeId = nodeId, DisplayName = name, Ed25519PublicKey = Ed25519Signer.GenerateKeyPair().publicKey,
            Status = "A", CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow
        });
        return nodeId;
    }

    private async Task<string> MyNodeIdAsync()
    {
        using var scope = _factory.Services.CreateScope();
        return (await scope.ServiceProvider.GetRequiredService<INodeIdentityRepository>().GetAsync())!.NodeId.ToString();
    }

    /// <summary>
    /// The cleanup opens the covering box with the password before it retires anything, so the box is a real one; the light preset keeps
    /// the test cheap (the preset of a strong box is heavy, and nothing here reads it as more than a way to derive).
    /// </summary>
    private async Task<string> PlantOwnStrongBoxAsync(string password = Password)
    {
        var seal = RecoveryBoxCrypto.Wrap(CurrentDek(), password, RecoveryBoxKdf.Device64);
        return await PlantBoxAsync(Guid.Parse(await MyNodeIdAsync()), "strong", seal.KdfPreset, CurrentFingerprint(), seal.Salt, seal.Wrapped, seal.Iv);
    }

    private async Task<string> PlantDeviceBoxAsync(Guid author, string password)
    {
        var seal = RecoveryBoxCrypto.Wrap(CurrentDek(), password, RecoveryBoxKdf.Device64);
        return await PlantBoxAsync(author, "device", seal.KdfPreset, CurrentFingerprint(), seal.Salt, seal.Wrapped, seal.Iv);
    }

    private async Task<string> PlantBoxAsync(Guid author, string kind, string preset, string fp, byte[] salt, byte[] wrapped, byte[] iv)
    {
        var id = Guid.NewGuid().ToString();
        using var conn = Db().CreateConnection();
        await conn.ExecuteAsync(
            @"INSERT INTO tbl_recovery_box (box_id, kind, author_node_id, dek_fingerprint, epoch_hint, kdf_preset, salt, wrapped, iv,
                created_at, status, lamport_ts, source_node_id)
              VALUES (@Id, @Kind, @Author, @Fp, 1, @Preset, @Salt, @Wrapped, @Iv, @Now, 'A', 1, @Author)",
            new { Id = id, Kind = kind, Author = author, Fp = fp, Preset = preset, Salt = salt, Wrapped = wrapped, Iv = iv, Now = DateTime.UtcNow.ToString("O") });
        return id;
    }

    private async Task<(string Status, string? RetiredBy)> StatusOfAsync(string boxId)
    {
        using var conn = Db().CreateConnection();
        return await conn.QuerySingleAsync<(string, string?)>(
            "SELECT status, retired_by_box_id FROM tbl_recovery_box WHERE box_id = @B COLLATE NOCASE", new { B = boxId });
    }

    private async Task<List<RecoveryBoxRow>> OwnStrongBoxesAsync(bool includeRetired = false)
    {
        var me = await MyNodeIdAsync();
        using var scope = _factory.Services.CreateScope();
        var queries = scope.ServiceProvider.GetRequiredService<RecoveryBoxQueries>();
        if (!includeRetired)
            return (await queries.ActiveBoxesAsync())
                .Where(b => b.Kind == "strong" && string.Equals(b.AuthorNodeId, me, StringComparison.OrdinalIgnoreCase)).ToList();
        using var conn = Db().CreateConnection();
        return (await conn.QueryAsync<RecoveryBoxRow>(
            @"SELECT box_id AS BoxId, kind AS Kind, author_node_id AS AuthorNodeId, dek_fingerprint AS DekFingerprint,
                     epoch_hint AS EpochHint, kdf_preset AS KdfPreset, salt AS Salt, wrapped AS Wrapped, iv AS Iv,
                     created_at AS CreatedAt, status AS Status, retired_by_box_id AS RetiredByBoxId,
                     lamport_ts AS LamportTs, source_node_id AS SourceNodeId
              FROM tbl_recovery_box WHERE kind = 'strong'")).ToList();
    }

    /// <summary>
    /// The heavy-derivation queue is one per process, and a strong box build that finds it full is dropped on purpose (the next login builds
    /// it again). A test that triggers one build and waits for it would wait for nothing. Test classes that run beside this one can leave the
    /// queue full or long, so each test starts only when the queue takes work and everything queued ahead of the marker has run.
    /// </summary>
    private static async Task WaitForTheHeavyQueueAsync()
    {
        var deadline = DateTime.UtcNow.AddMinutes(3);
        while (true)
        {
            try
            {
                await HeavyDerivationQueue.RunAsync(() => 0).WaitAsync(TimeSpan.FromMinutes(3));
                return;
            }
            catch (KdfBusyException) when (DateTime.UtcNow < deadline)
            {
                await Task.Delay(250);
            }
        }
    }

    private static async Task<bool> WaitUntilAsync(Func<Task<bool>> condition, int seconds = 120)
    {
        var deadline = DateTime.UtcNow.AddSeconds(seconds);
        while (DateTime.UtcNow < deadline)
        {
            if (await condition()) return true;
            await Task.Delay(250);
        }
        return false;
    }

    private sealed class SuperadminStanding : IOwnStandingProvider
    {
        public Task<bool> IsSuperadminAsync(CancellationToken ct = default) => Task.FromResult(true);
    }

    private sealed class FakeHost(RecoveryHostKind kind, long available) : IRecoveryHost
    {
        public RecoveryHostKind Kind => kind;
        public long AvailableMemoryBytes() => available;
    }

    private sealed class RecoveryFactory(RecoveryHostKind kind, long available) : BmbWebApplicationFactory
    {
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            base.ConfigureWebHost(builder);
            builder.ConfigureTestServices(s =>
            {
                s.AddSingleton<IRecoveryHost>(new FakeHost(kind, available));
                s.AddSingleton<IOwnStandingProvider>(new SuperadminStanding());
            });
        }
    }
}
