using System.Formats.Tar;
using System.IO.Compression;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using BeeMemoryBank.Core.Interfaces;
using BeeMemoryBank.Core.IO;
using BeeMemoryBank.Crypto;
using BeeMemoryBank.Storage.Sqlite;
using BeeMemoryBank.Sync.Metadata;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;

namespace BeeMemoryBank.Sync;

public class SnapshotJoinClient
{
    private const string ManifestFileName = "manifest.json";

    // Shared with SnapshotService.NetworkRestore — do not keep a local copy. A copy drifts, and a
    // table missing from it (e.g. tbl_comment, tbl_article_version) is silently absent on a node
    // that joined a network while a node seeded by a network-wide restore has it.
    private static readonly string[] ImportTables = SnapshotTables.Replicated;

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    private readonly HttpClient _http;
    private readonly DbConnectionFactory _connFactory;
    private readonly string _dataDir;
    private readonly ILogger<SnapshotJoinClient> _logger;
    private readonly TimeSpan _requestTimeout;
    private readonly ISyncProtocolPolicy? _protocolPolicy;

    /// <param name="requestTimeout">How long the challenge and the authentication may each take (<see cref="JoinHttp.RequestTimeout"/> by default).</param>
    public SnapshotJoinClient(
        HttpClient http,
        DbConnectionFactory connFactory,
        string dataDir,
        ILogger<SnapshotJoinClient> logger,
        TimeSpan? requestTimeout = null,
        ISyncProtocolPolicy? protocolPolicy = null)
    {
        _http = http;
        _connFactory = connFactory;
        _dataDir = dataDir;
        _logger = logger;
        _requestTimeout = requestTimeout ?? JoinHttp.RequestTimeout;
        _protocolPolicy = protocolPolicy;
    }

    /// <summary>
    /// Wall-clock ceiling for pulling down the join snapshot. Deliberately generous: this is a
    /// one-off transfer of the entire vault to a brand-new node, over whatever connection that
    /// node happens to have, and failing it strands the node half-provisioned. It exists only so
    /// a dead connection eventually gives up rather than hanging forever.
    /// </summary>
    private static readonly TimeSpan SnapshotDownloadTimeout = TimeSpan.FromMinutes(30);

