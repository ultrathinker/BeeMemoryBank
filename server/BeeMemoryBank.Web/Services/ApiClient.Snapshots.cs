using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using BeeMemoryBank.Web.Models;
using BeeMemoryBank.Core.Models;
using BeeMemoryBank.Core.Services;

namespace BeeMemoryBank.Web.Services;

public partial class ApiClient
{
    // ─── Software updates ───────────────────────────────────────────────────────

    public async Task<string?> GetServerVersionAsync()
    {
        try
        {
            var el = await http.GetFromJsonAsync<JsonElement>("/api/version", JsonOpts);
            return el.TryGetProperty("version", out var v) ? v.GetString() : null;
        }
        catch { return null; }
    }

    /// <summary>What the node says about the copy of the database it takes before an update; null when it could not be asked.</summary>
    public async Task<PreUpdateCopyStateDto?> GetPreUpdateCopyAsync()
    {
        try { return await http.GetFromJsonAsync<PreUpdateCopyStateDto>("/api/node/pre-update-copy", JsonOpts); }
        catch (Exception ex) when (ex is HttpRequestException or JsonException) { return null; }
    }

    public async Task<bool> DismissPreUpdateCopyNoticeAsync()
    {
        var resp = await http.PostAsync("/api/node/pre-update-copy/dismiss", content: null);
        return resp.IsSuccessStatusCode;
    }

    public async Task<List<SnapshotDto>?> GetSnapshotsAsync() =>
        await http.GetFromJsonAsync<List<SnapshotDto>>("/api/snapshots", JsonOpts);

    public async Task<SnapshotDto?> CreateSnapshotAsync()
    {
        var resp = await http.PostAsync("/api/snapshots", null);
        if (!resp.IsSuccessStatusCode) return null;
        return await resp.Content.ReadFromJsonAsync<SnapshotDto>(JsonOpts);
    }

    public async Task<SnapshotUploadDto?> UploadSnapshotAsync(Stream stream, string fileName, CancellationToken ct = default)
    {
        using var content = new MultipartFormDataContent();
        using var streamContent = new StreamContent(stream);
        content.Add(streamContent, "file", fileName);
        var resp = await http.PostAsync("/api/snapshots/upload", content, ct);
        if (!resp.IsSuccessStatusCode) return null;
        return await resp.Content.ReadFromJsonAsync<SnapshotUploadDto>(JsonOpts, ct);
    }

    /// <summary>
    /// Starts a restore of the whole network from a snapshot of this node, by file name. The master password
    /// is re-checked by the API; on failure the error is the API's own sentence, not its JSON.
    /// </summary>
    public async Task<(bool ok, string? eventId, string? error)> InitiateNetworkRestoreAsync(string fileName, string masterPassword)
    {
        var resp = await http.PostAsJsonAsync("/api/snapshots/restore-network", new {
            SnapshotFileId = Guid.Empty,
            Mode = "NetworkWide",
            ForeignMasterPassword = (string?)null,
            MasterPassword = masterPassword,
            FileName = fileName
        }, JsonOpts);
        if (!resp.IsSuccessStatusCode)
            return (false, null, ErrorTextOf(await resp.Content.ReadAsStringAsync()) ?? "Failed to initiate network restore");
        var body = await resp.Content.ReadFromJsonAsync<JsonElement>(JsonOpts);
        return (true, body.GetProperty("eventId").GetString(), null);
    }

    // The "error" of an API error body ({"error":"..."}), or the body itself when it is plain text.
    private static string? ErrorTextOf(string body)
    {
        if (string.IsNullOrWhiteSpace(body)) return null;
        try
        {
            using var doc = JsonDocument.Parse(body);
            if (doc.RootElement.ValueKind == JsonValueKind.Object
                && doc.RootElement.TryGetProperty("error", out var e) && e.ValueKind == JsonValueKind.String)
                return e.GetString();
            if (doc.RootElement.ValueKind == JsonValueKind.String)
                return doc.RootElement.GetString();
        }
        catch (JsonException) { }
        return body;
    }

