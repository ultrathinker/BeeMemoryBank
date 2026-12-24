using BeeMemoryBank.Core.Services;
using System.Formats.Tar;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using BeeMemoryBank.Api.Models;
using BeeMemoryBank.Core.Exceptions;
using BeeMemoryBank.Core.Interfaces;
using BeeMemoryBank.Core.IO;
using BeeMemoryBank.Core.Models;
using BeeMemoryBank.Crypto;
using BeeMemoryBank.Storage.Sqlite;
using BeeMemoryBank.Sync;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;

namespace BeeMemoryBank.Api.Services;

/// <summary>What a network restore that happened has to say: empty, or what could not be finished after the content was replaced.</summary>
public sealed record NetworkRestoreOutcome(IReadOnlyList<string> Warnings);

public partial class SnapshotService
{
    /// <param name="masterDek">The master DEK the join has just unwrapped: after activation the archive's database is sealed under it
    /// (docs/design/step-a-spec.md 11). The caller clears it.</param>
    /// <param name="requireEncrypted">The host declared protocol 4: a plain archive from it is refused (fail closed).</param>
    public async Task<(long CpSeq, long LamportTs)> RestoreForJoinAsync(
        string tarGzPath,
        byte[] signature,
        byte[] producerPublicKey,
        byte[]? masterDek = null,
        bool requireEncrypted = false)
    {
        var manifestBytes = await ExtractManifestFromTarGzAsync(tarGzPath);

        var payload = await ComputeSignaturePayloadAsync(manifestBytes, tarGzPath);

        // A join snapshot is made at the request: only the producer's current key (the helper's current-key check, plan WS-D D3).
        if (!BeeMemoryBank.Sync.NodeEventVerifier.SignatureVerifies(producerPublicKey, payload, signature))
            throw new InvalidOperationException("Snapshot signature verification failed");

        var manifest = JsonDocument.Parse(manifestBytes);
        var version = manifest.RootElement.GetProperty("version").GetInt32();
        if (version < 3)
            throw new InvalidOperationException($"Snapshot manifest version {version} is too old; sync-export requires version 3+.");

        var snapMigrationVersion = manifest.RootElement.TryGetProperty("migrationVersion", out var mv) ? mv.GetInt32() : -1;
        using (var mvcConn = _connFactory.CreateConnection())
        using (var mvcCmd = mvcConn.CreateCommand())
        {
            mvcCmd.CommandText = "SELECT COALESCE(MAX(version), 0) FROM tbl_migration";
            var localMigrationVersion = Convert.ToInt32(mvcCmd.ExecuteScalar());
            if (snapMigrationVersion > localMigrationVersion)
                throw new InvalidOperationException(
                    $"Snapshot was produced with schema version {snapMigrationVersion}, but this node is on version {localMigrationVersion}. Upgrade this node first.");
        }

        var cpSeq = manifest.RootElement.GetProperty("cpSequenceNum").GetInt64();
        var lamportTs = manifest.RootElement.GetProperty("lamportTsAtCp").GetInt64();

        // In the data folder and owner-only, not the OS temp folder: the extracted database is the vault in clear.
        var tempDir = SnapshotStaging.NewDirectory(_dataPath);
        try
        {
            // A join is the one import that lands in a node that is not encrypted yet (it is encrypted when the join ends, FreshNodeSealing); the
            // joining entry points have already refused a host that does not seal its metadata, whose archive would be a plain database.
            if (_connFactory.IsSealed) await RequireNoPlainDatabaseAsync(tarGzPath);
            await ExtractTarGzAsync(tarGzPath, tempDir, new FileInfo(tarGzPath).Length);
            await VerifyManifestAsync(tempDir);

            var extractedDb = Path.Combine(tempDir, DbFileName);
            if (!File.Exists(extractedDb))
                throw new InvalidOperationException("Snapshot does not contain a database file");

            // A join archive of an activated host is a BMBCH1 container under the DEK the joiner holds; anything else is the plain (or, for a
            // restore of a backup, the BMBDB2) file of today. A plain archive from a host that seals its metadata is refused.
            var joinCipher = BeeMemoryBank.Sync.JoinSnapshotCipher.CipherOf(manifest.RootElement);
            if (joinCipher is not null && _connFactory.IsSealed)
                throw new InvalidOperationException(
                    "A join archive is opened by a new node; this node's database is encrypted and takes no join archive. Nothing was changed.");
            if (joinCipher is null) await DecryptDbIfNeededAsync(extractedDb);
            // An encrypted node only gets here with a BMBDB container its own key (or an envelope) opened, now a sealed staging copy: there is no
            // plain archive to judge, and the plain-database check below reads with a plain connection.
            if (!_connFactory.IsSealed)
                await BeeMemoryBank.Sync.JoinSnapshotCipher.OpenAsync(joinCipher, extractedDb, masterDek, requireEncrypted);

            // Shared with SnapshotJoinClient — see SnapshotTables for why one list rather than the
            // three that had already drifted apart.
            var importTables = SnapshotTables.Replicated;

            using (var conn = (SqliteConnection)_connFactory.CreateConnection())
            {
                using (var fkOff = conn.CreateCommand())
                {
                    fkOff.CommandText = "PRAGMA foreign_keys = OFF";
                    fkOff.ExecuteNonQuery();
                }

                // SQLite ATTACH DATABASE doesn't support parameter binding for the path argument,
                // so we manually escape single quotes (SQL string literal escape: '' inside '...').
                // The path itself is constructed from Path.GetTempPath() + a constant filename, but
                // Path.GetTempPath() reflects $TMPDIR / TEMP env vars and theoretically could contain
                // a single quote on user-controlled installs.
                using var attachCmd = conn.CreateCommand();
                attachCmd.CommandText = _connFactory.AttachStatement(extractedDb, "snap");
                attachCmd.ExecuteNonQuery();

                using var tx = conn.BeginWriteTransaction();
                try
                {
                    foreach (var table in importTables)
                    {
                        if (!SnapshotTableImport.SnapshotHasTable(conn, tx, table)) continue;
                        try
                        {
                            if (table == "tbl_accounts_home")
                            {
                                MergeAccountsHomeNewest(conn, tx);
                                continue;
                            }
                            // By column name, not SELECT * — see SnapshotTableImport for why a
                            // snapshot from another schema version makes the positional form
                            // either fail or silently scramble encryption fields.
                            SnapshotTableImport.CopyTable(conn, tx, table, orIgnore: true);
                        }
                        catch (Exception ex)
                        {
                            throw new InvalidOperationException(
                                $"Failed to import table [{table}] from snapshot: {ex.Message}", ex);
                        }
                    }
                    SnapshotTableImport.AdoptLegacyInlineCiphertext(conn, tx);
                    SnapshotTableImport.ImportJoinState(conn, tx, manifest.RootElement);
                    await FolderRepository.TakeInImportedAsync(conn, tx, SnapshotTableImport.SnapshotHasHistory(conn, tx));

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

            MarkActivatedIfImported();

            var mediaDir = Path.Combine(_dataPath, "media");
            Directory.CreateDirectory(mediaDir);
            var extractedMedia = Path.Combine(tempDir, "media");
            if (Directory.Exists(extractedMedia))
            {
                foreach (var f in Directory.GetFiles(extractedMedia, "*.enc"))
                    File.Copy(f, Path.Combine(mediaDir, Path.GetFileName(f)), overwrite: true);
            }

            CleanupOrphanMediaFiles();

            return (cpSeq, lamportTs);
        }
        finally
        {
            await CleanupStagingOrFailAsync(tempDir);
        }
    }

    /// <summary>
    /// The activation table is replicated in a join snapshot, but importing its row does not run
    /// the event applier. Flip the in-memory policy before the join can return, so no content is
    /// authored as protocol 3 during the policy's periodic database recheck interval.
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

    /// <summary>
    /// Replaces the replicated content of this node with the snapshot's. It throws only while nothing has been replaced; once the transaction has
    /// committed the restore is done (the state row says so in the same transaction), and what fails afterwards is returned as a warning.
    /// </summary>
    public async Task<NetworkRestoreOutcome> ApplyNetworkRestoreAsync(
        string snapshotFilePath,
        BeeMemoryBank.Sync.RestoreNetworkEventPayload restorePayload,
        BeeMemoryBank.Core.Models.SyncEvent restoreEvent,
        // The writes and the sync loop to hold off while the content is replaced (ExclusiveVault); null holds off what every host has.
        ExclusiveVaultOptions? exclusion = null,
        // Run once the node is held and before anything is changed: what the caller records as "the replacement has begun".
        Func<Task>? onceHeld = null)
    {
        // Before the archive is looked at: a node whose database is not encrypted takes no restore (BMB-306).
        RequireEncryptedNodeForRestore();

        if (_replayShieldRepo == null)
            throw new InvalidOperationException("Replay shield repository is required for network restore");

        if (!File.Exists(snapshotFilePath))
            throw new FileNotFoundException($"Snapshot file not found: {snapshotFilePath}");

        var warnings = new List<string>();
        var committed = false;
        long newest = 0;
        Action? takeBackTheMark = null;

        // Writes, sync and event writes held off and any in-flight compaction waited for, in the one order of ExclusiveVault.
        // Compaction uses WaitAsync(0) and skips while the heavy-operation lock is held.
        using var vault = await ExclusiveVault.EnterAsync(exclusion ?? new ExclusiveVaultOptions());
        if (onceHeld is not null) await onceHeld();
        try
        {
        try
        {
            var snapSize = new FileInfo(snapshotFilePath).Length;
            var drive = new DriveInfo(Path.GetPathRoot(Path.GetFullPath(SnapshotStaging.DirIn(_dataPath)))!);

            // Need space to extract payload.sqlite + media, plus some buffer
            var requiredBytes = snapSize * 2;

            // Typed for the same reason as the create-path check: RestoreInitiatorService turns a
            // disk-space refusal into a NeedsAdminDecision step and everything else into a plain
            // Failed, and it must not decide that by reading this string.
            if (drive.AvailableFreeSpace < requiredBytes)
                throw new InsufficientDiskSpaceException($"Insufficient disk space for restore: need ~{requiredBytes / (1024 * 1024)}MB");
        }
        catch (ArgumentException) { /* DriveInfo can fail on unusual paths */ }
        catch (DriveNotFoundException) { }

        // No copy of the live database is taken here: the content is replaced in one transaction, which either commits whole or leaves the live database
        // as it was, and the caller has taken a full snapshot before this (the way back).
        var tempDir = SnapshotStaging.NewDirectory(_dataPath);

        try
        {
            await RequireNoPlainDatabaseAsync(snapshotFilePath);
            await ExtractTarGzAsync(snapshotFilePath, tempDir, new FileInfo(snapshotFilePath).Length);

            var extractedDb = Path.Combine(tempDir, DbFileName);
            if (!File.Exists(extractedDb))
                throw new InvalidOperationException("Snapshot does not contain a database file");

            await DecryptDbIfNeededAsync(extractedDb);

            // Stage media files into media.staging/ adjacent to the real media dir.
            // Only after the DB transaction commits do we atomically swap.
            var mediaDir = Path.Combine(_dataPath, "media");
            var mediaStagingDir = Path.Combine(_dataPath, "media.staging");
            if (Directory.Exists(mediaStagingDir))
            {
                try { Directory.Delete(mediaStagingDir, true); } catch { /* ignore stale staging */ }
            }
            Directory.CreateDirectory(mediaStagingDir);
            var extractedMediaEarly = Path.Combine(tempDir, "media");
            if (!Directory.Exists(extractedMediaEarly))
            {
                var alt = Path.Combine(tempDir, "originator", "media");
                if (Directory.Exists(alt)) extractedMediaEarly = alt;
            }
            if (Directory.Exists(extractedMediaEarly))
            {
                foreach (var f in Directory.GetFiles(extractedMediaEarly, "*.enc"))
                    File.Copy(f, Path.Combine(mediaStagingDir, Path.GetFileName(f)), overwrite: true);
            }

            // Shared with SnapshotJoinClient — see SnapshotTables for why one list rather than the
            // three that had already drifted apart.
            var importTables = SnapshotTables.Replicated;

            using (var conn = (SqliteConnection)_connFactory.CreateConnection())
            {
                using (var fkOff = conn.CreateCommand())
                {
                    fkOff.CommandText = "PRAGMA foreign_keys = OFF";
                    fkOff.ExecuteNonQuery();
                }

                // SQLite ATTACH DATABASE doesn't support parameter binding for the path argument,
                // so we manually escape single quotes (SQL string literal escape: '' inside '...').
                // The path itself is constructed from Path.GetTempPath() + a constant filename, but
                // Path.GetTempPath() reflects $TMPDIR / TEMP env vars and theoretically could contain
                // a single quote on user-controlled installs.
                using var attachCmd = conn.CreateCommand();
                attachCmd.CommandText = _connFactory.AttachStatement(extractedDb, "snap");
                attachCmd.ExecuteNonQuery();

                using var tx = conn.BeginWriteTransaction();
                try
                {
                    // Read with the folder paths of the content that is about to be replaced: the rules are this node's own.
                    var folderRules = SnapshotFolderRules.Read(conn, tx);

                    foreach (var table in importTables)
                    {
                        if (!SnapshotTableImport.SnapshotHasTable(conn, tx, table))
                        {
                            // A snapshot of a release that did not have the table restores it empty: what stands in it describes
                            // the replaced content. What only grows or is merged stays.
                            if (!SnapshotTables.Monotonic.Contains(table) && table != "tbl_accounts_home")
                            {
                                using var clearCmd = conn.CreateCommand();
                                clearCmd.Transaction = tx;
                                clearCmd.CommandText = $"DELETE FROM [{table}]";
                                clearCmd.ExecuteNonQuery();
                            }
                            continue;
                        }

                        // A table that only grows is merged, never replaced (SnapshotTables.Monotonic): an older snapshot does not undo a
                        // retired link written since.
                        if (SnapshotTables.Monotonic.Contains(table))
                        {
                            SnapshotTableImport.CopyTable(conn, tx, table, orIgnore: true);
                            continue;
                        }

                        // accounts_home is a monotonic-by-version singleton: merge by newest (lamport_ts, source_node_id)
                        // so a restore never rolls back to an older (or empty) accounts node designation.
                        if (table == "tbl_accounts_home")
                        {
                            MergeAccountsHomeNewest(conn, tx);
                            continue;
                        }

                        using var delCmd = conn.CreateCommand();
                        delCmd.Transaction = tx;
                        delCmd.CommandText = $"DELETE FROM [{table}]";
                        delCmd.ExecuteNonQuery();

                        // By column name, not SELECT * — a restore point taken under an older schema
                        // (a pre-016 snapshot still has the inline ciphertext column) must not map
                        // positionally into today's tables. See SnapshotTableImport.
                        SnapshotTableImport.CopyTable(conn, tx, table, orIgnore: false);
                    }
                    SnapshotTableImport.AdoptLegacyInlineCiphertext(conn, tx);
                    await FolderRepository.TakeInImportedAsync(conn, tx, SnapshotTableImport.SnapshotHasHistory(conn, tx));
                    SnapshotFolderRules.Reattach(conn, tx, folderRules);

                    // Node-local tables that reference an imported one are NOT in importTables:
                    // they belong to this node and must survive the restore. But the import above
                    // wholesale replaced tbl_article, so any of their rows pointing at an article
                    // that the snapshot does not contain is now dangling — and the
                    // PRAGMA foreign_key_check below reports violations even with foreign_keys=OFF,
                    // which would roll the whole restore back on that node. Rolling back to a point
                    // before some articles existed is precisely what a network restore is for, so
                    // this is the common case, not an edge case.
                    foreach (var orphanTable in new[] { "tbl_favorite" })
                    {
                        using var orphanCmd = conn.CreateCommand();
                        orphanCmd.Transaction = tx;
                        orphanCmd.CommandText =
                            $"DELETE FROM [{orphanTable}] WHERE article_id NOT IN (SELECT id FROM tbl_article)";
                        // Older DBs predate these tables; a restore must not fail because one is absent.
                        try { orphanCmd.ExecuteNonQuery(); } catch (SqliteException) { }
                    }

                    // What this node's index and vectors were built from describes the replaced content: a version that comes back
                    // must not pass for one that is already indexed and embedded, and old chunk vectors must not surface before
                    // re-embedding (or permanently when embedding generation is disabled).
                    using (var chunkCmd = conn.CreateCommand())
                    {
                        chunkCmd.Transaction = tx;
                        chunkCmd.CommandText = "DELETE FROM tbl_article_chunk_embedding";
                        try { chunkCmd.ExecuteNonQuery(); } catch (SqliteException) { }
                    }
                    using (var searchStateCmd = conn.CreateCommand())
                    {
                        searchStateCmd.Transaction = tx;
                        searchStateCmd.CommandText = "DELETE FROM tbl_search_state";
                        searchStateCmd.ExecuteNonQuery();
                    }

                    using (var checkEventCmd = conn.CreateCommand())
                    {
                        checkEventCmd.Transaction = tx;
                        checkEventCmd.CommandText = "SELECT COUNT(*) FROM snap.sqlite_master WHERE type='table' AND name='tbl_event'";
                        if (Convert.ToInt64(checkEventCmd.ExecuteScalar()) > 0)
                        {
                            // Append snapshot's events to local log without erasing local-only events.
                            // INSERT OR IGNORE skips duplicates by event_id PK; sequence_num is AUTOINCREMENT
                            // so newly imported rows get fresh local sequence numbers.
                            using var importEventCmd = conn.CreateCommand();
                            importEventCmd.Transaction = tx;
                            importEventCmd.CommandText = @"
                                INSERT OR IGNORE INTO tbl_event (event_id, node_id, lamport_ts, event_type, payload, signature, protocol_version, created_at, entity_id, article_id)
                                SELECT event_id, node_id, lamport_ts, event_type, payload, signature, protocol_version, created_at, entity_id, article_id FROM snap.tbl_event";
                            importEventCmd.ExecuteNonQuery();
                        }
                    }

                    using (var maxSeqCmd = conn.CreateCommand())
                    {
                        maxSeqCmd.Transaction = tx;
                        maxSeqCmd.CommandText = "SELECT COALESCE(MAX(sequence_num), 0) FROM tbl_event";
                        long maxSeq = Convert.ToInt64(maxSeqCmd.ExecuteScalar());
                        long newSeq = maxSeq + 1;

                        using var insertRestoreEventCmd = conn.CreateCommand();
                        insertRestoreEventCmd.Transaction = tx;
                        // OR IGNORE: when this node is the originator, /restore-network endpoint
                        // already AppendAsync'd the event before triggering background apply, so
                        // the event row already exists.  Peers (where event arrived via sync) also
                        // already wrote it via EventApplier.ApplyAsync. Either way we don't want
                        // to fail on the UNIQUE(event_id) constraint — the event is already
                        // recorded; we just want to make sure it's there.
                        insertRestoreEventCmd.CommandText = @"
                            INSERT OR IGNORE INTO tbl_event (event_id, sequence_num, node_id, lamport_ts, event_type, payload, signature, protocol_version, created_at)
                            VALUES (@eventId, @seq, @nodeId, @lamportTs, @eventType, @payload, @signature, @protocolVersion, @createdAt)";
                        insertRestoreEventCmd.Parameters.Add(new SqliteParameter("eventId", restoreEvent.EventId));
                        insertRestoreEventCmd.Parameters.Add(new SqliteParameter("seq", newSeq));
                        insertRestoreEventCmd.Parameters.Add(new SqliteParameter("nodeId", restoreEvent.NodeId.ToString()));
                        insertRestoreEventCmd.Parameters.Add(new SqliteParameter("lamportTs", restoreEvent.LamportTs));
                        insertRestoreEventCmd.Parameters.Add(new SqliteParameter("eventType", restoreEvent.EventType));
                        insertRestoreEventCmd.Parameters.Add(new SqliteParameter("payload", JsonSerializer.Serialize(restorePayload)));
                        insertRestoreEventCmd.Parameters.Add(new SqliteParameter("signature", (object?)restoreEvent.Signature ?? Array.Empty<byte>()));
                        insertRestoreEventCmd.Parameters.Add(new SqliteParameter("protocolVersion", restoreEvent.ProtocolVersion));
                        insertRestoreEventCmd.Parameters.Add(new SqliteParameter("createdAt", restoreEvent.CreatedAt.ToString("O")));
                        insertRestoreEventCmd.ExecuteNonQuery();
                    }

                    using (var resetPushCmd = conn.CreateCommand())
                    {
                        resetPushCmd.Transaction = tx;
                        resetPushCmd.CommandText = "DELETE FROM tbl_sync_push_position";
                        resetPushCmd.ExecuteNonQuery();
                    }

                    if (_whitelistRepo != null)
                    {
                        var peers = await _whitelistRepo.GetAllActiveAsync();
                        var nowStr = DateTime.UtcNow.ToString("O");
                        // Inline UPSERT inside the same transaction/connection. Calling the
                        // repository method here would open a SECOND connection while we still
                        // hold a write transaction on `conn` → SQLite "database is locked"
                        // (Error 5). Fixes regression where peer-applied network-restore failed
                        // mid-transaction.
                        foreach (var peer in peers)
                        {
                            using var shieldCmd = conn.CreateCommand();
                            shieldCmd.Transaction = tx;
                            shieldCmd.CommandText = @"
                                INSERT INTO tbl_restore_replay_shield
                                    (peer_node_id, ignore_events_before_lamport_ts, shield_event_id, created_at)
                                VALUES
                                    (@peerNodeId, @ts, @evId, @now)
                                ON CONFLICT(peer_node_id) DO UPDATE SET
                                    ignore_events_before_lamport_ts = excluded.ignore_events_before_lamport_ts,
                                    shield_event_id = excluded.shield_event_id,
                                    created_at = excluded.created_at";
                            shieldCmd.Parameters.Add(new SqliteParameter("peerNodeId", peer.NodeId.ToString()));
                            shieldCmd.Parameters.Add(new SqliteParameter("ts", restoreEvent.LamportTs));
                            shieldCmd.Parameters.Add(new SqliteParameter("evId", restoreEvent.EventId.ToString()));
                            shieldCmd.Parameters.Add(new SqliteParameter("now", nowStr));
                            shieldCmd.ExecuteNonQuery();
                        }
                    }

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
                                $"Foreign key violations after snapshot restore: {string.Join(", ", violations)}");
                        }
                    }

                    RecordApplied(conn, tx, restoreEvent.EventId);
                    // The snapshot may be of a node that had counted further than this one: what is written next goes above it.
                    newest = SnapshotJoin.NewestLamport(conn, tx);
                    LamportFloor.Raise(conn, tx, newest);
                    // Before the commit: a process that dies right after it must still bring what lives beside the database in line.
                    takeBackTheMark = DatabaseReplaced.Mark(_dataPath);
                    BeforeCommit?.Invoke();
                    tx.Commit();
                    committed = true;
                }
                catch
                {
                    tx.Rollback();
                    takeBackTheMark?.Invoke();   // nothing was replaced
                    if (Directory.Exists(mediaStagingDir))
                    {
                        try { Directory.Delete(mediaStagingDir, true); } catch { /* ignore */ }
                    }
                    throw;
                }
                finally
                {
                    try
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
                    catch (Exception ex) when (committed)
                    {
                        _logger?.LogWarning(ex, "Could not detach the snapshot database after the restore");
                    }
                }
            }

            // The restore is done from here on: whatever fails now is reported, never thrown.
            _clock?.RaiseTo(newest);
            PlaceRestoredMedia(mediaStagingDir, mediaDir, warnings);
            // What follows may author events of its own (the tombstones close accounts), so writes and sync go on.
            vault.Resume();
            AfterReplacement(() => AfterCommit?.Invoke(), warnings);
            try { CleanupOrphanMediaFiles(); }
            catch (Exception ex)
            {
                _logger?.LogWarning(ex, "Could not remove the media files the restored content does not name");
                warnings.Add("Some files left from before the restore could not be removed.");
            }

            // The merged tombstones (tbl_removed_person is monotonic) close the accounts they name before anybody signs in (release 2.12.0, plan R1).
            BeeMemoryBank.Core.Services.CallerStateCache.InvalidateAll();
            if (!await RunAfterRestoreAsync()) warnings.Add(AfterRestoreWarning);
        }
        finally
        {
            try { await CleanupStagingOrFailAsync(tempDir); }
            catch (Exception ex) when (committed)
            {
                _logger?.LogError("A working copy of the restore could not be removed ({Failure}).", ex.GetType().Name);
                warnings.Add("A working copy of the restore could not be removed. The node removes it at the next start.");
            }
        }
        }
        catch (Exception ex) when (committed)
        {
            // Whatever else is thrown after the commit, cancellation too: the content is the restored one, and nothing may report the restore as failed.
            AfterReplacementFailed(ex, warnings);
        }
        finally
        {
            // Same reason as SnapshotService.RestoreAsync: the database was replaced under an
            // unchanged path, so the process-wide folder-ACL cache now describes users from the
            // previous data set, and user ids restart at 1 in the restored one.
            BeeMemoryBank.Core.Services.FolderAccessService.InvalidateAll();
            BeeMemoryBank.Core.Services.CallerStateCache.InvalidateAll();   // the cached roles belong to the previous data set too
        }
        return new NetworkRestoreOutcome(warnings);
    }

    /// <summary>
    /// The state row says "applied" in the same transaction as the content it speaks of, so there is no moment at which the content is restored and the
    /// row says otherwise (a restart would mark it failed, a sweep would run it again). Inserted where the caller keeps no row of its own.
    /// </summary>
    private static void RecordApplied(SqliteConnection conn, SqliteTransaction tx, Guid eventId)
    {
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = @"
            INSERT INTO tbl_restore_event_state (event_id, state, rejected_locally, applied_at, created_at, updated_at)
            VALUES (@eventId, @state, 0, @now, @now, @now)
            ON CONFLICT(event_id) DO UPDATE SET state = excluded.state, applied_at = excluded.applied_at, error_message = NULL,
                updated_at = excluded.updated_at";
        cmd.Parameters.AddWithValue("eventId", eventId.ToString());
        cmd.Parameters.AddWithValue("state", RestoreEventState.Applied.ToString().ToUpperInvariant());
        cmd.Parameters.AddWithValue("now", DateTime.UtcNow.ToString("O"));
        cmd.ExecuteNonQuery();
    }

    /// <summary>Swaps the staged attachments into <c>media</c>. What does not move stays in <c>media.staging</c>, which the next start moves in.</summary>
    private void PlaceRestoredMedia(string stagingDir, string mediaDir, List<string> warnings)
    {
        var oldDir = Path.Combine(_dataPath, "media.old");
        try
        {
            if (!Directory.Exists(stagingDir)) return;
            if (Directory.GetFiles(stagingDir, "*.enc").Length == 0)
            {
                Directory.Delete(stagingDir, true);
                return;
            }
            if (Directory.Exists(oldDir))
            {
                try { Directory.Delete(oldDir, true); } catch { /* ignore stale old */ }
            }
            if (Directory.Exists(mediaDir))
            {
                try { Directory.Move(mediaDir, oldDir); } catch { /* first restore, no existing dir */ }
            }
            Directory.Move(stagingDir, mediaDir);
            if (Directory.Exists(oldDir))
            {
                try { Directory.Delete(oldDir, true); } catch (Exception ex) { _logger?.LogWarning(ex, "Failed to sweep media.old/ after atomic swap"); }
            }
        }
        catch (Exception ex)
        {
            _logger?.LogError(ex, "The restored attachments could not be moved into place");
            warnings.Add("The restored attachments could not be moved into place. The node tries it again at the next start.");
            // The attachments of before stay readable meanwhile.
            try { if (!Directory.Exists(mediaDir) && Directory.Exists(oldDir)) Directory.Move(oldDir, mediaDir); }
            catch (Exception moveBack) when (moveBack is IOException or UnauthorizedAccessException) { _logger?.LogWarning(moveBack, "Failed to move media.old/ back"); }
        }
    }

    private static void MergeAccountsHomeNewest(SqliteConnection conn, SqliteTransaction tx)
    {
        string snapNodeId;
        long snapTs;
        string? snapSrc;
        string? snapEvt;
        string snapUpdatedAt;

        using (var snapCmd = conn.CreateCommand())
        {
            snapCmd.Transaction = tx;
            snapCmd.CommandText = "SELECT node_id, lamport_ts, source_node_id, event_id, updated_at FROM snap.tbl_accounts_home WHERE id = 1";
            using var snapReader = snapCmd.ExecuteReader();
            if (!snapReader.Read())
                return;
            snapNodeId = snapReader.GetString(0);
            snapTs = snapReader.GetInt64(1);
            snapSrc = snapReader.IsDBNull(2) ? null : snapReader.GetString(2);
            snapEvt = snapReader.IsDBNull(3) ? null : snapReader.GetString(3);
            snapUpdatedAt = snapReader.GetString(4);
        }

        using (var localCmd = conn.CreateCommand())
        {
            localCmd.Transaction = tx;
            localCmd.CommandText = "SELECT lamport_ts, source_node_id FROM tbl_accounts_home WHERE id = 1";
            using var localReader = localCmd.ExecuteReader();
            if (localReader.Read())
            {
                var localTs = localReader.GetInt64(0);
                var localSrcStr = localReader.IsDBNull(1) ? null : localReader.GetString(1);
                var localVer = new RowVersion(localTs, Guid.TryParseExact(localSrcStr, "D", out var ls) ? ls : Guid.Empty);
                var snapVer = new RowVersion(snapTs, Guid.TryParseExact(snapSrc, "D", out var ss) ? ss : Guid.Empty);
                if (!BeeMemoryBank.Sync.ConflictResolver.IncomingWins(localVer, snapVer))
                    return;
            }
        }

        using var upsert = conn.CreateCommand();
        upsert.Transaction = tx;
        upsert.CommandText =
            @"INSERT INTO tbl_accounts_home (id, node_id, lamport_ts, source_node_id, event_id, updated_at)
              VALUES (1, @nodeId, @ts, @src, @evt, @at)
              ON CONFLICT(id) DO UPDATE SET
                  node_id = excluded.node_id,
                  lamport_ts = excluded.lamport_ts,
                  source_node_id = excluded.source_node_id,
                  event_id = excluded.event_id,
                  updated_at = excluded.updated_at";
        upsert.Parameters.AddWithValue("@nodeId", snapNodeId);
        upsert.Parameters.AddWithValue("@ts", snapTs);
        upsert.Parameters.AddWithValue("@src", (object?)snapSrc ?? DBNull.Value);
        upsert.Parameters.AddWithValue("@evt", (object?)snapEvt ?? DBNull.Value);
        upsert.Parameters.AddWithValue("@at", snapUpdatedAt);
        upsert.ExecuteNonQuery();
    }
}
