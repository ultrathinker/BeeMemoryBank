using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using BeeMemoryBank.Api.Models;
using BeeMemoryBank.Core.Exceptions;
using BeeMemoryBank.Core.Interfaces;
using BeeMemoryBank.Core.Models;
using BeeMemoryBank.Core.Services;
using BeeMemoryBank.Crypto;
using BeeMemoryBank.Storage.Sqlite;
using BeeMemoryBank.Sync;
using Dapper;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace BeeMemoryBank.Api.Services;

public class NeedsAdminDecisionException : Exception
{
    public string EventId { get; }
    public NeedsAdminDecisionException(string eventId, string message) : base(message)
    {
        EventId = eventId;
    }
}

public class RestoreInitiatorService : IRestoreInitiator
{
    private readonly SnapshotService _snapshotService;
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly SessionService _sessionService;
    private readonly IHttpClientFactory _httpClientFactory;
    private readonly DbConnectionFactory _connFactory;
    private readonly MaintenanceModeService _maintenance;
    private readonly ILogger<RestoreInitiatorService> _logger;
    private readonly string _dataPath;

    private volatile RestoreFlowStep _currentStep = RestoreFlowStep.Idle;
    private volatile int _percentage = 0;
    private volatile string? _statusMessage;
    private volatile string? _errorMessage;
    private volatile IReadOnlyList<string>? _warnings;

    private static string Say(Exception ex) => BeeMemoryBank.Sync.FailureText.Say(ex);   // BeeMemoryBank.Sync.FailureText: the one rule for what a page says about a failure
    private string? _currentEventId;

    // Single-flight: only one restore-flow instance can run on this node at a time.
    // EventApplier auto-accept and the Web/CLI initiate paths both eventually call
    // AcceptRestoreAsync via Task.Run, so concurrent attempts are real (e.g. two pulls
    // delivering the same event in quick succession, or two events from different peers).
    private readonly SemaphoreSlim _executeLock = new(1, 1);

    /// <summary>How long one try for the whole vault waits before the restore gives it back and tries again (a test shortens it).</summary>
    internal TimeSpan VaultWait { get; set; } = ExclusiveVaultOptions.DefaultWait;

    /// <summary>The pause between two such tries (a test shortens it).</summary>
    internal TimeSpan BusyRetry { get; set; } = TimeSpan.FromSeconds(5);

    private Task? _background;

    /// <summary>
    /// The accepted restore that runs in the background of a request that answered 202 (<see cref="StartBackground"/>): the task of the work, or null when none was started.
    /// It ends when the work does - done, failed, or cancelled because the node is stopping - and the lease of the route is given back at that moment, not before.
    /// </summary>
    public Task? BackgroundTask => Volatile.Read(ref _background);

    /// <summary>
    /// Runs <paramref name="accept"/> (the accepted restore) in the background, tracked: it gets a token linked to <paramref name="stopping"/> (the application's), so the
    /// work of a node that is shutting down is cancelled instead of left running untracked; a cancellation leaves the terminal step
    /// <see cref="RestoreFlowStep.Cancelled"/>; and <paramref name="lease"/> (the single-flight claim of the route, which has no time limit) is disposed when the work
    /// is over, whichever way it ended.
    /// </summary>
    public Task StartBackground(Func<CancellationToken, Task> accept, CancellationToken stopping, IDisposable lease)
    {
        var linked = CancellationTokenSource.CreateLinkedTokenSource(stopping);
        var task = Task.Run(async () =>
        {
            try
            {
                await accept(linked.Token);
            }
            catch (OperationCanceledException) when (linked.IsCancellationRequested)
            {
                _currentStep = RestoreFlowStep.Cancelled;
                _statusMessage = "Cancelled: the node was stopping before the restore was applied. Nothing was replaced.";
                _logger.LogWarning("The background restore was cancelled before it was applied (the node is stopping)");
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Background restore failed");
            }
            finally
            {
                lease.Dispose();
                linked.Dispose();
            }
        });
        Volatile.Write(ref _background, task);
        return task;
    }

    private static readonly JsonSerializerOptions JsonOpts = new(JsonSerializerDefaults.Web);

    public RestoreInitiatorService(
        SnapshotService snapshotService,
        IServiceScopeFactory scopeFactory,
        SessionService sessionService,
        IHttpClientFactory httpClientFactory,
        DbConnectionFactory connFactory,
        MaintenanceModeService maintenance,
        ILogger<RestoreInitiatorService> logger,
        string dataPath)
    {
        _snapshotService = snapshotService;
        _scopeFactory = scopeFactory;
        _sessionService = sessionService;
        _httpClientFactory = httpClientFactory;
        _connFactory = connFactory;
        _maintenance = maintenance;
        _logger = logger;
        _dataPath = dataPath;
    }

    public RestoreProgressResponse GetProgress()
    {
        return new RestoreProgressResponse(
            _currentEventId != null ? Guid.Parse(_currentEventId) : null,
            _currentStep,
            _percentage,
            _statusMessage,
            _errorMessage,
            _currentStep == RestoreFlowStep.NeedsAdminDecision && (_errorMessage?.Contains("backup") == true),
            _warnings
        );
    }

    /// <summary>
    /// Why this node must not start a network restore now, or null (docs/design/step-a-spec.md 6.8): it holds changes it
    /// received but has not applied, which the restore would replace before they were ever read.
    /// </summary>
    public async Task<string?> InitiationRefusalAsync()
    {
        // A restore this node is running already, started here or accepted from a peer, is not started a second time next to the first.
        if (_executeLock.CurrentCount == 0)
            return "A restore of this node is already running. Wait until it has finished.";
        using var scope = _scopeFactory.CreateScope();
        if (scope.ServiceProvider.GetService<BeeMemoryBank.Sync.Metadata.IHeldEventStatus>() is { } held && await held.AnyHeldAsync())
            return BeeMemoryBank.Sync.Metadata.HeldEventStatus.RefusalMessage("start the restore");
        // A restore never produces an unencrypted node (BMB-306): this node applies the restore to itself too.
        return _snapshotService.IsEncryptedNode ? null : RestoreRefusedException.PlainNodeMessage;
    }