    public async Task<RestoreProgressDto?> GetRestoreProgressAsync()
    {
        // The sign-in page asks this: a node that does not listen yet, or does not answer, has no progress to tell.
        try
        {
            var resp = await http.GetAsync("/api/snapshots/restore/progress");
            if (!resp.IsSuccessStatusCode) return null;
            return await resp.Content.ReadFromJsonAsync<RestoreProgressDto>(JsonOpts);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException)
        {
            return null;
        }
    }

    public async Task<(bool Ok, bool WrongPassword)> ContinueRestoreWithoutBackupAsync(Guid eventId, string masterPassword)
    {
        var resp = await http.PostAsJsonAsync("/api/snapshots/restore/continue-without-backup",
            new { EventId = eventId, MasterPassword = masterPassword }, JsonOpts);
        return (resp.IsSuccessStatusCode, resp.StatusCode == System.Net.HttpStatusCode.Unauthorized);
    }

    public async Task<bool> CancelRestoreAsync(string eventId)
    {
        var resp = await http.PostAsync($"/api/snapshots/restore/cancel?eventId={Uri.EscapeDataString(eventId)}", null);
        return resp.IsSuccessStatusCode;
    }

    public async Task<bool> DeleteSnapshotAsync(string fileName)
    {
        var resp = await http.DeleteAsync(
            $"/api/snapshots/{Uri.EscapeDataString(fileName)}");
        return resp.IsSuccessStatusCode;
    }

    public async Task<HttpResponseMessage?> DownloadSnapshotAsync(string fileName)
    {
        try
        {
            return await http.GetAsync(
                $"/api/snapshots/{Uri.EscapeDataString(fileName)}/download",
                HttpCompletionOption.ResponseHeadersRead);
        }
        catch { return null; }
    }

    /// <param name="mode">What the restore does to this node's identity: see <see cref="RestoreModes"/>.</param>
    public async Task<(bool ok, string? error, string? backupFileName, IReadOnlyList<string> warnings)> RestoreSnapshotAsync(
        string fileName, string masterPassword, bool createBackupFirst = true, string mode = RestoreModes.Standalone)
    {
        var resp = await http.PostAsync("/api/snapshots/restore",
            Body(new { fileName, masterPassword, createBackupFirst, mode }));
        if (resp.IsSuccessStatusCode)
        {
            var body = await resp.Content.ReadFromJsonAsync<JsonElement>(JsonOpts);
            var backup = body.TryGetProperty("backupFileName", out var bp) ? bp.GetString() : null;
            var warnings = body.TryGetProperty("warnings", out var w) && w.ValueKind == JsonValueKind.Array
                ? w.EnumerateArray().Select(item => item.GetString() ?? "").Where(item => item.Length > 0).ToList()
                : [];
            return (true, null, backup, warnings);
        }
        var errBody = await resp.Content.ReadAsStringAsync();
        string error;
        try
        {
            var doc = JsonDocument.Parse(errBody);
            error = doc.RootElement.GetProperty("error").GetString() ?? "Restore failed";
        }
        catch { error = "Restore failed"; }
        return (false, error, null, []);
    }

    // ─── DEK Rotation ─────────────────────────────────────────────────────────

    public async Task<DekRotationProgressDto?> GetDekRotationProgressAsync()
    {
        // The sign-in page asks this: a node that does not listen yet, or does not answer, has no progress to tell.
        try
        {
            var resp = await http.GetAsync("/api/dek-rotation/progress");
            if (!resp.IsSuccessStatusCode) return null;
            return await resp.Content.ReadFromJsonAsync<DekRotationProgressDto>(JsonOpts);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException)
        {
            return null;
        }
    }

    public async Task<(bool Ok, string? CommitEventId, string? Error)> ProposeDekRotationAsync(string masterPassword)
    {
        var resp = await http.PostAsync("/api/dek-rotation/propose",
            Body(new { masterPassword }));
        if (resp.IsSuccessStatusCode)
        {
            var body = await resp.Content.ReadFromJsonAsync<JsonElement>(JsonOpts);
            var commitId = body.TryGetProperty("commitEventId", out var cid) ? cid.GetString() : null;
            return (true, commitId, null);
        }
        var errBody = await resp.Content.ReadAsStringAsync();
        string error;
        try
        {
            var doc = JsonDocument.Parse(errBody);
            error = doc.RootElement.GetProperty("error").GetString() ?? "DEK rotation propose failed";
        }
        catch { error = "DEK rotation propose failed"; }
        return (false, null, error);
    }