    /// <param name="masterDek">The master DEK the join has just unwrapped. After activation the archive's database is sealed under it
    /// (docs/design/step-a-spec.md 11) and is opened with it before anything is imported; the caller clears it.</param>
    /// <param name="requireEncrypted">The host declared protocol 4 (it encrypts metadata): a plain archive from it is refused.</param>
    public async Task<(long CpSeq, long LamportTs)> DownloadAndImportAsync(
        string remoteUrl,
        Guid localNodeId,
        byte[] localPrivateKey,
        byte[] producerPublicKey,
        CancellationToken ct = default,
        byte[]? masterDek = null,
        bool requireEncrypted = false)
    {
        remoteUrl = remoteUrl.TrimEnd('/');

        _logger.LogInformation("Requesting auth challenge from {Remote}", remoteUrl);
        var challengeResp = await JoinHttp.BoundAsync(t => _http.PostAsync($"{remoteUrl}/api/sync/challenge", null, t), ct, _requestTimeout);
        challengeResp.EnsureSuccessStatusCode();
        var challenge = await challengeResp.Content.ReadFromJsonAsync<ChallengeResponseDto>(JsonOpts, ct)
            ?? throw new InvalidOperationException("Empty challenge response");

        var challengeBytes = Convert.FromBase64String(challenge.Challenge);
        // V2: the signature is bound to the audience node's id. /api/sync/authenticate verifies
        // against ITS OWN recorded identity and does not accept the unbound V1 tag at all,
        // so signing V1 here would simply 401 — see PeerAuthenticator's domain-tag comment.
        //
        // Unlike the steady-state sync path, the anchor here can only be the id the remote just
        // declared: this is first contact, so there is no whitelist row to pin against yet. That
        // is trust-on-first-use, and it is what the operator is already doing by typing this URL
        // and master password. It is still strictly better than an unbound payload —
        // the resulting signature is redeemable only at the node that issued the challenge.
        var domainTag = "BMB-CHALLENGE-V2\0"u8.ToArray();
        var challengePayload = domainTag
            .Concat(challenge.ServerNodeId.ToByteArray())
            .Concat(challengeBytes)
            .ToArray();
        var challengeSig = Ed25519Signer.Sign(localPrivateKey, challengePayload);

        var authResp = await JoinHttp.BoundAsync(t => _http.PostAsJsonAsync($"{remoteUrl}/api/sync/authenticate",
            new
            {
                NodeId = localNodeId,
                ChallengeB64 = challenge.Challenge,
                SignatureB64 = Convert.ToBase64String(challengeSig),
                ProtocolVersion = SyncProtocolVersion.Current,
                // A fresh joiner has applied no activation, so it declares 3; an activated host takes it because of this (spec 5.6).
                Capabilities = MetadataCapabilities.Advertised
            }, JsonOpts, t), ct, _requestTimeout);
        authResp.EnsureSuccessStatusCode();
        var authToken = (await authResp.Content.ReadFromJsonAsync<AuthTokenDto>(JsonOpts, ct))?.Token
            ?? throw new InvalidOperationException("Empty auth response");

        _logger.LogInformation("Downloading snapshot from {Remote}", remoteUrl);
        using var snapReq = new HttpRequestMessage(HttpMethod.Get, $"{remoteUrl}/api/sync/snapshot/for-join");
        snapReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", authToken);

        // HttpClient.Timeout — 100 s by default — covers the WHOLE SendAsync while the completion option
        // is ResponseContentRead: headers AND the entire body. A join snapshot is the whole vault (easily
        // ~100 MB), so on any link slower than roughly 1 MB/s the download would be killed mid-transfer,
        // AFTER the key exchange has already succeeded — leaving a half-provisioned node row on the server
        // and telling the user nothing useful ("net_http_request_timedout, 100").
        //
        // ResponseHeadersRead scopes it to the header phase; the token below then bounds the wait for the
        // headers AND the body copy by a limit that suits a large download rather than a request. The wait
        // for the headers is the host BUILDING the snapshot (it sends nothing before the archive and its
        // signature exist), which on a big vault takes minutes: a 30 s client timeout failed such joins
        // although nothing was wrong. A client of JoinHttp has no timeout of its own, for this reason.
        using var downloadCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        downloadCts.CancelAfter(SnapshotDownloadTimeout);
        ct = downloadCts.Token;

        var snapResp = await _http.SendAsync(snapReq, HttpCompletionOption.ResponseHeadersRead, ct);
        snapResp.EnsureSuccessStatusCode();

        var signatureB64 = snapResp.Headers.GetValues("X-BMB-Snapshot-Signature").FirstOrDefault()
            ?? throw new InvalidOperationException("Missing X-BMB-Snapshot-Signature header");
        var signature = Convert.FromBase64String(signatureB64);

        // In the data folder, owner-only from the first byte (SnapshotStaging): the archive is the vault as the host has it, database in
        // clear, and the OS temp folder is readable by other accounts of a shared machine and keeps what a kill leaves there.
        var tempTarGz = SnapshotStaging.NewArchive(_dataDir);
        try
        {
            await using (var fs = File.Create(tempTarGz))
                await snapResp.Content.CopyToAsync(fs, ct);

            return await ImportSnapshotFileAsync(tempTarGz, signature, producerPublicKey, ct, masterDek, requireEncrypted);
        }
        finally
        {
            if (!SnapshotStaging.TryCleanupFile(tempTarGz))
                throw new IOException("The join archive could not be removed from staging. The join requires repair and was not reported as successful.");
        }
    }