    public virtual async Task AcceptRestoreAsync(string eventId, RestoreNetworkEventPayload payload, SyncEvent restoreEvent, CancellationToken ct = default)
    {
        // A node whose database is not encrypted takes no restore, whoever asks (BMB-306). The row is closed as rejected, so the sweep after an
        // unlock does not try it again, and the sentence is the one the owner can act on.
        if (!_snapshotService.IsEncryptedNode)
        {
            using var refusedScope = _scopeFactory.CreateScope();
            await refusedScope.ServiceProvider.GetRequiredService<IRestoreEventStateRepository>()
                .UpdateStateAsync(eventId, RestoreEventState.Rejected, RestoreRefusedException.PlainNodeMessage);
            _logger.LogWarning("Restore event {EventId} refused: this node's database is not encrypted, and a restore never produces an unencrypted node.", eventId);
            throw new RestoreRefusedException(RestoreRefusedException.PlainNodeMessage);
        }

        if (!await _executeLock.WaitAsync(TimeSpan.Zero))
        {
            _logger.LogWarning("Refusing concurrent restore for event {EventId} — another restore is in progress (current={Current})", eventId, _currentEventId);
            throw new InvalidOperationException("Another restore is already in progress on this node.");
        }

        // A locked node cannot do any of what follows: the pre-restore backup needs the master DEK
        // to encrypt itself, and so does the apply. Leave the row Pending and stop — that is
        // precisely the state RetryPendingRestoresAsync sweeps after an unlock, and its own comment
        // already calls Pending "arrived while session was locked, never started".
        //
        // Before this check the flow ran anyway and died at the backup, and the outer handler
        // turned that into Failed, which nothing ever retries. An Android peer with auto-accept on
        // is locked most of the time, so for those nodes this was the ordinary path: the restore
        // failed quietly and only re-initiating from the originator could revive it.
        //
        // Released explicitly rather than through the try/finally below, because this returns
        // before the block that owns that finally.
        if (!_sessionService.IsUnlocked)
        {
            _logger.LogInformation(
                "Restore event {EventId} arrived while the vault is locked — leaving it Pending for the post-unlock sweep.",
                eventId);
            _executeLock.Release();
            return;
        }

        using var scope = _scopeFactory.CreateScope();
        var stateRepo = scope.ServiceProvider.GetRequiredService<IRestoreEventStateRepository>();
        var nodeRepo = scope.ServiceProvider.GetRequiredService<INodeIdentityRepository>();
        var whitelistRepo = scope.ServiceProvider.GetRequiredService<IWhitelistRepository>();

        // Block normal API traffic for the duration of the network-wide restore. The standalone
        // /restore endpoint already does this; without it here, clients could read mid-replace
        // tbl_article state or attempt writes that would race the destructive import.
        // Distributed-seeding endpoints (/api/snapshots/restore/{guid}/file + /api/sync/challenge
        // and /api/sync/authenticate which the seeder pulls) are explicitly allow-listed in
        // MaintenanceMiddleware so peers can still pull our snapshot from us if WE are the
        // originator hosting the file.
        _maintenance.Enter("Network-wide snapshot restore in progress…");
        try
        {
            // A peer's event brought its row with it. The node that started the restore has none yet, and everything below records on it how the
            // restore goes: "continue without backup" finds the failed backup there.
            if (await stateRepo.GetAsync(eventId) is null)
            {
                var now = DateTime.UtcNow.ToString("O");
                await stateRepo.UpsertAsync(new RestoreEventStateRow(eventId, RestoreEventState.Pending, null, false, null, null, now, now));
            }

            if (IsExpired(payload.ExpiresAt))
            {
                await stateRepo.UpdateStateAsync(eventId, RestoreEventState.Failed, "Snapshot expired");
                throw new InvalidOperationException($"Restore event {eventId} has expired at {payload.ExpiresAt}");
            }

            // The connection goes back before anything else: the lock at the end of a restore waits for every connection still open.
            var shieldThreshold = await ReadShieldThresholdAsync(restoreEvent.NodeId);
            if (shieldThreshold.HasValue && restoreEvent.LamportTs <= shieldThreshold.Value)
            {
                _logger.LogWarning("Rejecting replay: event {EventId} lamport_ts {Ts} <= shield {Shield}", eventId, restoreEvent.LamportTs, shieldThreshold.Value);
                await stateRepo.UpdateStateAsync(eventId, RestoreEventState.Rejected, "Replay detected (lamport_ts <= shield)");
                throw new InvalidOperationException($"Restore event {eventId} is a replay (lamport_ts {restoreEvent.LamportTs} <= shield {shieldThreshold.Value})");
            }

            _currentEventId = eventId;
            _currentStep = RestoreFlowStep.SessionsClosing;
            _percentage = 5;
            _statusMessage = "Closing sessions...";
            _errorMessage = null;
            _warnings = null;

            await stateRepo.UpdateStateAsync(eventId, RestoreEventState.Downloading);

            // NOTE: do NOT lock the session here. Both the pre-restore backup (CreateAsync with
            // encryptDb=true requires an unlocked session) and the snapshot apply
            // (ApplyNetworkRestoreAsync → DecryptDbIfNeededAsync) require an unlocked session
            // to access the master DEK. Maintenance mode (above) already blocks normal API
            // traffic for the duration of the restore. We lock the session AFTER the apply
            // completes: the content the node holds has changed under it, so people sign in again.
            // (Key slots and users are not replicated; they stay as they are.)

            _currentStep = RestoreFlowStep.PreRestoreBackup;
            _percentage = 10;
            _statusMessage = "Creating pre-restore backup...";

            try
            {
                await _snapshotService.CreateAsync(filterSecrets: false, sign: false, ct: ct);
            }
            catch (InsufficientDiskSpaceException)
            {
                await stateRepo.UpdateStateAsync(eventId, RestoreEventState.Failed, "Insufficient disk space for backup");
                _currentStep = RestoreFlowStep.NeedsAdminDecision;
                _errorMessage = "Insufficient disk space for backup";
                throw new NeedsAdminDecisionException(eventId, "Insufficient disk space for backup");
            }

            try
            {
                await ExecuteDownloadAndApplyAsync(eventId, payload, restoreEvent, stateRepo, nodeRepo, whitelistRepo, ct);

                // Apply succeeded — the content changed under the running session: it is locked, so people sign in again.
                await LockAfterRestoreAsync(eventId, stateRepo);
            }
            catch (InsufficientDiskSpaceException ex)
            {
                // Disk-space failures during apply (extract + ATTACH need ~2x snapshot size)
                // get the same NeedsAdminDecision treatment as backup-time disk failures so the
                // admin sees the same UI flow rather than a generic "Failed".
                // Our own sentence (a size, a path-free refusal); the exception type is ours.
                await stateRepo.UpdateStateAsync(eventId, RestoreEventState.Failed, ex.Message);
                _currentStep = RestoreFlowStep.NeedsAdminDecision;
                _errorMessage = ex.Message;
                throw new NeedsAdminDecisionException(eventId, ex.Message);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // Stopped before anything was replaced (the node is stopping): not a failure of the restore. The row is left as it is, so that the sweep after the next start
            // can take it up again where the originator's auto-accept allows; the step says "cancelled".
            _currentStep = RestoreFlowStep.Cancelled;
            _statusMessage = "Cancelled: the node was stopping before the restore was applied. Nothing was replaced.";
            _errorMessage = null;
            _logger.LogWarning("Restore for event {EventId} was cancelled before it was applied", eventId);
            throw;
        }
        catch (Exception ex)
        {
            if (ex is NeedsAdminDecisionException) throw;

            _currentStep = RestoreFlowStep.Failed;
            _errorMessage = Say(ex);
            _logger.LogError(ex, "Restore failed for event {EventId}", eventId);
            await stateRepo.UpdateStateAsync(eventId, RestoreEventState.Failed, _errorMessage);
            throw;
        }
        finally
        {
            _maintenance.Exit();
            _executeLock.Release();
        }
    }

    /// <summary>
    /// Sweeps tbl_restore_event_state for rows stuck in Pending/Downloading/Applying. If the
    /// originator's whitelist entry has auto_accept_restore = true, re-invoke AcceptRestoreAsync.
    /// Mirrors DekRotationService.RetryPendingAutoAcceptsAsync — recovers from fire-and-forget
    /// Task.Run failures (network blip mid-download, locked session at apply time, process crash
    /// before sweep). Safe to call repeatedly: AcceptRestoreAsync uses _executeLock + state-machine
    /// checks for idempotency.
    /// </summary>
    public async Task RetryPendingRestoresAsync()
    {
        if (!_sessionService.IsUnlocked) return;

        using var scope = _scopeFactory.CreateScope();
        var stateRepo = scope.ServiceProvider.GetRequiredService<IRestoreEventStateRepository>();
        var eventRepo = scope.ServiceProvider.GetRequiredService<IEventLogRepository>();
        var whitelistRepo = scope.ServiceProvider.GetRequiredService<IWhitelistRepository>();
        var nodeRepo = scope.ServiceProvider.GetRequiredService<INodeIdentityRepository>();

        // Pending = arrived while session was locked, never started.
        // Downloading/Applying = previous attempt died (Task.Run threw, or process crashed before
        // the startup sweep in Program.cs flipped them to Failed). Both are safe to retry —
        // partial download/apply is overwritten, state machine re-asserts.
        var pending = await stateRepo.GetByStateAsync(RestoreEventState.Pending);
        var downloading = await stateRepo.GetByStateAsync(RestoreEventState.Downloading);
        var applying = await stateRepo.GetByStateAsync(RestoreEventState.Applying);
        var stuck = pending.Concat(downloading).Concat(applying).ToList();
        if (stuck.Count == 0) return;

        var localIdentity = await nodeRepo.GetAsync();
        var localNodeId = localIdentity?.NodeId.ToString();

        foreach (var row in stuck)
        {
            try
            {
                var evt = Guid.TryParse(row.EventId, out var parsedEventId) ? await eventRepo.GetByIdAsync(parsedEventId) : null;
                if (evt == null) continue;
                if (evt.NodeId.ToString().Equals(localNodeId, StringComparison.OrdinalIgnoreCase))
                    continue; // self-originated, no auto-accept loop

                var autoAccept = await whitelistRepo.GetAutoAcceptRestoreAsync(evt.NodeId.ToString());
                if (!autoAccept) continue; // manual-approval restore — admin will decide

                var payload = JsonSerializer.Deserialize<RestoreNetworkEventPayload>(evt.Payload, JsonOpts);
                if (payload == null) continue;

                _logger.LogInformation(
                    "Retrying auto-accept for previously-stuck restore {EventId} from {NodeId} (state={State})",
                    row.EventId, evt.NodeId, row.State);
                await AcceptRestoreAsync(row.EventId, payload, evt);
            }
            catch (InvalidOperationException)
            {
                _logger.LogDebug("Skipping {EventId}: another worker holds the lock", row.EventId);
                continue;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "RetryPendingRestoresAsync failed for event {EventId}", row.EventId);
            }
        }
    }

