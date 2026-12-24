using System.Net.Http.Headers;
using System.Runtime.ExceptionServices;
using System.Net.Http.Json;
using System.Net;
using System.Text.Json;
using BeeMemoryBank.Core.Interfaces;
using BeeMemoryBank.Core.Models;
using BeeMemoryBank.Crypto;
using BeeMemoryBank.Storage.Sqlite;
using BeeMemoryBank.Sync.Metadata;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace BeeMemoryBank.Sync.Blind;

/// <summary>
/// Pull-only sync for a blind phone (the protocol its host declares: 3, or 4 once it has activated Step A). It deliberately has no push path: the phone has no
/// authoring services and only advances its receive cursor after EventApplier accepts an event.
/// </summary>
public sealed class BlindPhonePullClient(
    IServiceScopeFactory scopes, INodeAuthSigner signer, ILogger<BlindPhonePullClient> logger) : IBlindPhonePullClient
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    /// <summary>
    /// Called after each batch of work: a stored blob, every <see cref="BatchEvents"/> applied events, the end of the page. Only at the end of the page is what was done on disk
    /// (a power cut may undo the newest of it before that). The host that keeps count of what the phone holds learns from it that the folders grew by more than the bytes that came in.
    /// An init property, not a constructor parameter: the heads' constructors do not change.
    /// </summary>
    public Action? AfterBatch { get; init; }

    /// <summary>How many applied events make a batch.</summary>
    public const int BatchEvents = 100;

    public async Task SyncOnceAsync(HttpClient http, BlindCallCode target, CancellationToken ct)
    {
        using var scope = scopes.CreateScope();
        var services = scope.ServiceProvider;
        var identity = await services.GetRequiredService<INodeIdentityRepository>().GetAsync()
            ?? throw new BlindSentenceException("The blind phone identity has not been recorded.");
        if (identity.Ed25519PrivateKeyV != NodeIdentityCrypto.ExternalKeyVersion)
            throw new BlindSentenceException("The blind phone requires its v=2 external-key identity before sync.");

        var declared = services.GetService<ISyncProtocolPolicy>()?.Declared;
        var token = await PeerAuthenticator.AuthenticateAsync(signer, http, target.Address, identity, target.NodeId, ct, declared);
        var positions = services.GetRequiredService<ISyncPositionRepository>();
        var position = await positions.GetAsync(target.NodeId);
        var after = position?.LastSequenceNum ?? 0;
        var events = await PullAsync(http, target.Address, token, after, ct);
        var applier = services.GetRequiredService<EventApplier>();
        // What the page writes is put on disk once, before the cursor moves over it (batch.Persist).
        using var batch = applier.BeginReceiveBatch();
        using (ReceiveBatch.Defer())
            await BlobTransport.FetchForAsync(http, target.Address, token, events,
                services.GetRequiredService<IBlobRepository>(), logger, ct, AfterBatch);

        var eventLog = services.GetRequiredService<IEventLogRepository>();
        var quarantine = services.GetRequiredService<ISyncQuarantineRepository>();
        var last = after;
        var applied = 0;
        OperationCanceledException? stopped = null;
        foreach (var evt in events)
        {
            // A caller may stop the worker: leave between two events, with
            // the cursor where the last applied one put it.
            if (ct.IsCancellationRequested)
            {
                stopped = new OperationCanceledException(ct);
                break;
            }

            if (evt.NodeId == identity.NodeId && await IsProvenOwnAsync(eventLog, identity, evt))
            {
                last = evt.SequenceNum;
                continue;
            }

            try
            {
                // The relay applier stores a sealed event as received (never opens it) with the node it came from and its number in that
                // node's log: what the baseline's trimming goes by (docs/design/step-a-spec.md 13.2, 13.3).
                await applier.ApplyAsync(evt, new ApplyContext(ReceivedFrom: target.NodeId, ReceivedSeq: evt.SequenceNum));
                await SyncEventQuarantine.ClearFailureAsync(quarantine, evt.EventId);
                last = evt.SequenceNum;
                if (++applied % BatchEvents == 0) AfterBatch?.Invoke();
            }
            catch (OperationCanceledException ex)
            {
                // A stop says nothing about the event: counting it as a failure would walk a valid event
                // towards quarantine, and the cursor would then skip it for good.
                stopped = ex;
                break;
            }
            catch (Exception ex)
            {
                if (await SyncEventQuarantine.RecordFailureAsync(quarantine, evt.EventId, evt.EventType, evt.NodeId, ex))
                {
                    logger.LogError(ex, "Blind phone quarantined event {EventId}; advancing receive cursor.", evt.EventId);
                    last = evt.SequenceNum;
                    continue;
                }
                logger.LogWarning(ex, "Blind phone stopped at event {EventId}; it will retry from the same cursor.", evt.EventId);
                break;
            }
        }

        batch.Persist();
        await positions.UpsertAsync(new SyncPosition
        {
            RemoteNodeId = target.NodeId,
            LastSequenceNum = last,
            UpdatedAt = DateTime.UtcNow
        });
        AfterBatch?.Invoke(); // the page: what it applied is on disk and the cursor is written
        if (stopped is not null) ExceptionDispatchInfo.Capture(stopped).Throw();
        await ReportPositionAsync(http, target.Address, token, last, declared ?? SyncProtocolVersion.Current, ct);
    }

    /// <inheritdoc />
    public async Task ReportPausedAsync(HttpClient http, BlindCallCode target, BlindPause pause, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(pause);
        using var scope = scopes.CreateScope();
        var services = scope.ServiceProvider;
        var identity = await services.GetRequiredService<INodeIdentityRepository>().GetAsync()
            ?? throw new BlindSentenceException("The blind phone identity has not been recorded.");
        if (identity.Ed25519PrivateKeyV != NodeIdentityCrypto.ExternalKeyVersion)
            throw new BlindSentenceException("The blind phone requires its v=2 external-key identity before it reports.");

        var declared = services.GetService<ISyncProtocolPolicy>()?.Declared;
        var token = await PeerAuthenticator.AuthenticateAsync(signer, http, target.Address, identity, target.NodeId, ct, declared);
        var position = await services.GetRequiredService<ISyncPositionRepository>().GetAsync(target.NodeId);
        using var request = new HttpRequestMessage(HttpMethod.Post,
            ReportUrl(target.Address, position?.LastSequenceNum ?? 0, declared ?? SyncProtocolVersion.Current, pause));
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        using var response = await http.SendAsync(request, ct);
        response.EnsureSuccessStatusCode();
    }

    /// <summary>The position report's address; with <paramref name="pause"/> it carries the two additive fields (the reason, and when it ends if that is known).</summary>
    internal static string ReportUrl(string address, long sequence, int declaredProtocol, BlindPause? pause)
    {
        var url = $"{address.TrimEnd('/')}/api/sync/report-position?sequence={sequence}&protocolVersion={declaredProtocol}" +
                  $"&capabilities={Uri.EscapeDataString(string.Join(",", MetadataCapabilities.Advertised))}" +
                  $"&appVersion={Uri.EscapeDataString(BuildVersion.Current)}";
        if (pause is null) return url;
        url += $"&paused={Uri.EscapeDataString(pause.Reason)}";
        if (pause.Until is { } until)
            url += $"&pausedUntil={Uri.EscapeDataString(until.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", System.Globalization.CultureInfo.InvariantCulture))}";
        return url;
    }

    private static async Task<List<SyncEvent>> PullAsync(HttpClient http, string address, string token, long after, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get,
            $"{address.TrimEnd('/')}/api/sync/events?afterSequence={after}");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        using var response = await http.SendAsync(request, ct);
        if (response.StatusCode == HttpStatusCode.Gone)
        {
            // Whatever the body says is the other side's text: not taken over (it would reach the phone's screens and log).
            throw new SnapshotRequiredException(address, after, 0, "The remote node compacted this phone's receive position.",
                SnapshotRequiredException.SequenceTooOldCode, headReported: false);
        }
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<List<SyncEvent>>(Json, ct) ?? [];
    }

    private static async Task<bool> IsProvenOwnAsync(IEventLogRepository log, NodeIdentity identity, SyncEvent evt) =>
        await log.ExistsAsync(evt.EventId) || (identity.Ed25519PublicKey is { Length: > 0 }
            // A blind copy never re-keys (plan WS-D D5): its own echo is its current key (the helper's current-key check).
            && NodeEventVerifier.SignatureVerifies(identity.Ed25519PublicKey, EventSignature.BuildPayload(evt), evt.Signature));

    private async Task ReportPositionAsync(HttpClient http, string address, string token, long sequence, int declaredProtocol, CancellationToken ct)
    {
        try
        {
            // What this copy declares and advertises (docs/design/step-a-spec.md 5.1): a node that has activated Step A refuses a peer that says less.
            using var request = new HttpRequestMessage(HttpMethod.Post, ReportUrl(address, sequence, declaredProtocol, pause: null));
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            using var response = await http.SendAsync(request, ct);
            response.EnsureSuccessStatusCode();
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Blind phone could not report receive position to {Address}", address);
        }
    }
}
