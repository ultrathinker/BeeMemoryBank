using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using BeeMemoryBank.Web.Models;
using BeeMemoryBank.Core.Models;
using BeeMemoryBank.Core.Services;

namespace BeeMemoryBank.Web.Services;

public partial class ApiClient
{
    // ─── Keys ─────────────────────────────────────────────────────────────────

    /// <summary>
    /// Changes THIS node's master password and returns what the API says actually happened.
    ///
    /// <para>Named "Master" rather than plain "ChangePassword" so it is not confused with the
    /// per-user password routes under /api/users, which live in the same file and mean something
    /// entirely different. It returns the message, not a bare bool, because the message is the
    /// point: key slots are node-local, so a successful change leaves every peer still accepting
    /// the old password — including at its own join endpoint — and the API names how many.</para>
    /// </summary>
    public async Task<(bool Ok, string? Message)> ChangeMasterPasswordAsync(string oldPassword, string newPassword, string passwordHint)
    {
        var resp = await http.PostAsync("/api/keys/change-password",
            Body(new { oldPassword, newPassword, passwordHint }));
        if (!resp.IsSuccessStatusCode)
            return (false, null);

        try
        {
            var body = await resp.Content.ReadFromJsonAsync<ChangeMasterPasswordDto>(JsonOpts);
            return (true, body?.Message);
        }
        catch
        {
            // Changed successfully but the body did not parse. Do not turn a password change that
            // actually happened into a reported failure over a response shape.
            return (true, null);
        }
    }

    // ─── Whitelist (sync nodes) ───────────────────────────────────────────────

    /// <summary>Promote or demote a peer. Every joined node starts as a superadmin.</summary>
    public async Task<(bool Ok, string? Error)> SetPeerSuperadminAsync(Guid nodeId, bool isSuperadmin)
    {
        var resp = await http.PutAsJsonAsync($"/api/whitelist/{nodeId}/superadmin",
            new { isSuperadmin });
        return resp.IsSuccessStatusCode ? (true, null) : (false, await ReadErrorAsync(resp));
    }

    public async Task<(bool Ok, string? Error)> SetPeerOwnershipAsync(Guid nodeId, string ownership, Guid? ownerPersonId = null)
    {
        var resp = await http.PutAsJsonAsync($"/api/whitelist/{nodeId}/ownership",
            new { ownership, ownerPersonId });
        return resp.IsSuccessStatusCode ? (true, null) : (false, await ReadErrorAsync(resp));
    }