    /// <summary>What the row of a restore of this node says when the node restarted while the restore was waiting for it.</summary>
    internal const string RestartedWhileWaiting = "The node restarted while the restore was waiting. Start the restore again.";

    /// <summary>
    /// Run at the start of the node. A restore started here that had not begun to apply when the node stopped (its row still says "pending") is not
    /// taken up by itself: the node may have taken new data since. It is recorded as failed, and the sentence says to start it again. A restore that
    /// came from a peer is left as it is (<see cref="RetryPendingRestoresAsync"/>).
    /// </summary>
    public async Task FailWaitingOwnRestoresAsync()
    {
        using var scope = _scopeFactory.CreateScope();
        var identity = await scope.ServiceProvider.GetRequiredService<INodeIdentityRepository>().GetAsync();
        if (identity is null) return;
        var stateRepo = scope.ServiceProvider.GetRequiredService<IRestoreEventStateRepository>();
        var eventRepo = scope.ServiceProvider.GetRequiredService<IEventLogRepository>();
        foreach (var row in await stateRepo.GetByStateAsync(RestoreEventState.Pending))
        {
            if (!Guid.TryParse(row.EventId, out var eventId) || await eventRepo.GetByIdAsync(eventId) is not { } evt || evt.NodeId != identity.NodeId)
                continue;
            await stateRepo.UpdateStateAsync(row.EventId, RestoreEventState.Failed, RestartedWhileWaiting);
            _logger.LogWarning("Restore {EventId}, started on this node, was waiting when the node stopped: it is recorded as failed and not applied.", row.EventId);
            if (_currentStep != RestoreFlowStep.Idle) continue;
            _currentEventId = row.EventId;
            _errorMessage = RestartedWhileWaiting;
            _statusMessage = null;
            _currentStep = RestoreFlowStep.Failed;
        }
    }

    internal static bool IsExpired(string? expiresAt) =>
        !string.IsNullOrEmpty(expiresAt)
        && DateTimeOffset.TryParse(expiresAt, System.Globalization.CultureInfo.InvariantCulture,
            System.Globalization.DateTimeStyles.AssumeUniversal, out var parsed)
        && DateTimeOffset.UtcNow > parsed;

    private static async Task<bool> IsSupersededByAppliedAsync(IRestoreEventStateRepository stateRepo, RestoreEventStateRow row)
    {
        var applied = await stateRepo.GetByStateAsync(RestoreEventState.Applied);
        if (applied.Count == 0) return false;
        if (!DateTimeOffset.TryParse(row.UpdatedAt, System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.AssumeUniversal, out var failedAt))
            return true;
        foreach (var done in applied)
        {
            var stamp = !string.IsNullOrEmpty(done.AppliedAt) ? done.AppliedAt : done.UpdatedAt;
            if (DateTimeOffset.TryParse(stamp, System.Globalization.CultureInfo.InvariantCulture,
                    System.Globalization.DateTimeStyles.AssumeUniversal, out var appliedAt)
                && appliedAt >= failedAt)
                return true;
        }
        return false;
    }

    private string PendingSnapshotPath(string eventId) =>
        Path.Combine(_dataPath, "snapshots", "restore-pending", $"{eventId}.bin");