    public async Task<(long CpSeq, long LamportTs)> ImportSnapshotFileAsync(
        string tarGzPath, byte[] signature, byte[] producerPublicKey, CancellationToken ct = default,
        byte[]? masterDek = null, bool requireEncrypted = false)
    {
        var manifestBytes = await ExtractManifestFromTarGzAsync(tarGzPath, ct);

        var payload = await ComputeSignaturePayloadAsync(manifestBytes, tarGzPath, ct);

        // A join snapshot is made at the request: only the producer's current key (the helper's current-key check, plan WS-D D3).
        if (!BeeMemoryBank.Sync.NodeEventVerifier.SignatureVerifies(producerPublicKey, payload, signature))
            throw new InvalidOperationException("Snapshot signature verification failed");

        using var manifestDoc = JsonDocument.Parse(manifestBytes);
        var version = manifestDoc.RootElement.GetProperty("version").GetInt32();
        if (version < 3)
            throw new InvalidOperationException($"Snapshot manifest version {version} is too old; sync-export requires v3+");

        var snapMigrationVersion = manifestDoc.RootElement.TryGetProperty("migrationVersion", out var mv) ? mv.GetInt32() : -1;
        using (var mvcConn = (SqliteConnection)_connFactory.CreateConnection())
        using (var mvcCmd = mvcConn.CreateCommand())
        {
            mvcCmd.CommandText = "SELECT COALESCE(MAX(version), 0) FROM tbl_migration";
            var localMigrationVersion = Convert.ToInt32(mvcCmd.ExecuteScalar());
            if (snapMigrationVersion > localMigrationVersion)
                throw new InvalidOperationException(
                    $"Snapshot was produced with schema version {snapMigrationVersion}, but this node is on version {localMigrationVersion}. Upgrade this node first.");
        }

        var cpSeq = manifestDoc.RootElement.GetProperty("cpSequenceNum").GetInt64();
        var lamportTs = manifestDoc.RootElement.GetProperty("lamportTsAtCp").GetInt64();

        var tempDir = SnapshotStaging.NewDirectory(_dataDir);
        try
        {
            await ExtractTarGzAsync(tarGzPath, tempDir, ct);
            await VerifyManifestFileHashesAsync(tempDir);

            var extractedDb = Path.Combine(tempDir, "beememorybank.db");
            if (!File.Exists(extractedDb))
                throw new InvalidOperationException("Snapshot does not contain a database file");

            // An activated host sends the database sealed under the master DEK (docs/design/step-a-spec.md 11): opened here, and only then
            // imported. A plain archive from a host that seals its metadata is refused (fail closed).
            await JoinSnapshotCipher.OpenAsync(JoinSnapshotCipher.CipherOf(manifestDoc.RootElement), extractedDb, masterDek, requireEncrypted, ct);

            ImportTablesFromAttachedDb(extractedDb, manifestDoc.RootElement);
            MarkActivatedIfImported();

            var mediaSource = Path.Combine(tempDir, "media");
            var mediaTarget = Path.Combine(_dataDir, "media");
            Directory.CreateDirectory(mediaTarget);
            if (Directory.Exists(mediaSource))
            {
                foreach (var f in Directory.GetFiles(mediaSource, "*.enc"))
                    File.Copy(f, Path.Combine(mediaTarget, Path.GetFileName(f)), overwrite: true);
            }

            CleanupOrphanMediaFiles();

            return (cpSeq, lamportTs);
        }
        finally
        {
            if (!SnapshotStaging.TryCleanupDirectory(tempDir))
                throw new IOException("The clear join staging files could not be removed. The join requires repair and was not reported as successful.");
        }
    }