    public async Task<(bool Ok, string? Error)> AcceptDekRotationAsync(string commitEventId, string masterPassword)
    {
        var resp = await http.PostAsync("/api/dek-rotation/accept",
            Body(new { commitEventId, masterPassword }));
        if (resp.IsSuccessStatusCode) return (true, null);
        var errBody = await resp.Content.ReadAsStringAsync();
        string error;
        try
        {
            var doc = JsonDocument.Parse(errBody);
            error = doc.RootElement.GetProperty("error").GetString() ?? "DEK rotation accept failed";
        }
        catch { error = "DEK rotation accept failed"; }
        return (false, error);
    }

    public async Task<NodeIdentityKeyDto?> GetNodeIdentityKeyAsync()
    {
        try
        {
            return await http.GetFromJsonAsync<NodeIdentityKeyDto>("/api/node/identity", JsonOpts);
        }
        catch { return null; }
    }

    /// <summary>The re-key (release 2.12, plan WS-D): the new fingerprint, or the API's refusal sentence.</summary>
    public async Task<(bool Ok, string? Fingerprint, string? Error)> RekeyNodeAsync(string? reason)
    {
        var resp = await http.PostAsJsonAsync("/api/node/identity/rekey", new { reason });
        var body = await resp.Content.ReadAsStringAsync();
        try
        {
            var doc = JsonDocument.Parse(body);
            if (resp.IsSuccessStatusCode)
                return (true, doc.RootElement.TryGetProperty("fingerprint", out var f) ? f.GetString() : null, null);
            return (false, null, doc.RootElement.GetProperty("error").GetString() ?? "The node could not get a new identity key");
        }
        catch { return (false, null, "The node could not get a new identity key"); }
    }

