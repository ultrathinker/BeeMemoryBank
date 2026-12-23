using BeeMemoryBank.Core.Interfaces;
using BeeMemoryBank.Core.Models;
using BeeMemoryBank.Crypto;
using BeeMemoryBank.Storage.Sqlite;

namespace BeeMemoryBank.Core.Services;

/// <summary>
/// Friend-side: applies a snapshot fetched from a remote BMB node to the
/// local replica. Runs under SystemCallerScope so repository write-guards
/// don't refuse the inbound rows (they have remote_subscription_id set,
/// which is a hard refusal for any non-system caller).
///
/// MVP behaviour: every poll is a full snapshot. The applier upserts
/// folders and articles, and soft-deletes any local rows belonging to the
/// subscription that were not present in the snapshot ("disappeared on
/// the source" semantics).
/// </summary>
public class RemoteEventApplier(
    IFolderRepository folderRepo,
    IArticleRepository articleRepo,
    IArticleBodyRepository bodyRepo,
    INodeIdentityRepository nodeRepo,
    ILamportClock clock,
    SessionService session,
    CallerScopeHolder scopeHolder,
    IDbConnectionFactory connFactory,
    BeeMemoryBank.Vault.Metadata.AuthoringBarrier? authoringBarrier = null)
{
    public async Task ApplySnapshotAsync(RemoteSubscription sub, RemoteSnapshot snap)
    {
        // The whole snapshot apply is system-owned (inbound rows carry remote_subscription_id,
        // a hard refusal for any non-system caller). Bounded to this delegate so the elevation
        // cannot outlive the apply.
        await scopeHolder.RunAsSystemAsync(() => ApplyInternalAsync(sub, snap));
    }

    private async Task ApplyInternalAsync(RemoteSubscription sub, RemoteSnapshot snap)
    {
        var rootRemote = snap.RootPath.TrimEnd('/');
        var rootLocal = sub.MountPath.TrimEnd('/');

        // 1. Ensure the mount root + all parents exist locally. Ancestor folders
        // stay un-tagged (they're user-organisational containers — surviving
        // subscription detach is fine). The mount-root itself gets tagged with
        // the subscription's remote-origin info in step 3 so cleanup later
        // recognises it as ours.
        await EnsureLocalChainAsync(rootLocal);

        // 2. Build remote-origin → local folder map. Start with the mount root.
        var allFolders = await folderRepo.GetAllActiveAsync();
        // GroupBy.First instead of ToDictionary — a stale row pair with a
        // null/duplicate RemoteOriginId would otherwise crash the entire poll.
        // First-wins lets the duplicate get cleaned by the orphan pass.
        var existingBySubId = allFolders
            .Where(f => f.RemoteSubscriptionId == sub.Id)
            .GroupBy(f => f.RemoteOriginId ?? "")
            .ToDictionary(g => g.Key, g => g.First());

        // 3. Upsert each remote folder, preserving subtree structure.
        var seenFolderOriginIds = new HashSet<string>();
        foreach (var rf in snap.Folders.OrderBy(f => f.Path.Length))
        {
            var originId = rf.Id.ToString("D");
            seenFolderOriginIds.Add(originId);

            string localPath;
            if (string.Equals(rf.Path, rootRemote, StringComparison.Ordinal))
            {
                localPath = rootLocal;
            }
            else
            {
                // SECURITY: same path-traversal guard as for articles —
                // a hostile/buggy owner could send a folder Path that escapes
                // the mount root. Canonicalise and skip if out of bounds.
                if (string.IsNullOrEmpty(rf.Path) || !rf.Path.StartsWith(rootRemote, StringComparison.Ordinal))
                    continue;
                var suffix = rf.Path[rootRemote.Length..];
                var candidate = TreePathCanonicalizer.Canonicalize(rootLocal + suffix);
                var rootLocalPrefix = rootLocal.TrimEnd('/') + "/";
                if (!candidate.Equals(rootLocal, StringComparison.Ordinal)
                    && !candidate.StartsWith(rootLocalPrefix, StringComparison.Ordinal))
                    continue;
                localPath = candidate;
            }

            if (existingBySubId.TryGetValue(originId, out var existing))
            {
                if (existing.Path != localPath)
                {
                    existing.Path = localPath;
                    existing.Name = GetLastSegment(localPath);
                    existing.ParentPath = GetParentPath(localPath);
                    existing.UpdatedAt = DateTime.UtcNow;
                    await folderRepo.UpdateAsync(existing);
                }
            }
            else
            {
                // If a folder already lives at this path (typically the mount
                // root that EnsureLocalChainAsync created un-tagged), upgrade
                // it in-place so cleanup tracks it under this subscription.
                var alreadyAtPath = await folderRepo.GetByPathAsync(localPath);
                if (alreadyAtPath != null)
                {
                    if (!alreadyAtPath.RemoteSubscriptionId.HasValue)
                    {
                        alreadyAtPath.RemoteSubscriptionId = sub.Id;
                        alreadyAtPath.RemoteOriginId = originId;
                        await folderRepo.UpdateAsync(alreadyAtPath);
                    }
                    continue;
                }
                var folder = new Folder
                {
                    Id = Guid.NewGuid(),
                    Path = localPath,
                    Name = GetLastSegment(localPath),
                    ParentPath = GetParentPath(localPath),
                    Status = "A",
                    LamportTs = clock.Tick(),
                    SourceNodeId = (await nodeRepo.GetAsync())?.NodeId,
                    CreatedAt = rf.CreatedAt == default ? DateTime.UtcNow : rf.CreatedAt,
                    UpdatedAt = rf.UpdatedAt == default ? DateTime.UtcNow : rf.UpdatedAt,
                    RemoteSubscriptionId = sub.Id,
                    RemoteOriginId = originId
                };
                await folderRepo.CreateAsync(folder);
            }
        }

        // 4. Upsert each remote article.
        var allLocal = await articleRepo.ListAsync();
        var existingArticlesBySubId = allLocal
            .Where(a => a.RemoteSubscriptionId == sub.Id)
            .GroupBy(a => a.RemoteOriginId ?? "")
            .ToDictionary(g => g.Key, g => g.First());

        var seenArticleOriginIds = new HashSet<string>();
        foreach (var ra in snap.Articles)
        {
            var originId = ra.Id.ToString("D");
            seenArticleOriginIds.Add(originId);

            // SECURITY: the remote node could send a malicious TreePath like
            // "/Recipes/../../Admin/Secrets" — naïve concatenation would let
            // it escape the mount root. Canonicalise and verify containment.
            if (string.IsNullOrEmpty(ra.TreePath) || !ra.TreePath.StartsWith(rootRemote, StringComparison.Ordinal))
            {
                // Either malformed or outside the share subtree → skip.
                continue;
            }
            var suffix = ra.TreePath.Length > rootRemote.Length ? ra.TreePath[rootRemote.Length..] : "";
            var candidate = TreePathCanonicalizer.Canonicalize(rootLocal + suffix);
            var rootLocalPrefix = rootLocal.TrimEnd('/') + "/";
            if (!candidate.Equals(rootLocal, StringComparison.OrdinalIgnoreCase)
                && !candidate.StartsWith(rootLocalPrefix, StringComparison.OrdinalIgnoreCase))
            {
                // Path traversal attempt — drop the record.
                continue;
            }
            var localPath = candidate;

            // The owner could not read the article: it says nothing about its text, so the copy stays as it is (it may
            // be the last readable one) and nothing empty is made. A later poll brings it up to date.
            if (ra.Content is null)
                continue;

            if (existingArticlesBySubId.TryGetValue(originId, out var existing))
                await UpdateMirroredArticleAsync(existing.Id, ra, localPath, ra.Content);
            else
                await CreateMirroredArticleAsync(sub, ra, localPath, ra.Content);
        }

        // 5. Cleanup: soft-delete local rows belonging to this subscription that
        // disappeared from the snapshot (article first, then folders deepest-first).
        //
        // SAFETY-NET: if the incoming snapshot would wipe out >50 % of mirrored
        // articles, refuse the cleanup pass and emit a warning. This protects
        // against owner-side bugs / partial responses that nevertheless arrived
        // as valid JSON (e.g. Articles array silently truncated). Worst case
        // outcome: next poll re-syncs cleanly — far better than a quiet mass delete.
        // Count only existing rows the snapshot did NOT mention — net difference
        // (Count - SeenCount) silently misses the case "owner deleted 10, added
        // 10 different ones" → 0 net but 10 actual losses. Always count via
        // Keys.Count(k => !seen.Contains(k)).
        var articlesGoingAway = existingArticlesBySubId.Keys.Count(k => !seenArticleOriginIds.Contains(k));
        var safeToCleanArticles = existingArticlesBySubId.Count == 0
            || articlesGoingAway <= existingArticlesBySubId.Count / 2;
        if (!safeToCleanArticles)
        {
            return; // require manual intervention rather than silent mass delete
        }

        // These rows mirror another node's content and are not replicated onward, so no event is
        // written for them — but they still sit in replicated tables, so they still need a version
        // a comparison can be made against. A fresh local tick is the honest one: this node did
        // just decide, now, that the row is gone.
        var identity = await nodeRepo.GetAsync();
        foreach (var orphan in existingArticlesBySubId.Where(kv => !seenArticleOriginIds.Contains(kv.Key)).Select(kv => kv.Value))
        {
            await articleRepo.SoftDeleteAsync(orphan.Id, RowVersion.Of(clock.Tick(), identity?.NodeId));
        }
        foreach (var orphan in existingBySubId
                     .Where(kv => !seenFolderOriginIds.Contains(kv.Key))
                     .Select(kv => kv.Value)
                     .OrderByDescending(f => f.Path.Length))
        {
            await folderRepo.SoftDeleteAsync(orphan.Id, DateTime.UtcNow);
            await folderRepo.SetDeleteVersionAsync(orphan.Id, RowVersion.Of(clock.Tick(), identity?.NodeId));
        }
    }

    // The row is read again under the authoring barrier and the article's lock, and body and row are written together:
    // a poll cut short leaves the copy as it was, and a DEK rotation cannot swap the key mid-seal.
    // Lock order: AuthoringBarrier (shared) first, then ArticleWriteLock.
    private async Task UpdateMirroredArticleAsync(Guid articleId, RemoteSnapshotArticle ra, string localPath, string content)
    {
        using var authoring = authoringBarrier is null ? null : await authoringBarrier.EnterShared();
        using var writing = await ArticleWriteLock.AcquireAsync(articleId);
        var current = await articleRepo.GetByIdAsync(articleId);
        if (current == null) return;

        var moved = !string.Equals(current.TreePath, localPath, StringComparison.OrdinalIgnoreCase);
        var told = (ra.LamportTs ?? 0) > (current.RemoteVersion ?? 0) || current.Title != ra.Title || moved;
        // The number alone is not enough: an edit from another of the owner's nodes can win a tie and leave it. The
        // owner's edit time moves with every change of the text, so with the same number, title, place and time
        // there is nothing to open - a poll does not decrypt the whole share.
        var retimed = ra.UpdatedAt != default && current.UpdatedAt != ra.UpdatedAt;
        if (!told && !retimed && current.RemoteUpdatedBy == ra.UpdatedBy) return;

        var textDiffers = !await HoldsAsync(articleId, content);
        if (moved)
        {
            await EnsureLocalChainAsync(localPath);
            current.FolderId = (await folderRepo.GetByPathAsync(localPath))?.Id ?? current.FolderId;
        }
        current.Title = ra.Title;
        current.TreePath = localPath;
        current.RemoteVersion = ra.LamportTs;
        current.RemoteUpdatedBy = ra.UpdatedBy;
        if (ra.UpdatedAt != default) current.UpdatedAt = ra.UpdatedAt;
        // Mirror the protected flag from the (already-encrypted) remote body so the local copy shows the lock card
        // instead of a raw BMBENC1 blob.
        current.Protected = Crypto.ProtectedContentCodec.IsProtected(content);
        if (told || textDiffers)
        {
            // The local version moves with every change applied: it is the version this node's readers compare.
            current.LamportTs = clock.Tick();
            current.SourceNodeId = (await nodeRepo.GetAsync())?.NodeId;
        }
        var body = textDiffers ? await SealBodyAsync(articleId, content) : null;

        using var conn = connFactory.CreateConnection();
        using var tx = conn.BeginWriteTransaction();
        if (body != null) await bodyRepo.UpsertAsync(body, tx);
        await articleRepo.UpdateMirrorAsync(current, tx);
        tx.Commit();
    }

    private async Task CreateMirroredArticleAsync(RemoteSubscription sub, RemoteSnapshotArticle ra, string localPath, string content)
    {
        // Hold the shared authoring barrier while sealing with the master DEK and committing the row and body.
        using var authoring = authoringBarrier is null ? null : await authoringBarrier.EnterShared();
        // Ensure the article's folder exists locally.
        await EnsureLocalChainAsync(localPath);

        var folder = await folderRepo.GetByPathAsync(localPath);

        var articleId = Guid.NewGuid();
        var masterDek = session.GetMasterDek();
        byte[] ciphertext, iv, encryptedDek, dekIv;
        try
        {
            (ciphertext, iv, encryptedDek, dekIv) = EnvelopeFraming.Article.SealNewText(articleId, content, masterDek);
        }
        finally
        {
            Array.Clear(masterDek);
        }

        var article = new Article
        {
            Id = articleId,
            Title = ra.Title,
            TreePath = localPath,
            FolderId = folder?.Id,
            Status = "A",
            LamportTs = clock.Tick(),
            SourceNodeId = (await nodeRepo.GetAsync())?.NodeId,
            CreatedAt = ra.CreatedAt == default ? DateTime.UtcNow : ra.CreatedAt,
            UpdatedAt = ra.UpdatedAt == default ? DateTime.UtcNow : ra.UpdatedAt,
            RemoteSubscriptionId = sub.Id,
            RemoteOriginId = ra.Id.ToString("D"),
            RemoteVersion = ra.LamportTs,
            RemoteUpdatedBy = ra.UpdatedBy,
            Protected = Crypto.ProtectedContentCodec.IsProtected(content)
        };

        using var conn = connFactory.CreateConnection();
        using var tx = conn.BeginWriteTransaction();
        await articleRepo.CreateAsync(article, tx);
        await bodyRepo.UpsertAsync(new EncryptedArticleBody
        {
            ArticleId = articleId,
            Ciphertext = ciphertext,
            IV = iv,
            EncryptedDek = encryptedDek,
            DekIV = dekIv
        }, tx);
        tx.Commit();
    }

    // Whether the mirrored body already is this text; a body that does not open is written again.
    private async Task<bool> HoldsAsync(Guid articleId, string plaintext)
    {
        var body = await bodyRepo.GetByArticleIdAsync(articleId);
        if (body == null) return false;
        try
        {
            var articleDek = session.TryUnwrapWithCandidates(masterDek =>
                EnvelopeFraming.Article.UnwrapDek(articleId, body.EncryptedDek, body.DekIV, masterDek));
            try
            {
                return EnvelopeFraming.Article.DecryptBodyText(articleId, body.EncryptedDek, articleDek, body.Ciphertext, body.IV) == plaintext;
            }
            finally
            {
                Array.Clear(articleDek);
            }
        }
        catch (Exception ex) when (ex is System.Security.Cryptography.CryptographicException or ArgumentException or FormatException)
        {
            return false;
        }
    }

    private async Task<EncryptedArticleBody> SealBodyAsync(Guid articleId, string plaintext)
    {
        var body = await bodyRepo.GetByArticleIdAsync(articleId);
        byte[] ciphertext, iv, encryptedDek, dekIv;
        // An existing row may still be wrapped under a retired master DEK right after a rotation:
        // unwrap it with the candidates, re-seal under the current key. If the stored envelope is
        // damaged, mint a fresh article DEK because the snapshot plaintext replaces the whole body.
        byte[] articleDek;
        if (body != null)
        {
            try
            {
                articleDek = session.TryUnwrapWithCandidates(candidateDek =>
                    EnvelopeFraming.Article.UnwrapDek(articleId, body.EncryptedDek, body.DekIV, candidateDek));
            }
            catch (Exception ex) when (ex is System.Security.Cryptography.CryptographicException or ArgumentException or FormatException)
            {
                articleDek = DekManager.GenerateArticleDek();
            }
        }
        else
        {
            articleDek = DekManager.GenerateArticleDek();
        }
        try
        {
            var masterDek = session.GetMasterDek();
            try
            {
                (ciphertext, iv, encryptedDek, dekIv) = EnvelopeFraming.Article.SealText(articleId, plaintext, articleDek, masterDek);
            }
            finally
            {
                Array.Clear(masterDek);
            }
        }
        finally
        {
            Array.Clear(articleDek);
        }

        return new EncryptedArticleBody
        {
            ArticleId = articleId,
            Ciphertext = ciphertext,
            IV = iv,
            EncryptedDek = encryptedDek,
            DekIV = dekIv
        };
    }

    private async Task EnsureLocalChainAsync(string path)
    {
        // Walk from root down, creating each missing segment.
        if (path == "/" || string.IsNullOrEmpty(path)) return;
        var parts = path.Trim('/').Split('/');
        var sb = "";
        foreach (var p in parts)
        {
            sb += "/" + p;
            var existing = await folderRepo.GetByPathAsync(sb);
            if (existing == null)
            {
                var f = new Folder
                {
                    Id = Guid.NewGuid(),
                    Path = sb,
                    Name = p,
                    ParentPath = GetParentPath(sb),
                    Status = "A",
                    LamportTs = clock.Tick(),
                    SourceNodeId = (await nodeRepo.GetAsync())?.NodeId,
                    CreatedAt = DateTime.UtcNow,
                    UpdatedAt = DateTime.UtcNow
                };
                await folderRepo.CreateAsync(f);
            }
        }
    }

    private static string? GetParentPath(string path)
    {
        if (path == "/" || string.IsNullOrEmpty(path)) return null;
        var trimmed = path.TrimEnd('/');
        var idx = trimmed.LastIndexOf('/');
        return idx <= 0 ? null : trimmed[..idx];
    }

    private static string GetLastSegment(string path)
    {
        var trimmed = path.TrimEnd('/');
        var idx = trimmed.LastIndexOf('/');
        return idx < 0 ? trimmed.TrimStart('/') : trimmed[(idx + 1)..];
    }
}

public record RemoteSnapshot(
    string RootPath,
    List<RemoteSnapshotFolder> Folders,
    List<RemoteSnapshotArticle> Articles,
    long Cursor);

public record RemoteSnapshotFolder(
    Guid Id, string Path, string Name, string? ParentPath,
    long LamportTs, DateTime CreatedAt, DateTime UpdatedAt);

public record RemoteSnapshotArticle(
    Guid Id, string Title, string TreePath, string? Content,
    long? LamportTs, DateTime CreatedAt, DateTime UpdatedAt, string? UpdatedBy);