    private void ImportTablesFromAttachedDb(string extractedDbPath, JsonElement manifest)
    {
        using var conn = (SqliteConnection)_connFactory.CreateConnection();

        using (var fkOff = conn.CreateCommand())
        {
            fkOff.CommandText = "PRAGMA foreign_keys = OFF";
            fkOff.ExecuteNonQuery();
        }

        // ATTACH DATABASE doesn't accept bound parameters for the path, so we have to
        // interpolate. SQLite single-quote literals are escaped by doubling the quote;
        // mirror SnapshotService.RestoreForJoinAsync. extractedDbPath is under the data
        // folder, which is user-chosen and could contain a quote.
        var safeAttachPath = extractedDbPath.Replace("'", "''");
        using var attachCmd = conn.CreateCommand();
        attachCmd.CommandText = $"ATTACH DATABASE '{safeAttachPath}' AS snap";
        attachCmd.ExecuteNonQuery();

        using var tx = conn.BeginWriteTransaction();
        try
        {
            foreach (var table in ImportTables)
            {
                if (!SnapshotTableImport.SnapshotHasTable(conn, tx, table)) continue;
                try
                {
                    // By column name, not SELECT * — see SnapshotTableImport for why the positional
                    // form breaks (or, worse, silently scrambles) across schema versions.
                    SnapshotTableImport.CopyTable(conn, tx, table, orIgnore: true);
                }
                catch (Exception ex)
                {
                    throw new InvalidOperationException(
                        $"Failed to import table [{table}] from snapshot: {ex.Message}", ex);
                }
            }
            SnapshotTableImport.AdoptLegacyInlineCiphertext(conn, tx);
            FolderRepository.TakeInImportedAsync(conn, tx, SnapshotTableImport.SnapshotHasHistory(conn, tx)).GetAwaiter().GetResult();
            SnapshotTableImport.ImportJoinState(conn, tx, manifest);

            using (var fkCheckCmd = conn.CreateCommand())
            {
                fkCheckCmd.Transaction = tx;
                fkCheckCmd.CommandText = "PRAGMA foreign_key_check";
                using var reader = fkCheckCmd.ExecuteReader();
                if (reader.Read())
                {
                    var violations = new List<string>();
                    do
                    {
                        violations.Add($"{reader.GetString(0)} rowid={reader.GetValue(1)} refs {reader.GetString(2)}");
                    } while (reader.Read() && violations.Count < 10);
                    throw new InvalidOperationException(
                        $"Foreign key violations after snapshot import: {string.Join(", ", violations)}");
                }
            }

            tx.Commit();
        }
        catch
        {
            tx.Rollback();
            throw;
        }
        finally
        {
            using (var detachCmd = conn.CreateCommand())
            {
                detachCmd.CommandText = "DETACH DATABASE snap";
                detachCmd.ExecuteNonQuery();
            }
            using var fkOn = conn.CreateCommand();
            fkOn.CommandText = "PRAGMA foreign_keys = ON";
            fkOn.ExecuteNonQuery();
        }
    }

    /// <summary>
    /// A snapshot import copies the activation row outside the event-applier path. Mark the
    /// injected host policy synchronously, so a joining mobile or CLI node cannot author clear
    /// content before its normal five-second database recheck observes that row.
    /// </summary>
    private void MarkActivatedIfImported()
    {
        if (_protocolPolicy is null) return;

        using var conn = _connFactory.CreateConnection();
        using var command = conn.CreateCommand();
        command.CommandText = "SELECT EXISTS (SELECT 1 FROM tbl_metadata_activation)";
        if (Convert.ToInt64(command.ExecuteScalar()) == 1)
            _protocolPolicy.MarkActivated();
    }

    private static async Task<byte[]> ExtractManifestFromTarGzAsync(string tarGzPath, CancellationToken ct = default)
    {
        await using var fs = File.OpenRead(tarGzPath);
        await using var gz = new GZipStream(fs, CompressionMode.Decompress);
        using var tar = new TarReader(gz);

        while (await tar.GetNextEntryAsync() is { } entry)
        {
            ct.ThrowIfCancellationRequested();
            if (entry.Name == ManifestFileName)
            {
                await using var stream = entry.DataStream!;
                using var ms = new MemoryStream();
                await stream.CopyToAsync(ms, ct);
                return ms.ToArray();
            }
        }

        throw new InvalidOperationException("Snapshot does not contain manifest.json");
    }

    private static async Task ExtractTarGzAsync(string archivePath, string destDir, CancellationToken ct = default)
    {
        // Cap at min(50 GB, max(20 x compressed, 50 MB)), the same rule as the server's extractor
        // (SnapshotService.ExtractTarGzAsync). Without the floor a small vault's snapshot - mostly
        // empty schema pages, about 30:1 compressed - trips the 20x ratio on its own, and a phone
        // could not join a new vault at all.
        const long absoluteCap = 50_000_000_000;
        const long floor = 50_000_000;
        var compressedSize = new FileInfo(archivePath).Length;
        var maxTotalSize = Math.Min(absoluteCap, Math.Max(compressedSize * 20, floor));
        const long maxFileCount = 1_000_000;
        long totalExtracted = 0;
        long fileCount = 0;

        await using var fs = File.OpenRead(archivePath);
        await using var gz = new GZipStream(fs, CompressionMode.Decompress);
        using var tar = new TarReader(gz);

        while (await tar.GetNextEntryAsync() is { } entry)
        {
            ct.ThrowIfCancellationRequested();
            if (entry.EntryType != TarEntryType.RegularFile) continue;

            fileCount++;
            if (fileCount > maxFileCount)
                throw new InvalidOperationException($"Tar archive exceeds maximum file count ({maxFileCount})");

            var destPath = Path.GetFullPath(Path.Combine(destDir, entry.Name));
            if (!destPath.StartsWith(Path.GetFullPath(destDir) + Path.DirectorySeparatorChar)
                && destPath != Path.GetFullPath(destDir))
                throw new InvalidOperationException($"Tar entry attempts path traversal: {entry.Name}");

            Directory.CreateDirectory(Path.GetDirectoryName(destPath)!);
            entry.ExtractToFile(destPath, overwrite: true);

            var fi = new FileInfo(destPath);
            totalExtracted += fi.Length;
            if (totalExtracted > maxTotalSize)
                throw new InvalidOperationException($"Tar archive exceeds maximum extracted size ({maxTotalSize / (1024 * 1024)}MB)");
        }
    }