    /// <summary>Acknowledges the retired-key attention mark of a node.</summary>
    public async Task<(bool Ok, string? Error)> AcknowledgeRetiredKeyAttentionAsync(Guid nodeId)
    {
        var resp = await http.PostAsync($"/api/node/identity/attention/{nodeId:D}/acknowledge", null);
        if (resp.IsSuccessStatusCode) return (true, null);
        try
        {
            var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync());
            return (false, doc.RootElement.GetProperty("error").GetString() ?? "It could not be acknowledged");
        }
        catch { return (false, "It could not be acknowledged"); }
    }

    /// <summary>Acknowledges the "somebody signs as this node" mark.</summary>
    public async Task<(bool Ok, string? Error)> AcknowledgeSignedAsThisNodeAsync()
    {
        var resp = await http.PostAsync("/api/node/identity/signed-as-this-node/acknowledge", null);
        if (resp.IsSuccessStatusCode) return (true, null);
        try
        {
            var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync());
            return (false, doc.RootElement.GetProperty("error").GetString() ?? "It could not be acknowledged");
        }
        catch { return (false, "It could not be acknowledged"); }
    }

    /// <summary>Settles another node's identity conflict: <paramref name="rotationEventId"/> names the rotation whose key is the right one.</summary>
    public async Task<(bool Ok, string? Error)> ConfirmNodeKeyAsync(Guid nodeId, Guid rotationEventId)
    {
        var resp = await http.PostAsJsonAsync($"/api/node/identity/conflicts/{nodeId:D}/confirm", new { rotationEventId });
        if (resp.IsSuccessStatusCode) return (true, null);
        try
        {
            var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync());
            return (false, doc.RootElement.GetProperty("error").GetString() ?? "The conflict could not be settled");
        }
        catch { return (false, "The conflict could not be settled"); }
    }

    public async Task<DekBridgeDto?> GetDekBridgeAsync()
    {
        try
        {
            return await http.GetFromJsonAsync<DekBridgeDto>("/api/dek-rotation/bridge", JsonOpts);
        }
        catch { return null; }
    }

    public async Task<(bool Ok, int DoorsRemoved, string? Error)> RemoveDekBridgeAsync()
    {
        var resp = await http.PostAsync("/api/dek-rotation/bridge/remove", null);
        var body = await resp.Content.ReadAsStringAsync();
        try
        {
            var doc = JsonDocument.Parse(body);
            if (resp.IsSuccessStatusCode)
                return (true, doc.RootElement.TryGetProperty("doorsRemoved", out var n) ? n.GetInt32() : 0, null);
            return (false, 0, doc.RootElement.GetProperty("error").GetString() ?? "The bridge could not be removed");
        }
        catch { return (false, 0, "The bridge could not be removed"); }
    }

    public async Task<(bool Ok, string? Error)> CancelDekRotationAsync(string eventId)
    {
        var resp = await http.PostAsync($"/api/dek-rotation/cancel/{Uri.EscapeDataString(eventId)}", null);
        if (resp.IsSuccessStatusCode) return (true, null);
        var errBody = await resp.Content.ReadAsStringAsync();
        string error;
        try
        {
            var doc = JsonDocument.Parse(errBody);
            error = doc.RootElement.GetProperty("error").GetString() ?? "DEK rotation cancel failed";
        }
        catch { error = "DEK rotation cancel failed"; }
        return (false, error);
    }

    public async Task<List<PeerPendingDekRotationDto>?> GetPeerPendingDekRotationsAsync()
    {
        try
        {
            return await http.GetFromJsonAsync<List<PeerPendingDekRotationDto>>("/api/dek-rotation/peer-pending", JsonOpts);
        }
        catch { return null; }
    }

    public async Task<(bool Ok, string? Error)> PeerAcceptDekRotationAsync(string eventId)
    {
        var resp = await http.PostAsync($"/api/dek-rotation/peer-accept/{Uri.EscapeDataString(eventId)}", null);
        if (resp.IsSuccessStatusCode) return (true, null);
        var errBody = await resp.Content.ReadAsStringAsync();
        string error;
        try
        {
            var doc = JsonDocument.Parse(errBody);
            error = doc.RootElement.GetProperty("error").GetString() ?? "Peer accept failed";
        }
        catch { error = "Peer accept failed"; }
        return (false, error);
    }

    public async Task<(bool Ok, string? Error)> PeerRejectDekRotationAsync(string eventId)
    {
        var resp = await http.PostAsync($"/api/dek-rotation/peer-reject/{Uri.EscapeDataString(eventId)}", null);
        if (resp.IsSuccessStatusCode) return (true, null);
        var errBody = await resp.Content.ReadAsStringAsync();
        string error;
        try
        {
            var doc = JsonDocument.Parse(errBody);
            error = doc.RootElement.GetProperty("error").GetString() ?? "Peer reject failed";
        }
        catch { error = "Peer reject failed"; }
        return (false, error);
    }

    // ─── Activity ─────────────────────────────────────────────────────────────

    public async Task<CompactionPreviewDto?> GetCompactionPreviewAsync()
    {
        try
        {
            return await http.GetFromJsonAsync<CompactionPreviewDto>("/api/admin/compact/preview", JsonOpts);
        }
        catch { return null; }
    }

    public async Task<(bool Ok, string? Error, CompactionResultDto? Result)> CompactAsync(long? explicitCp = null, string reason = "manual")
    {
        var resp = await http.PostAsJsonAsync("/api/admin/compact",
            new { explicitCp, reason }, JsonOpts);
        if (resp.IsSuccessStatusCode)
        {
            var result = await resp.Content.ReadFromJsonAsync<CompactionResultDto>(JsonOpts);
            return (true, null, result);
        }
        var err = await resp.Content.ReadAsStringAsync();
        return (false, err, null);
    }

    public async Task<List<SnapshotCheckpointDto>?> GetSnapshotCheckpointsAsync()
    {
        try
        {
            return await http.GetFromJsonAsync<List<SnapshotCheckpointDto>>("/api/admin/compact/checkpoints", JsonOpts);
        }
        catch { return null; }
    }
}

/// <summary>The answer of <c>/api/node/pre-update-copy</c>: a copy that was not made, and the newest one that was.</summary>
public sealed record PreUpdateCopyStateDto(PreUpdateCopyFailureDto? Failure, PreUpdateCopyInfoDto? Last);

public sealed record PreUpdateCopyFailureDto(string Version, string Reason, DateTime AtUtc, bool Dismissed);

public sealed record PreUpdateCopyInfoDto(string Path, DateTime TakenAtUtc, int FromSchema, int ToSchema, string FromVersion, string ToVersion);