    public async Task<(bool Ok, int Updated, IReadOnlyList<(Guid NodeId, string Reason)> Skipped, string? Error)> ReviewOwnershipAsync(
        bool confirmAll = true,
        IReadOnlyList<(Guid NodeId, string Ownership, Guid? OwnerPersonId)>? items = null)
    {
        var body = new
        {
            confirmAll,
            items = items?.Select(i => new { nodeId = i.NodeId, ownership = i.Ownership, ownerPersonId = i.OwnerPersonId }).ToList()
        };
        var resp = await http.PostAsJsonAsync("/api/whitelist/review-ownership", body);
        if (!resp.IsSuccessStatusCode)
            return (false, 0, [], await ReadErrorAsync(resp));
        try
        {
            using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync());
            var count = doc.RootElement.TryGetProperty("updated", out var u) && u.TryGetInt32(out var c) ? c : 0;
            var skipped = new List<(Guid, string)>();
            if (doc.RootElement.TryGetProperty("skipped", out var s) && s.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in s.EnumerateArray())
                {
                    var nodeId = item.TryGetProperty("nodeId", out var nid) && nid.TryGetGuid(out var g) ? g : Guid.Empty;
                    var reason = item.TryGetProperty("reason", out var r) ? r.GetString() ?? "" : "";
                    skipped.Add((nodeId, reason));
                }
            }
            return (true, count, skipped, null);
        }
        catch (JsonException)
        {
            return (true, 0, [], null);
        }
    }

    /// <summary>Has the master password been changed on another node while this one kept its slot?</summary>
    public async Task<MasterPasswordNoticeDto?> GetMasterPasswordNoticeAsync() =>
        await http.GetFromJsonAsync<MasterPasswordNoticeDto>("/api/keys/password-notice", JsonOpts);

    public async Task<List<WhitelistEntryDto>?> GetWhitelistAsync() =>
        await http.GetFromJsonAsync<List<WhitelistEntryDto>>("/api/whitelist", JsonOpts);

    /// <summary>Removes a device. <c>Notice</c> is the Api's word about a removal that reached this node only.</summary>
    public async Task<(bool Ok, string? Notice)> RevokeNodeAsync(Guid nodeId)
    {
        var resp = await http.DeleteAsync($"/api/whitelist/{nodeId}");
        if (!resp.IsSuccessStatusCode) return (false, null);
        return (true, resp.StatusCode == System.Net.HttpStatusCode.NoContent
            ? null
            : (await resp.Content.ReadFromJsonAsync<NoticeDto>(JsonOpts))?.Notice);
    }

    /// <summary>Changes a peer's address. <c>Notice</c> is the Api's word about a change that was not made the usual way.</summary>
    public async Task<(bool Ok, string? Error, string? Code, string? Notice)> ChangeNodeAddressAsync(Guid nodeId, string newApiAddress, string password)
    {
        var resp = await http.PutAsync($"/api/whitelist/{nodeId}/address",
            Body(new { newApiAddress, password }));
        if (resp.IsSuccessStatusCode)
            return (true, null, null, (await resp.Content.ReadFromJsonAsync<NoticeDto>(JsonOpts))?.Notice);
        var body = await resp.Content.ReadAsStringAsync();
        try
        {
            using var document = JsonDocument.Parse(body);
            var root = document.RootElement;
            var error = root.TryGetProperty("error", out var errorProperty) ? errorProperty.GetString() : null;
            var code = root.TryGetProperty("code", out var codeProperty) ? codeProperty.GetString() : null;
            return (false, error, code, null);
        }
        catch (JsonException)
        {
            return (false, null, null, null);
        }
    }

    private sealed record NoticeDto(string? Notice);

    /// <summary>
    /// "Let blind copies call this node" (ADR 0007): <paramref name="trust"/> is <c>pin</c>, <c>public-ca</c> or <c>off</c>. The Api
    /// checks the address and the certificate before it saves; its own sentence is the error.
    /// </summary>
    public async Task<(HubSetDto? Result, string? Error)> SetBlindCallableAsync(
        Guid nodeId, string trust, string? address, string password, string? expectedPin)
    {
        var resp = await http.PutAsync($"/api/whitelist/{nodeId}/hub",
            Body(new { trust, address, password, expectedPin }));
        if (resp.IsSuccessStatusCode)
            return (await resp.Content.ReadFromJsonAsync<HubSetDto>(JsonOpts), null);
        return (null, await ReadErrorAsync(resp));
    }

    public async Task<(bool ok, string? error)> SetAutoAcceptRestoreAsync(Guid nodeId, bool autoAccept)
    {
        var resp = await http.PutAsync($"/api/whitelist/{nodeId}/auto-accept-restore",
            Body(new { autoAccept }));
        if (resp.IsSuccessStatusCode) return (true, null);
        var body = await resp.Content.ReadAsStringAsync();
        return (false, body);
    }

    public async Task<(bool ok, string? error)> SetAutoAcceptDekRotationAsync(Guid nodeId, bool autoAccept)
    {
        var resp = await http.PutAsync($"/api/whitelist/{nodeId}/auto-accept-dek-rotation",
            Body(new { autoAccept }));
        if (resp.IsSuccessStatusCode) return (true, null);
        var body = await resp.Content.ReadAsStringAsync();
        return (false, body);
    }

    public async Task<NodeIdentityDto?> GetIdentityAsync() =>
        await http.GetFromJsonAsync<NodeIdentityDto>("/api/sync/identity", JsonOpts);

    /// <summary>When this node last made contact with each peer, whose call it was and whether its calls fail; null when the API did not answer.</summary>
    public async Task<Dictionary<Guid, NodeContactDto>?> GetNodeSyncStatusAsync()
    {
        try
        {
            var list = await http.GetFromJsonAsync<List<NodeContactDto>>("/api/whitelist/sync-status", JsonOpts);
            return list?.ToDictionary(e => e.NodeId);
        }
        catch { return null; }
    }

    /// <summary>Invisible Mode: this node calls nobody and answers nobody. Null when the API did not answer.</summary>
    public async Task<bool?> GetInvisibleModeAsync()
    {
        try
        {
            var answer = await http.GetFromJsonAsync<System.Text.Json.JsonElement>("/api/sync/invisible", JsonOpts);
            return answer.TryGetProperty("isInvisible", out var on) ? on.GetBoolean() : null;
        }
        catch { return null; }
    }

    public async Task<(bool Ok, string? Error)> SetInvisibleModeAsync(bool enabled)
    {
        try
        {
            var resp = await http.PostAsJsonAsync("/api/sync/invisible", enabled, JsonOpts);
            return resp.IsSuccessStatusCode ? (true, null) : (false, $"The node refused ({(int)resp.StatusCode}).");
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException) { return (false, "The node did not answer."); }
    }

    // ─── Agents ───────────────────────────────────────────────────────────────

    /// <param name="all">
    /// Superadmin-only: include every user's agents (the Admin page's agent
    /// table). Left false everywhere else so a page only ever shows the signed-in
    /// user their own agents.
    /// </param>
    public async Task<List<AgentDto>?> GetAgentsAsync(bool all = false) =>
        await http.GetFromJsonAsync<List<AgentDto>>($"/api/agents?all={(all ? "true" : "false")}", JsonOpts);

    public async Task<bool> DeleteAgentAsync(int id)
    {
        var resp = await http.DeleteAsync($"/api/agents/{id}");
        return resp.IsSuccessStatusCode;
    }

    // ─── Users ────────────────────────────────────────────────────────────────

    public async Task<List<UserDto>?> GetUsersAsync()
    {
        var request = new HttpRequestMessage(HttpMethod.Get, "/api/users");

        var resp = await http.SendAsync(request);
        if (!resp.IsSuccessStatusCode) return null;
        return await resp.Content.ReadFromJsonAsync<List<UserDto>>(JsonOpts);
    }

    public async Task<(UserDto? User, string? Error, int StatusCode)> CreateUserAsync(string username, string displayName, string password, string role, string passwordHint, bool chatAccess = true)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, "/api/users")
        {
            Content = Body(new { username, displayName, password, role, chatAccess, passwordHint })
        };

        var resp = await http.SendAsync(request);
        if (resp.IsSuccessStatusCode)
        {
            var user = await resp.Content.ReadFromJsonAsync<UserDto>(JsonOpts);
            return (user, null, (int)resp.StatusCode);
        }
        try
        {
            var err = await resp.Content.ReadFromJsonAsync<ErrorDto>(JsonOpts);
            return (null, err?.Error ?? "Failed to create user", (int)resp.StatusCode);
        }
        catch { return (null, "Failed to create user", (int)resp.StatusCode); }
    }

    public async Task<(bool Ok, string? Error, int StatusCode)> DeleteUserAsync(int id)
    {
        var request = new HttpRequestMessage(HttpMethod.Delete, $"/api/users/{id}");
        var resp = await http.SendAsync(request);
        if (resp.IsSuccessStatusCode) return (true, null, (int)resp.StatusCode);
        try
        {
            var err = await resp.Content.ReadFromJsonAsync<ErrorDto>(JsonOpts);
            return (false, err?.Error ?? "Failed to delete user", (int)resp.StatusCode);
        }
        catch { return (false, "Failed to delete user", (int)resp.StatusCode); }
    }

    public async Task<(bool Ok, string? Error)> ChangeOwnPasswordAsync(string oldPassword, string newPassword, string passwordHint)
    {
        var resp = await http.PostAsync("/api/users/me/change-password",
            Body(new { oldPassword, newPassword, passwordHint }));
        if (resp.IsSuccessStatusCode) return (true, null);
        try
        {
            var err = await resp.Content.ReadFromJsonAsync<ErrorDto>(JsonOpts);
            return (false, err?.Error ?? "Failed to change password");
        }
        catch { return (false, "Failed to change password"); }
    }

    public async Task<(bool Ok, string? Error, int StatusCode)> ChangeUserPasswordAsync(int id, string newPassword, string passwordHint)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, $"/api/users/{id}/change-password")
        {
            Content = Body(new { newPassword, passwordHint })
        };

        var resp = await http.SendAsync(request);
        if (resp.IsSuccessStatusCode) return (true, null, (int)resp.StatusCode);
        try
        {
            var err = await resp.Content.ReadFromJsonAsync<ErrorDto>(JsonOpts);
            return (false, err?.Error ?? "Failed to change password", (int)resp.StatusCode);
        }
        catch { return (false, "Failed to change password", (int)resp.StatusCode); }
    }

    // ─── Shared doors & accounts home ────────────────────────────────────────

    public async Task<SharedDoorsStatusDto?> GetSharedDoorsStatusAsync()
    {
        var resp = await http.GetAsync("/api/shared-doors/status");
        if (!resp.IsSuccessStatusCode) return null;
        return await resp.Content.ReadFromJsonAsync<SharedDoorsStatusDto>(JsonOpts);
    }

    public async Task<(bool Ok, string? Error)> AcknowledgeAccountsHomeChangeAsync()
    {
        var resp = await http.PostAsync("/api/shared-doors/accounts-home-changed/acknowledge", null);
        return resp.IsSuccessStatusCode ? (true, null) : (false, await ReadErrorAsync(resp));
    }

    public async Task<(bool Ok, string? Error)> SetAccountsHomeAsync(Guid nodeId)
    {
        var resp = await http.PutAsJsonAsync("/api/accounts-home", new { nodeId });
        return resp.IsSuccessStatusCode ? (true, null) : (false, await ReadErrorAsync(resp));
    }
}
