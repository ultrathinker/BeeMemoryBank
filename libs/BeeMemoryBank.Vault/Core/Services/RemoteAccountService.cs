using System.Text;
using System.Text.Json;
using BeeMemoryBank.Core.Interfaces;
using BeeMemoryBank.Core.Models;
using BeeMemoryBank.Crypto;

namespace BeeMemoryBank.Core.Services;

/// <summary>
/// Friend-side CRUD for Remote Accounts (configured pointers to other BMB
/// nodes). Handles the one-time login → token exchange, encrypts the bearer
/// token with this node's master DEK, and exposes accessor methods that the
/// pull-engine uses to talk to the owner node.
/// </summary>
public class RemoteAccountService(
    IRemoteAccountRepository accountRepo,
    IRemoteSubscriptionRepository subscriptionRepo,
    IFolderRepository folderRepo,
    INodeIdentityRepository nodeRepo,
    ILamportClock clock,
    SessionService session,
    IHttpClientFactory httpClientFactory,
    CallerScopeHolder scopeHolder)
{
    /// <summary>
    /// Named <see cref="IHttpClientFactory"/> client for mirror (remote account) traffic:
    /// redirects disabled, no system proxy, and connect-time address checks via
    /// <see cref="PeerSocketConnector"/> with <see cref="NetworkPolicy"/>.
    /// </summary>
    public const string HttpClientName = "remote-account";

    /// <summary>
    /// Explicit connect-time address policy for mirrors: DNS names resolving to a home LAN
    /// (10/8, 172.16/12, 192.168/16, fc00::/7), Tailscale/CGNAT (100.64/10), or loopback remain
    /// allowed by design (same <see cref="PeerNetworkRules.IsAllowed"/> rule as sync nodes and
    /// hubs). Unspecified, link-local, cloud metadata (addresses and names), multicast, broadcast,
    /// and any IPv4-wrapping IPv6 spelling of them (including <c>64:ff9b:1::/48</c>, <c>::ffff:0:0:0/96</c>,
    /// and Teredo <c>2001::/32</c>) are refused at connect time. IP literals for private, shared
    /// (<c>100.64/10</c>), link-local, unspecified/multicast/broadcast, cloud-metadata, and IPv6
    /// ULA/site-local ranges (except loopback) are also refused by <see cref="ValidateBaseUrl"/>;
    /// documentation and benchmarking literals are not refused.
    /// </summary>
    public static readonly PeerNetwork NetworkPolicy = PeerNetwork.Production;
    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true
    };

    private static readonly byte[] TokenAad = "bmb-remote-token"u8.ToArray();

    public async Task<RemoteAccount> CreateAsync(string displayName, string baseUrl, string username, string password, string? label = null)
    {
        baseUrl = baseUrl.TrimEnd('/');
        ValidateBaseUrl(baseUrl);

        // Exchange password for a long-lived remote token. We never persist the
        // password — only the encrypted token.
        using var resp = await PostJsonAsync($"{baseUrl}/api/auth/remote-token",
            new { username, password, label });
        if (!resp.IsSuccessStatusCode)
            throw new InvalidOperationException(await RemoteAccountErrors.DescribeAsync(resp, RemoteRoute.RemoteToken));

        var body = await ReadJsonAsync<TokenIssueResponse>(resp)
            ?? throw new InvalidOperationException("Remote token endpoint returned an empty body.");

        var account = new RemoteAccount
        {
            Id = Guid.NewGuid(),
            DisplayName = displayName,
            BaseUrl = baseUrl,
            RemoteUsername = username,
            TokenExpiresAt = body.ExpiresAt,
            CreatedAt = DateTime.UtcNow,
            UpdatedAt = DateTime.UtcNow
        };
        await WriteSealedTokenAsync(body.Token, (encrypted, iv, sealedUnderCurrentKey) =>
        {
            account.EncryptedToken = encrypted;
            account.TokenIv = iv;
            return accountRepo.CreateIfSealedUnderCurrentKeyAsync(account, sealedUnderCurrentKey);
        });
        return account;
    }

    public async Task RefreshCredentialsAsync(Guid accountId, string username, string password)
    {
        var account = await accountRepo.GetByIdAsync(accountId)
            ?? throw new KeyNotFoundException($"Remote account {accountId} not found");

        using var resp = await PostJsonAsync($"{account.BaseUrl}/api/auth/remote-token",
            new { username, password });
        if (!resp.IsSuccessStatusCode)
            throw new InvalidOperationException(await RemoteAccountErrors.DescribeAsync(resp, RemoteRoute.RemoteToken));

        var body = await ReadJsonAsync<TokenIssueResponse>(resp)
            ?? throw new InvalidOperationException("Remote token endpoint returned an empty body.");

        await WriteSealedTokenAsync(body.Token, (encrypted, iv, sealedUnderCurrentKey) =>
            accountRepo.UpdateTokenIfSealedUnderCurrentKeyAsync(accountId, encrypted, iv, body.ExpiresAt, sealedUnderCurrentKey));
    }

    /// <summary>
    /// Decrypts the stored bearer token. Tries the current master DEK first, then any retired one
    /// still in memory: a DEK rotation re-encrypts every token inside its own transaction
    /// (DekRewrapper), but a token written by a request that raced the rotation can still be under
    /// the key that was just retired.
    /// </summary>
    public string DecryptToken(RemoteAccount account)
        => session.TryUnwrapWithCandidates(dek =>
            ArticleEncryptor.Decrypt(account.EncryptedToken, account.TokenIv, dek, TokenAad));

    /// <summary>
    /// Seals <paramref name="token"/> under the current master DEK and persists it through
    /// <paramref name="write"/>, which re-checks INSIDE its write transaction that the vault's
    /// sentinel still matches that DEK.
    /// <para>
    /// The request can take the DEK before a rotation starts and reach the database after the
    /// rotation's transaction has committed but before the session swapped to the new DEK. Written
    /// then, the token would be sealed under the retired key: the rewrap pass has already run, so
    /// nothing re-encrypts it, and after the next restart it is unreadable. The in-transaction check
    /// (BEGIN IMMEDIATE serializes with the rotation's transaction) turns that into "not written",
    /// and the loop re-seals under whatever DEK the session holds once the swap has happened —
    /// microseconds after the commit, so one retry is the normal case.
    /// </para>
    /// </summary>
    private async Task WriteSealedTokenAsync(string token, Func<byte[], byte[], Func<byte[]?, bool>, Task<bool>> write)
    {
        const int maxAttempts = 100;
        for (var attempt = 0; attempt < maxAttempts; attempt++)
        {
            var masterDek = session.GetMasterDek();
            try
            {
                var (encrypted, iv) = SealToken(token, masterDek);
                var dek = masterDek;
                if (await write(encrypted, iv, sentinel => MasterKeyManager.IsSentinelMissing(sentinel) || MasterKeyManager.VerifySentinel(sentinel!, dek)))
                    return;
            }
            finally
            {
                Array.Clear(masterDek);
            }
            await Task.Delay(TimeSpan.FromMilliseconds(100));
        }
        throw new InvalidOperationException(
            "The vault's master key changed while the remote-account token was being saved, and did not settle. Retry.");
    }

    /// <summary>
    /// Seals a remote-account bearer token under <paramref name="masterDek"/>. Public so the DEK
    /// rotation (DekRewrapper) re-encrypts tokens with exactly the framing and AAD used here.
    /// </summary>
    public static (byte[] cipher, byte[] iv) SealToken(string token, byte[] masterDek)
        => ArticleEncryptor.Encrypt(token, masterDek, TokenAad);

    /// <summary>
    /// Opens a sealed token with <paramref name="masterDek"/>, or returns null when that is not the
    /// key it was sealed under or the stored bytes are malformed — the rotation's "try old, then
    /// new, else count it unreadable" walk depends on a wrong key being an answer, not an exception.
    /// </summary>
    public static string? TryOpenToken(byte[]? cipher, byte[]? iv, byte[] masterDek)
    {
        if (cipher is null || iv is not { Length: CryptoConstants.IvSize })
            return null;
        try
        {
            return ArticleEncryptor.Decrypt(cipher, iv, masterDek, TokenAad);
        }
        catch (Exception ex) when (ex is System.Security.Cryptography.CryptographicException or ArgumentException)
        {
            return null;
        }
    }

    public Task<List<RemoteAccount>> ListAccountsAsync() => accountRepo.ListAllAsync();
    public Task<RemoteAccount?> GetAccountAsync(Guid id) => accountRepo.GetByIdAsync(id);

    public async Task<List<RemoteFolderInfo>> ListAccessibleAsync(Guid accountId)
    {
        var account = await accountRepo.GetByIdAsync(accountId)
            ?? throw new KeyNotFoundException($"Remote account {accountId} not found");

        var token = DecryptToken(account);
        using var req = new HttpRequestMessage(HttpMethod.Get, $"{account.BaseUrl}/api/folders/accessible");
        req.Headers.Add("Authorization", $"Bearer {token}");
        using var resp = await SendAsync(req);
        if (!resp.IsSuccessStatusCode)
            throw new InvalidOperationException(await RemoteAccountErrors.DescribeAsync(resp, RemoteRoute.AccessibleFolders));

        var doc = await ReadJsonAsync<AccessibleFoldersResponse>(resp);
        return doc?.Folders ?? [];
    }

    public async Task<RemoteSubscription> AddSubscriptionAsync(Guid accountId, Guid remoteFolderId, string remoteFolderPath, string mountPath)
    {
        // Mount path must be unique and not collide with any local folder.
        var existing = await subscriptionRepo.GetByMountPathAsync(mountPath);
        if (existing != null)
            throw new InvalidOperationException($"Mount path '{mountPath}' is already used by another subscription.");

        // SECURITY: refuse to hijack an existing local folder. The poller runs
        // under SystemCallerScope and would otherwise convert /AdminSecrets into
        // a read-only remote mirror simply because a guest user subscribed with
        // that mountPath.
        var collidingFolder = await folderRepo.GetByPathAsync(mountPath);
        if (collidingFolder != null)
            throw new InvalidOperationException(
                $"Mount path '{mountPath}' already exists locally. Pick a fresh path under (e.g.) /Shared/.");

        var sub = new RemoteSubscription
        {
            Id = Guid.NewGuid(),
            RemoteAccountId = accountId,
            RemoteFolderId = remoteFolderId.ToString(),
            RemoteFolderPath = remoteFolderPath,
            MountPath = mountPath,
            CreatedAt = DateTime.UtcNow
        };
        await subscriptionRepo.CreateAsync(sub);

        // TOCTOU close-out: synchronously stake out the
        // mount path with the subscription's tag, so another user can't race
        // between the CreateAsync above and the first poll cycle to create
        // /MountPath manually and have the poller adopt their folder.
        // Run under system scope so the create itself isn't refused by
        // repo-level ACL checks.
        //
        // Authorize the mount path against the CALLER's scope first — everything below runs as
        // System, so a check placed inside the swapped block would be evaluated against
        // SystemCallerScope and could never refuse anything. (The endpoint is superadmin-gated
        // today, so this is defence in depth; it stops being so the moment mirror administration
        // is delegated.)
        folderRepo.ThrowIfWriteDenied(mountPath);

        await scopeHolder.RunAsSystemAsync(async () =>
        {
            var existingLocal = await folderRepo.GetByPathAsync(mountPath);
            if (existingLocal == null)
            {
                var identity = await nodeRepo.GetAsync();
                var now = DateTime.UtcNow;
                var stakeOut = new Folder
                {
                    Id = Guid.NewGuid(),
                    Path = mountPath,
                    Name = mountPath.TrimEnd('/').Split('/').Last(),
                    ParentPath = ParentOf(mountPath),
                    Status = "A",
                    LamportTs = clock.Tick(),
                    SourceNodeId = identity?.NodeId,
                    CreatedAt = now,
                    UpdatedAt = now,
                    RemoteSubscriptionId = sub.Id,
                    RemoteOriginId = remoteFolderId.ToString()
                };
                // Ensure ancestors exist before staking the leaf.
                var ancestor = stakeOut.ParentPath;
                if (!string.IsNullOrEmpty(ancestor) && ancestor != "/")
                {
                    var existingAncestor = await folderRepo.GetByPathAsync(ancestor);
                    if (existingAncestor == null)
                    {
                        // Unchecked variant: this whole block runs as System by design, and the
                        // leaf was authorized against the caller's real scope before the swap.
                        // Passing an ancestor to the leaf-checking EnsureExistsAsync would refuse
                        // mount paths whose parent lies outside an allow-list caller's scope.
                        await folderRepo.EnsureAncestorsExistAsync(ancestor, identity?.NodeId);
                    }
                }
                await folderRepo.CreateAsync(stakeOut);
            }
        });
        return sub;
    }

    private static string? ParentOf(string path)
    {
        if (path == "/" || string.IsNullOrEmpty(path)) return null;
        var t = path.TrimEnd('/');
        var i = t.LastIndexOf('/');
        return i <= 0 ? null : t[..i];
    }

    public Task<List<RemoteSubscription>> ListSubscriptionsForAccountAsync(Guid accountId)
        => subscriptionRepo.ListByAccountAsync(accountId);

    public Task<List<RemoteSubscription>> ListAllSubscriptionsAsync()
        => subscriptionRepo.ListAllAsync();

    public Task DeleteSubscriptionAsync(Guid id) => subscriptionRepo.DeleteAsync(id);
    public Task DeleteAccountAsync(Guid id) => accountRepo.DeleteAsync(id);

    // Reject anything that isn't a well-formed http/https absolute URL. http://
    // is only accepted for localhost so dev/test setups still work; everything
    // else must be https to keep the bearer token and snapshot bodies (which
    // contain decrypted article content) off the wire in plaintext.
    // Mitigates SSRF + plaintext-traffic risk. The messages (RemoteAccountErrors) say what to type instead,
    // and deliberately do not echo the address back.
    //
    // Additionally blocks private, shared (100.64/10), link-local, unspecified/multicast/broadcast,
    // cloud-metadata, and IPv6 ULA/site-local IP literals as well as cloud-metadata hostnames and
    // wrapped IPv4-in-IPv6 forms (including 64:ff9b:1::/48, ::ffff:0:0:0/96, and Teredo 2001::/32).
    // Documentation and benchmarking literals are not refused. Loopback stays allowed (including
    // plain http://). DNS names resolving to home LAN or Tailscale addresses stay intentionally allowed
    // at connect time under NetworkPolicy (PeerNetworkRules.IsAllowed); unspecified, link-local,
    // cloud-metadata, multicast and broadcast targets are always refused at connect time.
    public static void ValidateBaseUrl(string baseUrl)
    {
        if (!Uri.TryCreate(baseUrl, UriKind.Absolute, out var uri))
            throw new InvalidOperationException(RemoteAccountErrors.InvalidAddress);
        if (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps)
            throw new InvalidOperationException(RemoteAccountErrors.InvalidAddress);

        var host = uri.IdnHost.Trim('[', ']');
        var isLoopback = host.Equals("localhost", StringComparison.OrdinalIgnoreCase) || host is "127.0.0.1" or "::1";

        if (uri.Scheme == Uri.UriSchemeHttp && !isLoopback)
            throw new InvalidOperationException(RemoteAccountErrors.UseHttpsName);

        // Reuse the shared node-wide rule for cloud metadata hostnames and fixed metadata
        // addresses (including wrapped IPv4-in-IPv6 spellings), and unwrap before checking
        // private/link-local/shared/unspecified/multicast literals.
        if (!isLoopback && PeerNetworkRules.HostRefusal(host) is not null)
            throw new InvalidOperationException(RemoteAccountErrors.PrivateAddress);
        if (!isLoopback && System.Net.IPAddress.TryParse(host, out var ip) && IsBlockedAddress(ip))
            throw new InvalidOperationException(RemoteAccountErrors.PrivateAddress);
    }

    private static bool IsBlockedAddress(System.Net.IPAddress ip)
    {
        ip = PeerNetworkRules.Unwrap(ip);
        if (System.Net.IPAddress.IsLoopback(ip)) return false; // loopback handled separately
        if (PeerNetworkRules.IsTeredo(ip)) return true;
        var nat64 = PeerNetworkRules.LocalUseNat64Readings(ip);
        if (nat64.Length > 0 && nat64.Any(r => r.GetAddressBytes()[0] != 0 && IsBlockedAddress(r))) return true;
        if (ip.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork)
        {
            var b = ip.GetAddressBytes();
            // 10.0.0.0/8
            if (b[0] == 10) return true;
            // 172.16.0.0/12
            if (b[0] == 172 && (b[1] & 0xF0) == 16) return true;
            // 192.168.0.0/16
            if (b[0] == 192 && b[1] == 168) return true;
            // 169.254.0.0/16 (link-local, cloud metadata endpoints)
            if (b[0] == 169 && b[1] == 254) return true;
            // 100.64.0.0/10 (CGNAT / Tailscale literal; DNS names allowed by NetworkPolicy)
            if (b[0] == 100 && (b[1] & 0xC0) == 64) return true;
            // 0.0.0.0/8 (this network)
            if (b[0] == 0) return true;
            // multicast 224.0.0.0/4
            if ((b[0] & 0xF0) == 224) return true;
            // broadcast / reserved 240.0.0.0/4
            if ((b[0] & 0xF0) == 240) return true;
        }
        else if (ip.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6)
        {
            if (ip.IsIPv6LinkLocal) return true;
            if (ip.IsIPv6SiteLocal) return true;
            if (ip.IsIPv6Multicast) return true;
            // Unique local fc00::/7
            var b = ip.GetAddressBytes();
            if ((b[0] & 0xFE) == 0xFC) return true;
        }
        return false;
    }

    private async Task<HttpResponseMessage> PostJsonAsync<T>(string url, T body)
    {
        var json = JsonSerializer.Serialize(body, JsonOpts);
        using var req = new HttpRequestMessage(HttpMethod.Post, url)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json")
        };
        return await SendAsync(req);
    }

    // The other node not answering at all (name does not resolve, refused, TLS refused, timeout) is an
    // answer the person can act on, not a server error of this node; the exception text is not passed on.
    private async Task<HttpResponseMessage> SendAsync(HttpRequestMessage req)
    {
        try
        {
            using var httpClient = httpClientFactory.CreateClient(HttpClientName);
            return await httpClient.SendAsync(req);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            throw new InvalidOperationException(RemoteAccountErrors.Unreachable);
        }
    }

    private static async Task<T?> ReadJsonAsync<T>(HttpResponseMessage resp)
    {
        var json = await resp.Content.ReadAsStringAsync();
        return JsonSerializer.Deserialize<T>(json, JsonOpts);
    }

    private record TokenIssueResponse(string Token, DateTime ExpiresAt, int UserId, string Username);
    private record AccessibleFoldersResponse(List<RemoteFolderInfo> Folders);
}

public record RemoteFolderInfo(Guid Id, string Path, string Name, bool IsReadOnly, int ArticleCount);