    /// <summary>
    /// Restores an in-memory <see cref="RestoreFlowStep.NeedsAdminDecision"/> state after a node restart when the
    /// database still holds an unexpired, non-replayed network restore that paused because a safety backup could not be made.
    /// </summary>
    public async Task RestorePendingDecisionAsync()
    {
        if (_currentStep != RestoreFlowStep.Idle) return;
        using var scope = _scopeFactory.CreateScope();
        var stateRepo = scope.ServiceProvider.GetRequiredService<IRestoreEventStateRepository>();
        var eventRepo = scope.ServiceProvider.GetRequiredService<IEventLogRepository>();
        var identity = await scope.ServiceProvider.GetRequiredService<INodeIdentityRepository>().GetAsync();
        var failed = await stateRepo.GetByStateAsync(RestoreEventState.Failed);
        var candidates = failed
            .Where(r => r.ErrorMessage?.Contains("backup") == true)
            .OrderByDescending(r => r.UpdatedAt, StringComparer.Ordinal);
        foreach (var waiting in candidates)
        {
            if (await IsSupersededByAppliedAsync(stateRepo, waiting)) continue;
            if (!Guid.TryParse(waiting.EventId, out var parsedEventId)) continue;
            var rawEvent = await eventRepo.GetByIdAsync(parsedEventId);
            if (rawEvent is null) continue;
            if (identity is not null && rawEvent.NodeId == identity.NodeId && !File.Exists(PendingSnapshotPath(waiting.EventId)))
                continue;
            RestoreNetworkEventPayload? payload;
            try { payload = JsonSerializer.Deserialize<RestoreNetworkEventPayload>(rawEvent.Payload, JsonOpts); }
            catch (JsonException) { continue; }
            if (payload is null) continue;
            if (IsExpired(payload.ExpiresAt))
                continue;
            var shieldThreshold = await ReadShieldThresholdAsync(rawEvent.NodeId);
            if (shieldThreshold.HasValue && rawEvent.LamportTs <= shieldThreshold.Value)
                continue;

            if (_currentStep != RestoreFlowStep.Idle) return;
            _currentEventId = waiting.EventId;
            _errorMessage = waiting.ErrorMessage;
            _statusMessage = "Waiting for an administrator to continue without a safety backup or cancel.";
            _percentage = 10;
            _currentStep = RestoreFlowStep.NeedsAdminDecision;
            _logger.LogInformation("Restored pending admin decision for network restore {EventId} after restart.", waiting.EventId);
            return;
        }
    }

    private sealed record PreparedContinuation(string EventId, RestoreNetworkEventPayload Payload, SyncEvent RawEvent);

    /// <summary>Test seam: runs right after reading tbl_restore_event_state in PrepareContinueWithoutBackupAsync.</summary>
    internal Func<Task>? AfterContinueStateRead { get; set; }

    private async Task<PreparedContinuation> PrepareContinueWithoutBackupAsync(string eventId, string masterPassword)
    {
        // Acquire the single-flight lock FIRST so CancelAsync or another restore cannot change the row
        // between reading its state and entering the apply phase.
        if (!await _executeLock.WaitAsync(TimeSpan.Zero))
            throw new InvalidOperationException("Another restore is already in progress on this node.");

        var maintenanceEntered = false;
        try
        {
            using var outerScope = _scopeFactory.CreateScope();
            var stateRepo = outerScope.ServiceProvider.GetRequiredService<IRestoreEventStateRepository>();

            var stateRow = await stateRepo.GetAsync(eventId);
            if (AfterContinueStateRead is { } hook) await hook();
            if (stateRow == null || stateRow.State != RestoreEventState.Failed || stateRow.ErrorMessage?.Contains("backup") != true)
                throw new InvalidOperationException("Event is not in a failed state due to backup.");
            if (await IsSupersededByAppliedAsync(stateRepo, stateRow))
                throw new InvalidOperationException("This restore request has been superseded by a newer applied restore.");

            // Re-enter maintenance mode for the apply phase. Mirrors AcceptRestoreAsync — the apply
            // here goes through the same destructive ApplyNetworkRestoreAsync path.
            _maintenance.Enter("Network-wide snapshot restore in progress (continue without backup)…");
            maintenanceEntered = true;

            // Re-authenticate; unlock only if the vault is actually locked (the apply needs the DEK).
            var passwordOk = _sessionService.IsUnlocked
                ? await _sessionService.VerifyMasterPasswordAsync(masterPassword)
                : await _sessionService.UnlockAsync(masterPassword);
            if (!passwordOk)
                throw new UnauthorizedAccessException("Invalid master password.");

            var eventRepo = outerScope.ServiceProvider.GetRequiredService<IEventLogRepository>();
            var rawEvent = (Guid.TryParse(eventId, out var parsedEventId) ? await eventRepo.GetByIdAsync(parsedEventId) : null)
                ?? throw new InvalidOperationException("Event not found in database.");

            var identity = await outerScope.ServiceProvider.GetRequiredService<INodeIdentityRepository>().GetAsync();
            if (identity is not null && rawEvent.NodeId == identity.NodeId && !File.Exists(PendingSnapshotPath(eventId)))
            {
                _currentStep = RestoreFlowStep.Failed;
                _errorMessage = "The snapshot file for this restore is missing. Start the restore again or cancel it.";
                _statusMessage = "Restore cannot continue because its snapshot file is missing.";
                throw new InvalidOperationException(_errorMessage);
            }

            var payload = JsonSerializer.Deserialize<RestoreNetworkEventPayload>(rawEvent.Payload, JsonOpts)
                ?? throw new InvalidOperationException("Failed to deserialize event payload.");

            if (IsExpired(payload.ExpiresAt))
                throw new InvalidOperationException($"Restore event {eventId} has expired at {payload.ExpiresAt}");

            var shieldThreshold = await ReadShieldThresholdAsync(rawEvent.NodeId);
            if (shieldThreshold.HasValue && rawEvent.LamportTs <= shieldThreshold.Value)
                throw new InvalidOperationException($"Restore event {eventId} is a replay");

            _currentEventId = eventId;
            _errorMessage = null;
            _warnings = null;
            _currentStep = RestoreFlowStep.DownloadingSnapshot;
            _percentage = 30;
            _statusMessage = "Continuing restore without backup...";
            return new PreparedContinuation(eventId, payload, rawEvent);
        }
        catch
        {
            if (maintenanceEntered) _maintenance.Exit();
            _executeLock.Release();
            throw;
        }
    }