    private static async Task VerifyManifestFileHashesAsync(string dir)
    {
        var manifestPath = Path.Combine(dir, ManifestFileName);
        if (!File.Exists(manifestPath))
            throw new InvalidOperationException("Snapshot manifest.json not found");

        var manifestText = await File.ReadAllTextAsync(dir + Path.DirectorySeparatorChar + ManifestFileName);
        var manifest = JsonDocument.Parse(manifestText);
        var files = manifest.RootElement.GetProperty("files");

        foreach (var prop in files.EnumerateObject())
        {
            var expectedHash = prop.Value.GetString()
                ?? throw new InvalidOperationException($"Invalid hash for {prop.Name}");
            var fullPath = Path.GetFullPath(Path.Combine(dir, prop.Name));
            if (!fullPath.StartsWith(Path.GetFullPath(dir) + Path.DirectorySeparatorChar))
                throw new InvalidOperationException($"Manifest entry attempts path traversal: {prop.Name}");
            if (!File.Exists(fullPath))
                throw new InvalidOperationException($"Snapshot file missing: {prop.Name}");
            var actualHash = await ComputeHashAsync(fullPath);
            if (!string.Equals(expectedHash, actualHash, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException($"SHA256 mismatch for {prop.Name}");
        }
    }

    private static async Task<string> ComputeHashAsync(string path)
    {
        await using var stream = File.OpenRead(path);
        var hash = await SHA256.HashDataAsync(stream);
        return Convert.ToHexStringLower(hash);
    }

    // Domain separation tag for sync-export sidecar signature.  Must stay byte-for-byte
    // identical to SnapshotService.DomainTagSidecar on the server side. If you change
    // either, change both, or sig verification fails.
    private static readonly byte[] DomainTagSidecar = "BMB-MANIFEST-FILE-V1\0"u8.ToArray();

    private static async Task<byte[]> ComputeSignaturePayloadAsync(byte[] manifestBytes, string tarGzPath, CancellationToken ct = default)
    {
        using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hasher.AppendData(DomainTagSidecar);
        hasher.AppendData(manifestBytes);
        await using var fs = File.OpenRead(tarGzPath);
        var buffer = new byte[81920];
        int read;
        while ((read = await fs.ReadAsync(buffer, ct)) > 0)
        {
            hasher.AppendData(buffer, 0, read);
        }
        return hasher.GetHashAndReset();
    }

    private void CleanupOrphanMediaFiles()
    {
        var registeredIds = new HashSet<Guid>();
        using (var conn = (SqliteConnection)_connFactory.CreateConnection())
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = "SELECT id FROM tbl_media";
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
                registeredIds.Add(reader.GetGuid(0));
        }

        var mediaDir = Path.Combine(_dataDir, "media");
        if (!Directory.Exists(mediaDir)) return;

        var orphansDeleted = 0;
        foreach (var f in Directory.GetFiles(mediaDir, "*.enc"))
        {
            var nameWithoutExt = Path.GetFileNameWithoutExtension(f);
            if (Guid.TryParse(nameWithoutExt, out var id) && !registeredIds.Contains(id))
            {
                File.Delete(f);
                orphansDeleted++;
            }
        }

        if (orphansDeleted > 0)
            _logger.LogInformation("Deleted {Count} orphan media files after import", orphansDeleted);
    }

    private sealed record ChallengeResponseDto(string Challenge, Guid ServerNodeId);
    private sealed record AuthTokenDto(string Token);
}