    private async Task RunContinueApplyAsync(PreparedContinuation prepared, CancellationToken ct)
    {
        try
        {
            using var scope = _scopeFactory.CreateScope();
            var stateRepo = scope.ServiceProvider.GetRequiredService<IRestoreEventStateRepository>();
            var nodeRepo = scope.ServiceProvider.GetRequiredService<INodeIdentityRepository>();
            var whitelistRepo = scope.ServiceProvider.GetRequiredService<IWhitelistRepository>();
            try
            {
                await ExecuteDownloadAndApplyAsync(prepared.EventId, prepared.Payload, prepared.RawEvent, stateRepo, nodeRepo, whitelistRepo, ct);

                // Apply succeeded — lock, as above.
                await LockAfterRestoreAsync(prepared.EventId, stateRepo);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                _currentStep = RestoreFlowStep.Cancelled;
                _statusMessage = "Cancelled: the node was stopping before the restore was applied. Nothing was replaced.";
                _errorMessage = null;
                _logger.LogWarning("ContinueWithoutBackup for event {EventId} was cancelled before it was applied", prepared.EventId);
                throw;
            }
            catch (Exception ex)
            {
                if (ex is NeedsAdminDecisionException) throw;

                _currentStep = RestoreFlowStep.Failed;
                _errorMessage = Say(ex);
                _logger.LogWarning("Restore failed during ContinueWithoutBackup for event {EventId}: {ExceptionType}", prepared.EventId, ex.GetType().Name);
                await stateRepo.UpdateStateAsync(prepared.EventId, RestoreEventState.Failed, _errorMessage);
                throw;
            }
        }
        finally
        {
            _maintenance.Exit();
            _executeLock.Release();
        }
    }

    public async Task ContinueWithoutBackupAsync(string eventId, string masterPassword)
    {
        var prepared = await PrepareContinueWithoutBackupAsync(eventId, masterPassword);
        await RunContinueApplyAsync(prepared, CancellationToken.None);
    }

    /// <summary>
    /// Validates the override password and restore state synchronously, then runs the restore apply in the background so
    /// the HTTP request returns <c>202 Accepted</c> immediately while the sign-in page shows progress.
    /// </summary>
    public async Task StartContinueWithoutBackupAsync(string eventId, string masterPassword, CancellationToken stoppingToken = default)
    {
        var prepared = await PrepareContinueWithoutBackupAsync(eventId, masterPassword);
        var linked = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
        var task = Task.Run(async () =>
        {
            try
            {
                await RunContinueApplyAsync(prepared, linked.Token);
            }
            catch (OperationCanceledException) when (linked.IsCancellationRequested)
            {
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Background ContinueWithoutBackup failed for event {EventId}", prepared.EventId);
            }
            finally
            {
                linked.Dispose();
            }
        });
        Volatile.Write(ref _background, task);
    }

    public async Task CancelAsync(string eventId)
    {
        if (!await _executeLock.WaitAsync(TimeSpan.Zero))
            throw new InvalidOperationException("Cannot cancel — restore flow is actively executing. Wait for current step to complete.");

        try
        {
            using var scope = _scopeFactory.CreateScope();
            var stateRepo = scope.ServiceProvider.GetRequiredService<IRestoreEventStateRepository>();
            await stateRepo.UpdateStateAsync(eventId, RestoreEventState.Cancelled);

            var pendingDir = Path.Combine(_dataPath, "snapshots", "restore-pending");
            var filePath = Path.Combine(pendingDir, $"{eventId}.bin");
            if (File.Exists(filePath))
            {
                try { File.Delete(filePath); } catch { /* ignore */ }
            }

            if (_currentEventId == eventId)
            {
                _currentStep = RestoreFlowStep.Idle;
                _currentEventId = null;
                _percentage = 0;
                _statusMessage = "Cancelled";
            }
        }
        finally
        {
            _executeLock.Release();
        }
    }

    private async Task ExecuteDownloadAndApplyAsync(
        string eventId, RestoreNetworkEventPayload payload, SyncEvent restoreEvent,
        IRestoreEventStateRepository stateRepo,
        INodeIdentityRepository nodeRepo,
        IWhitelistRepository whitelistRepo,
        CancellationToken ct = default)
    {
        _currentStep = RestoreFlowStep.DownloadingSnapshot;
        _percentage = 30;
        _statusMessage = "Downloading snapshot...";
        await stateRepo.UpdateStateAsync(eventId, RestoreEventState.Downloading);

        var pendingDir = Path.Combine(_dataPath, "snapshots", "restore-pending");
        Directory.CreateDirectory(pendingDir);
        var filePath = Path.Combine(pendingDir, $"{eventId}.bin");

        try
        {
            var driveInfo = new DriveInfo(Path.GetPathRoot(Path.GetFullPath(pendingDir))!);
            if (driveInfo.AvailableFreeSpace < payload.FileSizeBytes)
            {
                await stateRepo.UpdateStateAsync(eventId, RestoreEventState.Failed, "Insufficient disk space for snapshot download");
                _currentStep = RestoreFlowStep.NeedsAdminDecision;
                _errorMessage = "Insufficient disk space for snapshot download";
                throw new NeedsAdminDecisionException(eventId, "Insufficient disk space for snapshot download");
            }
        }
        catch (ArgumentException) { } // DriveInfo can fail on unusual paths
        catch (DriveNotFoundException) { }

        var identity = await nodeRepo.GetAsync() ?? throw new InvalidOperationException("Local node is not initialized.");

        // Self-originator path: when this node initiated the network restore, the
        // /restore-network endpoint already wrote the filtered snapshot to filePath before
        // triggering the background task. We don't need to download from ourselves, and the
        // whitelist lookup would fail because nodes don't store self-records.
        bool selfOriginator = identity.NodeId == restoreEvent.NodeId;
        if (selfOriginator)
        {
            if (!File.Exists(filePath))
                throw new InvalidOperationException(
                    "Self-restore: filtered snapshot missing at restore-pending. Was /restore-network called?");
            _logger.LogInformation("Self-originated restore: using local filtered file at {Path}, skipping download", filePath);
        }

        // SECURITY: never trust SourceUrl from the event payload as-is — the originator could
        // have signed a payload pointing to an attacker-controlled host (SSRF + signed-challenge
        // exfiltration). Resolve the originator's API address from our own whitelist instead and
        // use that as the canonical seeding URL. Fall back to the payload value only when the
        // whitelist entry has no api_address (legacy data) AND the URL host matches.
        WhitelistEntry? originator = null;
        if (!selfOriginator)
        {
            originator = await whitelistRepo.GetByNodeIdAsync(restoreEvent.NodeId);
            if (originator == null)
                throw new InvalidOperationException("Restore originator is not in the local whitelist.");
        }
        if (!selfOriginator)
        {
            // Extracted into DownloadFromWhitelistedSeederAsync below — see that method for the
            // candidate-selection and challenge/authenticate/download logic.
            await DownloadFromWhitelistedSeederAsync(eventId, payload, originator!, identity, whitelistRepo, filePath, ct);
        }

        // Hash check runs for BOTH self-originator AND remote paths. Catches:
        //   (a) tampered-in-flight bytes from a remote seeder (download path)
        //   (b) tampered local file between /restore-network endpoint writing it and
        //       this background task picking it up (self-originator path) — closes the
        //       local-tamper window if another process briefly has write access to
        //       restore-pending/<eventId>.bin (uclaw isolation breach, container
        //       escape, etc.). Cheap defense (one SHA256 pass).
        var actualHash = await ComputeHashAsync(filePath, ct);
        if (!string.Equals(actualHash, payload.SnapshotHash, StringComparison.OrdinalIgnoreCase))
        {
            File.Delete(filePath);

            var failCount = await IncrementHashFailCountAsync(eventId);
            if (failCount >= 5)
            {
                _currentStep = RestoreFlowStep.NeedsAdminDecision;
                _errorMessage = "Snapshot hash mismatch after 5 consecutive attempts — possible tampering or corruption.";
                await stateRepo.UpdateStateAsync(eventId, RestoreEventState.Failed, _errorMessage);
                throw new NeedsAdminDecisionException(eventId, _errorMessage);
            }

            throw new InvalidOperationException("Snapshot hash mismatch — the file content does not match the announced hash.");
        }

        await ResetHashFailCountAsync(eventId);

        _currentStep = RestoreFlowStep.ApplyingSnapshot;
        _percentage = 70;
        _statusMessage = "Applying snapshot (this may take a while)...";
        // The last place the work can be stopped: once the apply begins it replaces the database and is not interrupted (a half-replaced vault is the worse end).
        ct.ThrowIfCancellationRequested();
        // The apply records the state "applied" with the content, in one transaction.
        using var scope = _scopeFactory.CreateScope();
        var exclusion = BeeMemoryBank.Vault.Metadata.VaultExclusion.Options(scope.ServiceProvider) with { Wait = VaultWait };
        NetworkRestoreOutcome outcome;
        while (true)
        {
            // The row says "pending" for as long as the restore only waits for the node, and "applying" once the node is held. A node stopped
            // during the wait is then not taken for one stopped in the middle of a replacement: a restore that came from a peer is taken up
            // again after the restart, one started here is recorded as failed (FailWaitingOwnRestoresAsync) and not applied by itself over
            // what the node has taken in since.
            await stateRepo.UpdateStateAsync(eventId, RestoreEventState.Pending);
            try
            {
                outcome = await _snapshotService.ApplyNetworkRestoreAsync(filePath, payload, restoreEvent, exclusion,
                    onceHeld: () => stateRepo.UpdateStateAsync(eventId, RestoreEventState.Applying));
                break;
            }
            catch (ExclusiveVaultBusyException ex)
            {
                // Nothing was touched: the node could not be had to itself now. The restore waits for as long as that takes, holding nothing
                // of the node meanwhile; recorded as failed it would not be tried again.
                _statusMessage = "Waiting for another operation of this node to finish...";
                _logger.LogWarning("Restore for event {EventId} is waiting: {Step} has not finished", eventId, ex.Step);
                await Task.Delay(BusyRetry, ct);
            }
        }

        _warnings = outcome.Warnings;
        _currentStep = RestoreFlowStep.Completed;
        _percentage = 100;
        _statusMessage = outcome.Warnings.Count == 0 ? "Restore completed successfully." : "Restore completed with warnings.";
    }

    /// <summary>
    /// Locks the session once the restore is done and keeps its warnings with the state row. Nothing here may turn a finished restore into a failed one.
    /// </summary>
    private async Task LockAfterRestoreAsync(string eventId, IRestoreEventStateRepository stateRepo)
    {
        try
        {
            if (_warnings is { Count: > 0 } warnings)
                await stateRepo.UpdateStateAsync(eventId, RestoreEventState.Applied, string.Join(" ", warnings));
        }
        catch (Exception ex)
        {
            _logger.LogError("The warnings of restore {EventId} could not be stored ({Failure}).", eventId, ex.GetType().Name);
        }
        try
        {
            _sessionService.Lock();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "The node could not lock itself after restore {EventId}", eventId);
            _warnings = [.. _warnings ?? [], "The node could not lock itself after the restore. Restart it."];
        }
    }

    private async Task<long?> ReadShieldThresholdAsync(Guid peerNodeId)
    {
        using var conn = _connFactory.CreateConnection();
        return await conn.QuerySingleOrDefaultAsync<long?>(
            "SELECT MAX(ignore_events_before_lamport_ts) FROM tbl_restore_replay_shield WHERE peer_node_id = @NodeId",
            new { NodeId = peerNodeId.ToString() });
    }

    // Extracted from ExecuteDownloadAndApplyAsync (pure cut-and-paste, no behavior change) so an
    // end-to-end test can drive the real V2 challenge/authenticate handshake and the whitelist
    // audience-pinning check against a real peer server, without needing to exercise the full
    // destructive restore-apply path (ApplyNetworkRestoreAsync) that normally follows it.
    // `internal` purely for that test seam — BeeMemoryBank.Integration.Tests is the only
    // InternalsVisibleTo grantee (see BeeMemoryBank.Api.csproj).
    internal async Task DownloadFromWhitelistedSeederAsync(
        string eventId,
        RestoreNetworkEventPayload payload,
        WhitelistEntry originator,
        NodeIdentity identity,
        IWhitelistRepository whitelistRepo,
        string filePath,
        CancellationToken ct = default)
    {
        // Build seeder candidate list: prefer originator (canonical source), then any other
        // whitelisted peer (distributed seeding — any peer that already accepted this restore
        // can re-serve the file). Without this fallback, a leaf node in A→B→C topology where
        // C has no direct route to A would fail even though B has the file.
        // SECURITY: each peer's URL must come from OUR whitelist (not from the event payload),
        // and the downloaded file's SHA256 is verified against payload.SnapshotHash (which is
        // signed inside the originator-signed RESTORE_NETWORK event), so a malicious seeder
        // can't substitute a different file.
        // Accept https://* unconditionally; allow http only for loopback/private LAN
        // ranges (operator's own network). Blocks an inadvertently-set whitelist URL
        // pointing at an external attacker host from being used as a signed-challenge
        // oracle. (Whitelist URLs are operator-trusted but worth validating in depth.)
        static bool IsAcceptableSeederUrl(string url)
        {
            if (!Uri.TryCreate(url, UriKind.Absolute, out var u)) return false;
            if (u.Scheme != Uri.UriSchemeHttps && u.Scheme != Uri.UriSchemeHttp) return false;
            if (Uri.CheckHostName(u.Host) == UriHostNameType.IPv4 || Uri.CheckHostName(u.Host) == UriHostNameType.IPv6)
            {
                if (IPAddress.TryParse(u.Host, out var ip))
                    return IsAllowedPrivateIp(ip);
                return false;
            }
            if (u.Scheme == Uri.UriSchemeHttps) return true;
            return string.Equals(u.Host, "localhost", StringComparison.OrdinalIgnoreCase);
        }

        var candidates = new List<(string url, BeeMemoryBank.Core.Models.WhitelistEntry peer)>();
        if (!string.IsNullOrWhiteSpace(originator.ApiAddress) && IsAcceptableSeederUrl(originator.ApiAddress))
            candidates.Add((originator.ApiAddress.TrimEnd('/'), originator));
        else if (!string.IsNullOrWhiteSpace(originator.ApiAddress))
            _logger.LogWarning("Originator URL {Url} rejected (not https or private LAN); falling back to other seeders",
                originator.ApiAddress);
        foreach (var peer in await whitelistRepo.GetAllActiveAsync())
        {
            if (peer.NodeId == identity.NodeId) continue;
            if (peer.NodeId == originator.NodeId) continue;
            // A blind node never serves a network restore (plan 3.4): it is flagged for a reseed
            // instead, and holds no restore snapshot to hand out.
            if (BlindNodeId.IsBlind(peer.NodeId)) continue;
            if (string.IsNullOrWhiteSpace(peer.ApiAddress)) continue;
            if (!IsAcceptableSeederUrl(peer.ApiAddress))
            {
                _logger.LogWarning("Peer seeder URL {Url} rejected (not https or private LAN)", peer.ApiAddress);
                continue;
            }
            candidates.Add((peer.ApiAddress.TrimEnd('/'), peer));
        }
        // Last-resort: payload.SourceUrl, with strict HTTPS+hostname check (anti-SSRF).
        if (Uri.TryCreate(payload.SourceUrl, UriKind.Absolute, out var pu)
            && pu.Scheme == Uri.UriSchemeHttps
            && Uri.CheckHostName(pu.Host) == UriHostNameType.Dns)
            candidates.Add((payload.SourceUrl.TrimEnd('/'), originator));

        if (candidates.Count == 0)
            throw new InvalidOperationException("No reachable seeders found for restore (originator unknown and no peers in whitelist with api_address).");

        using var client = _httpClientFactory.CreateClient("SyncClient");
        client.Timeout = TimeSpan.FromHours(1);

        Exception? lastError = null;
        bool downloaded = false;
        string? seederSigB64 = null;
        foreach (var (sourceUrl, seederPeer) in candidates)
        {
            try
            {
                var (resolvedUrl, originalHost) = await ResolveAndPinSeederAsync(sourceUrl, ct);

                using var challengeReq = new HttpRequestMessage(HttpMethod.Post, $"{resolvedUrl}/api/sync/challenge");
                if (!string.IsNullOrEmpty(originalHost))
                    challengeReq.Headers.Host = originalHost;
                var challengeResp = await client.SendAsync(challengeReq, ct);
                challengeResp.EnsureSuccessStatusCode();
                var challengeData = await challengeResp.Content.ReadFromJsonAsync<ChallengeDto>(JsonOpts, ct)
                    ?? throw new InvalidDataException("Invalid challenge response.");

                var challengeBytes = Convert.FromBase64String(challengeData.Challenge);
                // V2: bound to the audience node's id. /api/sync/authenticate verifies against its
                // own recorded identity and no longer accepts the unbound V1 tag, so a V1
                // signature here would simply 401.
                //
                // Unlike the two join paths, this one HAS an out-of-band anchor and uses it:
                // seederPeer is our own whitelist row for this candidate, so refuse if the peer
                // answering at this address issues a challenge for anyone else. That stops a
                // seeder from relaying a challenge fetched live from a third node and redeeming
                // our signature there.
                if (challengeData.ServerNodeId != seederPeer.NodeId)
                    throw new InvalidOperationException(
                        $"Seeder at {sourceUrl} issued a challenge for node {challengeData.ServerNodeId}, " +
                        $"but our whitelist pins it to {seederPeer.NodeId}. Refusing to sign.");

                var domainTag = "BMB-CHALLENGE-V2\0"u8.ToArray();
                var challengePayload = domainTag
                    .Concat(seederPeer.NodeId.ToByteArray())
                    .Concat(challengeBytes)
                    .ToArray();
                var signature = NodeIdentityVault.SignWithIdentityOrGetDekRetry(
                    identity,
                    () =>
                    {
                        using var idScope = _scopeFactory.CreateScope();
                        return idScope.ServiceProvider.GetRequiredService<INodeIdentityRepository>().GetAsync().GetAwaiter().GetResult();
                    },
                    () => _sessionService.GetMasterDek(),
                    getExternalSeed: null,
                    challengePayload);

                // What this node declares and advertises (docs/design/step-a-spec.md 5.1, 5.6): an activated peer accepts
                // protocol 4, or 3 with the envelope capability.
                int declared;
                using (var policyScope = _scopeFactory.CreateScope())
                    declared = policyScope.ServiceProvider.GetService<BeeMemoryBank.Sync.Metadata.ISyncProtocolPolicy>()?.Declared
                               ?? SyncProtocolVersion.Current;
                using var authReq = new HttpRequestMessage(HttpMethod.Post, $"{resolvedUrl}/api/sync/authenticate")
                {
                    Content = JsonContent.Create(new
                    {
                        NodeId = identity.NodeId,
                        ChallengeB64 = challengeData.Challenge,
                        SignatureB64 = Convert.ToBase64String(signature),
                        ProtocolVersion = declared,
                        Capabilities = BeeMemoryBank.Sync.Metadata.MetadataCapabilities.Advertised,
                        AppVersion = BeeMemoryBank.Sync.Metadata.BuildVersion.Current,
                    })
                };
                if (!string.IsNullOrEmpty(originalHost))
                    authReq.Headers.Host = originalHost;
                var authResp = await client.SendAsync(authReq, ct);
                authResp.EnsureSuccessStatusCode();
                var authData = await authResp.Content.ReadFromJsonAsync<AuthTokenDto>(JsonOpts, ct)
                    ?? throw new InvalidDataException("Invalid authenticate response.");

                using var req = new HttpRequestMessage(HttpMethod.Get, $"{resolvedUrl}/api/snapshots/restore/{eventId}/file");
                req.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", authData.Token);
                if (!string.IsNullOrEmpty(originalHost))
                    req.Headers.Host = originalHost;

                using var resp = await client.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
                resp.EnsureSuccessStatusCode();

                seederSigB64 = resp.Headers.TryGetValues("X-BMB-Snapshot-Signature", out var sigVals)
                    ? sigVals.FirstOrDefault() : null;

                await using (var fs = new FileStream(filePath, FileMode.Create, FileAccess.Write, FileShare.None))
                {
                    var maxDownload = payload.FileSizeBytes + 1_048_576;
                    var cappedStream = new CappedStream(await resp.Content.ReadAsStreamAsync(ct), maxDownload);
                    await cappedStream.CopyToAsync(fs, ct);
                }

                downloaded = true;
                _logger.LogInformation("Downloaded restore snapshot from seeder {Display} ({Url}) for event {EventId}",
                    seederPeer.DisplayName, sourceUrl, eventId);
                break;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;   // the work was cancelled: not "this seeder failed, try the next"
            }
            catch (Exception ex)
            {
                lastError = ex;
                _logger.LogWarning(ex, "Seeder {Url} failed; trying next", sourceUrl);
            }
        }

        if (!downloaded)
            throw new InvalidOperationException(
                $"All {candidates.Count} candidate seeders failed for restore. Last error: {(lastError is null ? "none" : Say(lastError))}", lastError);

        // Note: the X-BMB-Snapshot-Signature header is signed by the SEEDER's own key (see
        // SnapshotEndpoints.cs:289), but distributed seeding means the seeder may not be the
        // originator. Verifying against the seeder's pubkey would require trusting that any
        // whitelisted peer can swap files (defeats defense-in-depth). The originator-signed
        // payload.SnapshotHash check in ExecuteDownloadAndApplyAsync is the canonical integrity
        // proof: it's signed inside the RESTORE_NETWORK event by the originator and binds the
        // file bytes to that immutable signature. The seeder-key signature is therefore redundant
        // and we drop the check — keeping it would require either trusting the seeder
        // unconditionally (security regression) OR distributing originator-signed signatures
        // through every relay hop (extra complexity for no gain over hash verify).
    }

    private static async Task<string> ComputeHashAsync(string path, CancellationToken ct = default)
    {
        await using var stream = File.OpenRead(path);
        var hash = await SHA256.HashDataAsync(stream, ct);
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    private static bool IsAllowedPrivateIp(IPAddress ip)
    {
        if (ip.IsIPv4MappedToIPv6)
            ip = IPAddress.Parse(ip.ToString());

        var bytes = ip.GetAddressBytes();

        if (bytes.Length == 4)
        {
            if (bytes[0] == 169 && bytes[1] == 254) return false;
            if (bytes[0] == 100 && (bytes[1] & 0xC0) == 0x40) return false;
            if (bytes[0] == 0) return false;

            if (IPAddress.IsLoopback(ip)) return true;
            if (bytes[0] == 10) return true;
            if (bytes[0] == 172 && bytes[1] >= 16 && bytes[1] <= 31) return true;
            if (bytes[0] == 192 && bytes[1] == 168) return true;
            return false;
        }

        if (IPAddress.IsLoopback(ip)) return true;
        if (ip.IsIPv6SiteLocal || ip.IsIPv6LinkLocal) return true;
        if (bytes.Length == 16 && (bytes[0] & 0xFE) == 0xFC) return true;
        return false;
    }

    private static bool IsAcceptableResolvedIp(IPAddress ip)
    {
        if (ip.IsIPv4MappedToIPv6)
            ip = IPAddress.Parse(ip.ToString());

        var bytes = ip.GetAddressBytes();

        if (bytes.Length == 4)
        {
            if (bytes[0] == 169 && bytes[1] == 254) return false;
            if (bytes[0] == 100 && (bytes[1] & 0xC0) == 0x40) return false;
            if (bytes[0] == 0) return false;
        }
        else if (bytes.Length == 16)
        {
            if (IPAddress.IsLoopback(ip)) return false;
            if (ip.IsIPv6LinkLocal) return false;
            if (ip.IsIPv6SiteLocal) return false;
            if ((bytes[0] & 0xFE) == 0xFC) return false; // fc00::/7 ULA
            if (bytes[0] == 0xFE && (bytes[1] & 0xC0) == 0x80) return false; // fe80::/10 link-local fallback
            // ::ffff:X.Y.Z.W mapped IPv4 (handled by IsIPv4MappedToIPv6 branch above; defensive)
        }

        return true;
    }

    private static async Task<(string resolvedUrl, string originalHost)> ResolveAndPinSeederAsync(string url, CancellationToken ct = default)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var u))
            throw new InvalidOperationException($"Invalid seeder URL: {url}");

        var host = u.Host;

        if (IPAddress.TryParse(host, out _))
            return (url, host);

        IPAddress[] addresses;
        try
        {
            addresses = await Dns.GetHostAddressesAsync(host, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException("DNS resolution failed for the name of a seeder.", ex);
        }

        foreach (var addr in addresses)
        {
            if (IsAcceptableResolvedIp(addr))
            {
                var builder = new UriBuilder(u);
                var addrStr = addr.ToString();
                builder.Host = addrStr.Contains(':') ? $"[{addrStr}]" : addrStr;
                // TrimEnd('/'): Uri.ToString() normalizes "https://host:5300" to end in a slash,
                // and every caller appends "/api/sync/..." to what we return — producing
                // "https://1.2.3.4:5300//api/sync/challenge", which ASP.NET routing 404s. The
                // literal-IP branch above returns the caller's own string untouched, so only
                // hostname seeders (mDNS/.local, Tailscale MagicDNS, dynamic DNS, any real domain)
                // hit this path — which is why it went unnoticed: tests use loopback IPs.
                return (builder.Uri.ToString().TrimEnd('/'), host);
            }
        }

        throw new InvalidOperationException($"No acceptable IP addresses resolved for seeder host {host}");
    }

    private sealed class CappedStream : Stream
    {
        private readonly Stream _inner;
        private readonly long _maxBytes;
        private long _totalRead;

        public CappedStream(Stream inner, long maxBytes) { _inner = inner; _maxBytes = maxBytes; }
        public override bool CanRead => _inner.CanRead;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => _totalRead; set => throw new NotSupportedException(); }
        public override void Flush() => _inner.Flush();
        public override int Read(byte[] buffer, int offset, int count)
        {
            var read = _inner.Read(buffer, offset, count);
            _totalRead += read;
            if (_totalRead > _maxBytes) throw new InvalidOperationException("Download exceeded size cap");
            return read;
        }
        public override async Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken ct)
        {
            var read = await _inner.ReadAsync(buffer, offset, count, ct);
            _totalRead += read;
            if (_totalRead > _maxBytes) throw new InvalidOperationException("Download exceeded size cap");
            return read;
        }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private async Task<int> IncrementHashFailCountAsync(string eventId)
    {
        using var conn = _connFactory.CreateConnection();
        var current = await conn.QuerySingleOrDefaultAsync<int?>(
            "SELECT hash_fail_count FROM tbl_restore_event_state WHERE event_id = @EventId",
            new { EventId = eventId });
        var newCount = (current ?? 0) + 1;
        await conn.ExecuteAsync(
            "UPDATE tbl_restore_event_state SET hash_fail_count = @Count WHERE event_id = @EventId",
            new { Count = newCount, EventId = eventId });
        return newCount;
    }

    private async Task ResetHashFailCountAsync(string eventId)
    {
        using var conn = _connFactory.CreateConnection();
        await conn.ExecuteAsync(
            "UPDATE tbl_restore_event_state SET hash_fail_count = 0 WHERE event_id = @EventId",
            new { EventId = eventId });
    }

    private sealed record ChallengeDto(string Challenge, Guid ServerNodeId);
    private sealed record AuthTokenDto(string Token);
}
