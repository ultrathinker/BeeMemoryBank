using BeeMemoryBank.Storage.Sqlite;
using System.Data;
using System.Text.RegularExpressions;
using BeeMemoryBank.Core.Exceptions;
using BeeMemoryBank.Core.Interfaces;
using BeeMemoryBank.Core.Models;
using BeeMemoryBank.Crypto;

namespace BeeMemoryBank.Core.Services;

public partial class ArticleService(
    IArticleRepository articleRepo,
    IArticleBodyRepository bodyRepo,
    SessionService session,
    INodeIdentityRepository nodeRepo,
    ILamportClock clock,
    IEventLogger eventLogger,
    IMediaRepository mediaRepo,
    IFolderRepository folderRepo,
    IArticleVersionRepository versionRepo,
    IActorProvider actorProvider,
    ConceptTagService conceptTagService,
    IDbConnectionFactory connFactory,
    ISearchResultCacheInvalidator? searchResultCache = null)
{
    [GeneratedRegex(@"!\[[^\]]*\]\(/api/media/([0-9a-fA-F-]{36})\)")]
    private static partial Regex MediaRefRegex();

    /// <summary>
    /// Creates an article with encrypted body.
    /// Generates per-article DEK, encrypts body, saves both layers, writes to event log.
    /// </summary>
    public async Task<Article> CreateAsync(string title, string treePath, List<string> tags, string plaintext, string? protectionHint = null)
    {
        if (string.IsNullOrWhiteSpace(title)) throw new ArgumentException("Title cannot be empty.");
        if (string.IsNullOrWhiteSpace(treePath) || !treePath.StartsWith('/'))
            throw new ArgumentException("Path must start with '/'.");
        // Reject "..", ".", "//", control chars before the path is persisted —
        // see TreePathCanonicalizer for rationale.
        treePath = TreePathCanonicalizer.Canonicalize(treePath);

        using var authoring = await eventLogger.BeginAuthoringAsync();
        var masterDek = session.GetMasterDek();
        Guid articleId = Guid.NewGuid();
        byte[] ciphertext, iv, encryptedDek, dekIv;
        try
        {
            (ciphertext, iv, encryptedDek, dekIv) = EnvelopeFraming.Article.SealNewText(articleId, plaintext, masterDek);
        }
        finally
        {
            Array.Clear(masterDek);
        }

        var lamportTs = clock.Tick();
        var identity = await nodeRepo.GetAsync();
        var now = DateTime.UtcNow;

        var article = new Article
        {
            Id = articleId,
            Title = title,
            TreePath = treePath,
            Status = "A",
            LamportTs = lamportTs,
            SourceNodeId = identity?.NodeId,
            CreatedAt = now,
            UpdatedAt = now,
            // Derive the protected flag from the body itself so a copied/imported BMBENC1 blob
            // (e.g. via CopyService) is never silently treated as plaintext.
            Protected = ProtectedContentCodec.IsProtected(plaintext),
            // Only carry a hint when the body is actually protected — a hint on a plaintext article
            // would be a confusing, meaningless dangling field.
            ProtectionHint = ProtectedContentCodec.IsProtected(plaintext) ? protectionHint : null
        };

        // Refused before anything is written where the caller may not write: the folder the write makes is written first.
        folderRepo.ThrowIfWriteDenied(treePath);

        var body = new EncryptedArticleBody
        {
            ArticleId = article.Id,
            Ciphertext = ciphertext,
            IV = iv,
            EncryptedDek = encryptedDek,
            DekIV = dekIv
        };

        // Precompute new-tag embeddings in memory before starting the SQLite transaction
        var precomputedEmbeddings = tags.Count > 0
            ? await conceptTagService.PrecomputeNewTagEmbeddingsAsync(tags)
            : null;

        using (var conn = connFactory.CreateConnection())
        using (var tx = conn.BeginWriteTransaction())
        {
            try
            {
                await PlaceAsync(article, tx);
                await articleRepo.CreateAsync(article, tx);
                await bodyRepo.UpsertAsync(body, tx);

                if (tags.Count > 0)
                {
                    await conceptTagService.SetForArticleAsync(article.Id, tags, precomputedEmbeddings, tx);
                }

                // Read tags back through the SAME transaction so the sync event carries the
                // DB-canonical name/casing, not whatever casing the caller happened to pass.
                var conceptTags = (await conceptTagService.GetByArticleIdAsync(article.Id, tx)).ToArray();

                await eventLogger.LogCreateAsync(article, body, conceptTags, tx);

                tx.Commit();
            }
            catch
            {
                try { tx.Rollback(); } catch { /* SQLite may have already auto-rolled back; don't mask the real failure */ }
                throw;
            }
        }
        folderRepo.FoldersCommitted();

        // No embedding-vector-cache invalidation here on purpose: this freshly-created Article's
        // EmbeddingProjection is never set above (embeddings are generated asynchronously, later,
        // by PendingEmbeddingProcessor), so the row lands with a NULL projection that the cache's
        // rebuild query (`WHERE embedding_projection IS NOT NULL`) would not pick up anyway. The
        // path that gives it a projection -- EmbeddingProjectionService.ProjectArticleAsync, via
        // ArticleRepository.UpdateEmbeddingUnscopedAsync -- invalidates incrementally. Invalidating
        // here would force a full corpus-wide cache rebuild (~150MB of SQLite reads at 100k
        // articles) on every create. Do not add this call -- see EmbeddingVectorCache's doc comment.
        eventLogger.SignalSync();

        await LinkOrphanMediaAsync(article.Id, plaintext);

        return article;
    }

    /// <summary>Returns metadata without decrypting the body. Pass includeDeleted:true to also
    /// return soft-deleted articles (still subject to folder-scope access checks).</summary>
    /// <summary>
    /// One authoring scope for an operation made of several writes (an import, a copy): refused up front, before anything is written,
    /// while the new metadata key of a DEK rotation is not published, and held until it ends so the rotation cannot commit between
    /// its steps. The single writes inside it enter their own scope, which is reentrant. See <see cref="IEventLogger.BeginAuthoringAsync"/>.
    /// </summary>
    public ValueTask<IDisposable> BeginAuthoringAsync() => eventLogger.BeginAuthoringAsync();

    public Task<Article?> GetMetadataAsync(Guid id, bool includeDeleted = false) => articleRepo.GetByIdAsync(id, includeDeleted);

    /// <summary>Decrypts and returns the article body. Requires an unlocked session.</summary>
    public async Task<string> GetContentAsync(Guid id)
    {
        var body = await bodyRepo.GetByArticleIdAsync(id);
        if (body == null) throw new KeyNotFoundException($"Article body {id} not found.");

        var articleDek = session.TryUnwrapWithCandidates(masterDek =>
            EnvelopeFraming.Article.UnwrapDek(id, body.EncryptedDek, body.DekIV, masterDek));
        try
        {
            return EnvelopeFraming.Article.DecryptBodyText(id, body.EncryptedDek, articleDek, body.Ciphertext, body.IV);
        }
        finally
        {
            Array.Clear(articleDek);
        }
    }

    /// <summary>
    /// Decrypts one historical version's body. A version row carries a byte-for-byte copy of the
    /// article body's wrapped DEK at snapshot time, so it is framed with the ARTICLE id and may
    /// still be wrapped under a retired master DEK right after a rotation — hence the candidate
    /// walk, the same as <see cref="GetContentAsync"/>. Requires an unlocked session.
    /// </summary>
    public string DecryptVersionContent(ArticleVersion version)
    {
        var articleDek = session.TryUnwrapWithCandidates(masterDek =>
            EnvelopeFraming.Article.UnwrapDek(version.ArticleId, version.EncryptedDek, version.DekIV, masterDek));
        try
        {
            return EnvelopeFraming.Article.DecryptBodyText(
                version.ArticleId, version.EncryptedDek, articleDek, version.Ciphertext, version.IV);
        }
        finally
        {
            Array.Clear(articleDek);
        }
    }

    /// <summary>
    /// Updates article metadata and/or body.
    /// If plaintext == null - body is not touched (DEK is preserved).
    /// If plaintext is provided - re-encrypted with the same DEK but a new IV.
    /// Nothing is written when nothing differs from what is stored.
    /// </summary>
    /// <param name="expectedVersion">The version the change is based on; a different current one refuses the write.</param>
    /// <exception cref="VersionConflictException">The article is no longer at <paramref name="expectedVersion"/>.</exception>
    public async Task UpdateAsync(
        Guid id,
        string? title = null,
        string? treePath = null,
        List<string>? tags = null,
        string? plaintext = null,
        string? protectionHint = null,
        bool updateHint = false,
        bool suppressVersion = false,
        string? expectedVersion = null)
    {
        // Before the article lock, always: a rotation waits for the scopes in flight and holds new ones back (spec 4.4).
        using var authoring = await eventLogger.BeginAuthoringAsync();
        using var _ = await ArticleWriteLock.AcquireAsync(id);
        var article = await LoadForWriteAsync(id, expectedVersion);
        await UpdateCoreAsync(article, title, treePath, tags, plaintext, protectionHint, updateHint, suppressVersion);
    }

    /// <summary>
    /// One save: text, title, folder, tags and a change of protection, checked against one version and written as one
    /// change and one event. Comments of an article whose protection changes are sealed by the caller afterwards
    /// (<see cref="CommentService.ReprotectAsync"/>).
    /// </summary>
    /// <returns>The article after the save and whether anything was written.</returns>
    public async Task<(Article Article, bool Changed)> SaveAsync(Guid id, ArticleSave save)
    {
        ArgumentNullException.ThrowIfNull(save);
        // Before the article lock, always: a rotation waits for the scopes in flight and holds new ones back (spec 4.4).
        using var authoring = await eventLogger.BeginAuthoringAsync();
        using var _ = await ArticleWriteLock.AcquireAsync(id);
        var article = await LoadForWriteAsync(id, save.ExpectedVersion);

        string? body = null;
        var hint = save.ProtectionHint;
        var updateHint = save.UpdateHint;
        var newProtection = false;
        var unprotect = false;

        switch (save.Protection)
        {
            case ProtectionChange.Keep when save.Content != null && !article.Protected:
                // A password says the caller takes the article for protected: readable text is not stored on that footing.
                if (!string.IsNullOrEmpty(save.Passphrase)) throw new InvalidOperationException("Article is not protected.");
                body = save.Content;
                break;

            case ProtectionChange.Keep when save.Content != null:
            {
                var passphrase = Required(save.Passphrase);
                // Verifying first means a typo cannot re-seal the article under a different password.
                var current = ProtectedContentCodec.Unwrap(await GetContentAsync(id), passphrase);
                if (current != save.Content) body = ProtectedContentCodec.Wrap(save.Content, passphrase);
                break;
            }

            case ProtectionChange.Enable:
            {
                if (article.Protected)
                    throw new InvalidOperationException("Article is already protected. Use change-passphrase instead.");
                // Media (images or attachments) is wrapped by the master DEK, not the article's passphrase (see
                // MediaService.CreateAsync's own guard, which blocks the reverse direction). Protecting an article that
                // has media would leave it readable without the passphrase.
                if ((await mediaRepo.GetByArticleIdAsync(id)).Count > 0)
                    throw new InvalidOperationException(
                        "This article has attached media (images or files); remove it before adding password protection.");
                var current = await GetContentAsync(id);
                if (ProtectedContentCodec.IsProtected(current))
                    throw new InvalidOperationException("Article body is already protected.");
                body = ProtectedContentCodec.Wrap(save.Content ?? current, Required(save.NewPassphrase));
                updateHint = newProtection = true;
                break;
            }

            case ProtectionChange.ChangePassphrase:
            {
                if (!article.Protected) throw new InvalidOperationException("Article is not protected.");
                var current = ProtectedContentCodec.Unwrap(await GetContentAsync(id), Required(save.Passphrase));
                body = ProtectedContentCodec.Wrap(save.Content ?? current, Required(save.NewPassphrase));
                updateHint = newProtection = true;
                break;
            }

            case ProtectionChange.Disable:
            {
                if (!article.Protected) throw new InvalidOperationException("Article is not protected.");
                var current = ProtectedContentCodec.Unwrap(await GetContentAsync(id), Required(save.Passphrase));
                body = save.Content ?? current;
                hint = null;
                updateHint = unprotect = true;
                break;
            }
        }

        var changed = await UpdateCoreAsync(article, save.Title, save.TreePath, save.Tags, body, hint, updateHint,
            suppressVersion: false, newProtection, unprotect);
        return (article, changed);

        static string Required(string? passphrase) =>
            string.IsNullOrEmpty(passphrase) ? throw new PassphraseRequiredException() : passphrase;
    }

    /// <summary>The article a write starts from, read under its write lock: every check of a write is made here.</summary>
    private async Task<Article> LoadForWriteAsync(Guid id, string? expectedVersion)
    {
        var article = await articleRepo.GetByIdAsync(id)
                      ?? throw new KeyNotFoundException($"Article {id} not found.");
        ThrowIfMirrored(article);
        if (expectedVersion != null && !ArticleVersionToken.Matches(expectedVersion, article))
            throw new VersionConflictException(article);
        return article;
    }

    // A mirror of another node's article belongs to its owner: a local change would never reach them and would make the
    // copy differ for good. Refused for every caller, the node itself included; the mirror's own writes do not pass here.
    private static void ThrowIfMirrored(Article article)
    {
        if (article.RemoteSubscriptionId != null) throw new ReadOnlyAccessException(article.TreePath);
    }

    private static void ThrowIfProtectedBody(Article article)
    {
        if (article.Protected) throw new PassphraseRequiredException();
    }

    /// <summary>
    /// The update itself, assuming the caller already holds this article's write lock. Exists so
    /// the read-modify-write operations below can hold ONE lock across both the read and the
    /// write - <see cref="ArticleWriteLock"/> is not reentrant, so they cannot call the public
    /// <see cref="UpdateAsync"/> from inside their own critical section.
    /// </summary>
    /// <param name="article">The row as read under the lock; it is changed to what was written.</param>
    /// <param name="plaintext">The body to store, as stored (for a protected article the sealed blob).</param>
    /// <param name="newProtection">Protection switched on or its password changed: no earlier text may remain.</param>
    /// <param name="unprotect">The one write that may put readable text in place of a protected body.</param>
    /// <returns>False when nothing differed and nothing was written.</returns>
    private async Task<bool> UpdateCoreAsync(
        Article article,
        string? title,
        string? treePath,
        List<string>? tags,
        string? plaintext,
        string? protectionHint,
        bool updateHint,
        bool suppressVersion,
        bool newProtection = false,
        bool unprotect = false,
        bool clearHistory = false)
    {
        var id = article.Id;
        var prevTitle = article.Title;
        var prevTreePath = article.TreePath;
        var wasProtected = article.Protected;
        var baseVersion = ArticleVersionToken.Of(article);

        // Same rule CreateAsync enforces: null means "keep the current title", but a provided
        // title may never be blank - a whitespace-only title is invisible in every tree/list
        // view that trims.
        if (title != null && string.IsNullOrWhiteSpace(title)) throw new ArgumentException("Title cannot be empty.");
        if (treePath != null) treePath = TreePathCanonicalizer.Canonicalize(treePath);
        // Readable text never replaces a sealed body by the way of an ordinary write.
        if (wasProtected && !unprotect && plaintext != null && !ProtectedContentCodec.IsProtected(plaintext))
            throw new PassphraseRequiredException();

        if (title == prevTitle) title = null;
        if (treePath == prevTreePath) treePath = null;
        if (tags != null && SameTags(await conceptTagService.GetByArticleIdAsync(id), tags)) tags = null;
        if (updateHint && protectionHint == article.ProtectionHint) updateHint = false;
        if (plaintext != null && await IsStoredBodyAsync(id, plaintext)) plaintext = null;
        if (title == null && treePath == null && tags == null && plaintext == null && !updateHint) return false;

        // A body that turns protected by any road counts as new protection.
        newProtection |= !wasProtected && plaintext != null && ProtectedContentCodec.IsProtected(plaintext);
        suppressVersion |= newProtection;

        if (title != null) article.Title = title;
        if (treePath != null)
        {
            folderRepo.ThrowIfWriteDenied(treePath);
            article.TreePath = treePath;
        }

        var identity = await nodeRepo.GetAsync();
        article.LamportTs = clock.Tick();
        article.SourceNodeId = identity?.NodeId;
        // Single clock read shared with the version snapshot below (if any) - bee_get_article_diff's
        // baseline rule ("earliest version with CreatedAt > baselineAt") depends on version.CreatedAt
        // never being later than the article.UpdatedAt from the SAME write. Two separate
        // DateTime.UtcNow calls straddling the DB round-trips in between reliably drift by ~1ms,
        // so a diff with baselineAt == that exact updatedAt would see the version as "created
        // after" and re-report the edit that produced it as pending.
        var now = DateTime.UtcNow;
        article.UpdatedAt = now;

        // Keep the protected flag in lock-step with the body content (the body is the source of
        // truth). Only touch it when the body is actually being rewritten.
        if (plaintext != null)
        {
            article.Protected = ProtectedContentCodec.IsProtected(plaintext);

        }
        if (updateHint)
            article.ProtectionHint = protectionHint;

        // Precompute new tag embeddings in memory before starting the SQLite transaction
        var precomputedTagEmbeddings = tags != null
            ? await conceptTagService.PrecomputeNewTagEmbeddingsAsync(tags)
            : null;

        EncryptedArticleBody? body = null;
        ArticleVersion? versionToCreate = null;

        if (plaintext != null)
        {
            var existingBody = await bodyRepo.GetByArticleIdAsync(id)
                   ?? throw new KeyNotFoundException($"Article body {id} not found.");

            // suppressVersion: skip snapshotting the CURRENT body. Set for new protection, where the
            // current body is pre-protection plaintext (or old-passphrase ciphertext) that must NOT
            // linger in history. The history is purged below, in the SAME transaction as the protected
            // body write — either both land or neither does, so there is never a window where a
            // protected article has a readable plaintext version.
            if (!suppressVersion)
            {
                // Read outside the transaction — safe because ArticleWriteLock already serializes
                // every writer to this article, in-process, for the whole call, the sync applier
                // (the other writer of version rows) included, so no other writer can race this read
                // against the eventual INSERT below.
                var maxVer = await versionRepo.GetMaxVersionNumberAsync(id);
                var actorName = actorProvider.ActorName ?? actorProvider.ActorType;
                var nodeDisplayName = identity?.DisplayName;
                var updatedBy = nodeDisplayName != null
                    ? $"{nodeDisplayName} / {actorName}"
                    : actorName;
                versionToCreate = new ArticleVersion
                {
                    Id = Guid.NewGuid(),
                    ArticleId = id,
                    VersionNumber = maxVer + 1,
                    Title = prevTitle,
                    TreePath = prevTreePath,
                    Ciphertext = existingBody.Ciphertext,
                    IV = existingBody.IV,
                    EncryptedDek = existingBody.EncryptedDek,
                    DekIV = existingBody.DekIV,
                    UpdatedBy = updatedBy,
                    CreatedAt = now
                };
            }

            // The existing row may still be wrapped under a retired master DEK (a rotation just
            // swapped keys), so unwrap it the way every reader does — current key first, then the
            // retired ones. The re-sealed row is always wrapped under the CURRENT key.
            var articleDek = session.TryUnwrapWithCandidates(candidateDek =>
                EnvelopeFraming.Article.UnwrapDek(id, existingBody.EncryptedDek, existingBody.DekIV, candidateDek));
            try
            {
                var masterDek = session.GetMasterDek();
                try
                {
                    var (ciphertext, iv, encryptedDek, dekIv) =
                        EnvelopeFraming.Article.SealText(id, plaintext, articleDek, masterDek);
                    body = new EncryptedArticleBody
                    {
                        ArticleId = id,
                        Ciphertext = ciphertext,
                        IV = iv,
                        EncryptedDek = encryptedDek,
                        DekIV = dekIv
                    };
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
        }
        else
        {
            body = await bodyRepo.GetByArticleIdAsync(id);
        }

        using (var conn = connFactory.CreateConnection())
        using (var tx = conn.BeginWriteTransaction())
        {
            try
            {
                // Same transaction as the write: a protected article or a clean-history move never keeps readable earlier text.
                if (newProtection || clearHistory)
                {
                    await versionRepo.DeleteOldVersionsAsync(id, 0, tx);
                    await versionRepo.DeleteConflictCopiesAsync(id, tx);
                }

                // Every write says which folder it saw, one that leaves the article where it is as well.
                await PlaceAsync(article, tx);
                await articleRepo.UpdateAsync(article, tx);

                if (tags != null)
                {
                    await conceptTagService.SetForArticleAsync(id, tags, precomputedTagEmbeddings, tx);
                }

                if (versionToCreate != null)
                {
                    await versionRepo.CreateAsync(versionToCreate, tx);
                    await versionRepo.DeleteOldVersionsAsync(id, 50, tx);
                }

                if (plaintext != null && body != null)
                {
                    await bodyRepo.UpsertAsync(body, tx);
                }

                // Read tags back through the SAME transaction so the sync event carries the
                // DB-canonical name/casing, not whatever casing the caller happened to pass.
                var conceptTags = (await conceptTagService.GetByArticleIdAsync(id, tx)).ToArray();

                await eventLogger.LogUpdateAsync(article, body, conceptTags, tx, baseVersion, newProtection);

                tx.Commit();
            }
            catch
            {
                try { tx.Rollback(); } catch { /* SQLite may have already auto-rolled back; don't mask the real failure */ }
                throw;
            }
        }

        folderRepo.FoldersCommitted();

        // No embedding-vector-cache invalidation for ordinary edits: this method never sets
        // `article.EmbeddingProjection` itself (the background processor re-embeds later).
        // The one exception is enabling protection: drop the article from the vector caches and
        // clear cached search results right away so its former text cannot surface in search or
        // related-article matching before the worker clears it (or permanently when generation is
        // disabled).
        if (newProtection)
        {
            articleRepo.InvalidateVectorCache();
            searchResultCache?.Clear();
        }
        eventLogger.SignalSync();

        if (plaintext != null)
            await LinkOrphanMediaAsync(id, plaintext);
        return true;
    }

    private async Task<bool> IsStoredBodyAsync(Guid id, string plaintext)
    {
        try
        {
            return plaintext == await GetContentAsync(id);
        }
        catch (System.Security.Cryptography.CryptographicException)
        {
            return false; // a body that does not open is replaced by the write, as it is on any change
        }
    }

    private static bool SameTags(IEnumerable<string> current, IEnumerable<string> requested) =>
        new HashSet<string>(current, StringComparer.OrdinalIgnoreCase)
            .SetEquals(requested.Where(t => !string.IsNullOrWhiteSpace(t)).Select(t => t.Trim()));

    /// <summary>
    /// Appends text to the end of an article's body, reading and writing under one lock.
    ///
    /// <para>
    /// Lives here rather than in the calling tool for a reason: a caller that fetched the body
    /// itself and then called <see cref="UpdateAsync"/> would leave a window between the two in
    /// which another writer's change lands and is then overwritten wholesale: of two appends
    /// arriving together, one would be silently dropped (recoverable only from version history).
    /// </para>
    /// </summary>
    /// <returns>The new body length, for the caller's confirmation message.</returns>
    public async Task<int> AppendAsync(Guid id, string text, string? expectedVersion = null)
    {
        // Before the article lock, always: a rotation waits for the scopes in flight and holds new ones back (spec 4.4).
        using var authoring = await eventLogger.BeginAuthoringAsync();
        using var _ = await ArticleWriteLock.AcquireAsync(id);
        var article = await LoadForWriteAsync(id, expectedVersion);
        ThrowIfProtectedBody(article);
        var content = await GetContentAsync(id);
        var newContent = content + "\n\n" + text;
        await UpdateCoreAsync(article, null, null, null, newContent, null, false, false);
        return newContent.Length;
    }

    /// <summary>Prepends text to an article's body. See <see cref="AppendAsync"/> for why it locks.</summary>
    /// <returns>The new body length.</returns>
    public async Task<int> PrependAsync(Guid id, string text, string? expectedVersion = null)
    {
        // Before the article lock, always: a rotation waits for the scopes in flight and holds new ones back (spec 4.4).
        using var authoring = await eventLogger.BeginAuthoringAsync();
        using var _ = await ArticleWriteLock.AcquireAsync(id);
        var article = await LoadForWriteAsync(id, expectedVersion);
        ThrowIfProtectedBody(article);
        var content = await GetContentAsync(id);
        var newContent = text + "\n\n" + content;
        await UpdateCoreAsync(article, null, null, null, newContent, null, false, false);
        return newContent.Length;
    }

    /// <summary>
    /// Replaces every occurrence of <paramref name="search"/> with <paramref name="replace"/>.
    /// See <see cref="AppendAsync"/> for why it locks.
    /// </summary>
    /// <param name="expectedCount">When given, the article is changed only if it holds exactly this many occurrences.</param>
    /// <returns>
    /// Occurrences replaced. Zero means the article was left completely untouched — no version
    /// snapshot, no updatedAt change, no event. With <paramref name="expectedCount"/>, a different number is the number
    /// found: nothing was changed either.
    /// </returns>
    public async Task<int> ReplaceInAsync(Guid id, string search, string replace, string? expectedVersion = null, int? expectedCount = null)
    {
        // Before the article lock, always: a rotation waits for the scopes in flight and holds new ones back (spec 4.4).
        using var authoring = await eventLogger.BeginAuthoringAsync();
        using var _ = await ArticleWriteLock.AcquireAsync(id);
        var article = await LoadForWriteAsync(id, expectedVersion);
        ThrowIfProtectedBody(article);
        var content = await GetContentAsync(id);

        int count = 0, idx = 0;
        while ((idx = content.IndexOf(search, idx, StringComparison.Ordinal)) >= 0)
        {
            count++;
            idx += search.Length;
        }
        if (count == 0 || (expectedCount is not null && count != expectedCount)) return count;

        await UpdateCoreAsync(article, null, null, null, content.Replace(search, replace), null, false, false);
        return count;
    }

    /// <summary>
    /// Adds tags to the article's CURRENT tag set, reading and writing under one lock — the MCP tool
    /// <c>bee_add_tags</c>. See <see cref="AppendAsync"/> for why a caller cannot do this itself.
    ///
    /// <para>
    /// A real change is an ordinary <see cref="UpdateCoreAsync"/>: the new tag set, the row's new version and
    /// the <c>article_update</c> event (carrying the FULL set) land in one transaction, and the repository's
    /// read-only-folder guard runs. Tags are part of the state a peer rebuilds from events, so a tag written
    /// any other way exists on one node only and is wiped by the next <c>article_update</c> from another.
    /// Two callers adding to one article at once both end up in the set: the second reads what the first wrote.
    /// </para>
    /// </summary>
    /// <returns>
    /// How many of <paramref name="names"/> were new to the article. Blank names, repeats within the input
    /// (case-insensitive) and tags the article already has do not count. Zero means the article was left
    /// completely untouched — no event, no version, no <c>updatedAt</c> change.
    /// </returns>
    /// <exception cref="KeyNotFoundException">The article does not exist or is not visible to the caller.</exception>
    public async Task<int> AddTagsAsync(Guid id, IEnumerable<string> names, string? expectedVersion = null)
    {
        ArgumentNullException.ThrowIfNull(names);
        // Before the article lock, always: a rotation waits for the scopes in flight and holds new ones back (spec 4.4).
        using var authoring = await eventLogger.BeginAuthoringAsync();
        using var _ = await ArticleWriteLock.AcquireAsync(id);

        // First, so that nothing about an article the caller may not see is read: the tag tables are not scope-filtered.
        var article = await LoadForWriteAsync(id, expectedVersion);

        var current = await conceptTagService.GetByArticleIdAsync(id);
        var present = new HashSet<string>(current, StringComparer.OrdinalIgnoreCase);
        // HashSet.Add is false for a name already there, so this also drops repeats within the input.
        var added = names.Where(n => !string.IsNullOrWhiteSpace(n)).Where(present.Add).ToList();
        if (added.Count == 0) return 0;

        await UpdateCoreAsync(article, null, null, [.. current, .. added], null, null, false, false);
        return added.Count;
    }

    /// <summary>
    /// Removes one tag (case-insensitive) from the article's current tag set, under one lock — the MCP tool
    /// <c>bee_remove_tag</c>. A real removal is an ordinary <see cref="UpdateCoreAsync"/> carrying the remaining
    /// set; see <see cref="AddTagsAsync"/> for why. The tag stays in the vocabulary.
    /// </summary>
    /// <returns>
    /// Whether the article had the tag. False means it was left completely untouched — no event, no version,
    /// no <c>updatedAt</c> change.
    /// </returns>
    /// <exception cref="KeyNotFoundException">The article does not exist or is not visible to the caller.</exception>
    public async Task<bool> RemoveTagAsync(Guid id, string name, string? expectedVersion = null)
    {
        ArgumentNullException.ThrowIfNull(name);
        // Before the article lock, always: a rotation waits for the scopes in flight and holds new ones back (spec 4.4).
        using var authoring = await eventLogger.BeginAuthoringAsync();
        using var _ = await ArticleWriteLock.AcquireAsync(id);

        var article = await LoadForWriteAsync(id, expectedVersion);

        var current = await conceptTagService.GetByArticleIdAsync(id);
        var remaining = current.Where(t => !string.Equals(t, name, StringComparison.OrdinalIgnoreCase)).ToList();
        if (remaining.Count == current.Count) return false;

        await UpdateCoreAsync(article, null, null, remaining, null, null, false, false);
        return true;
    }

    /// <summary>Soft-deletes an article.</summary>
    public async Task DeleteAsync(Guid id)
    {
        // Before the article lock, always: a rotation waits for the scopes in flight and holds new ones back (spec 4.4).
        using var authoring = await eventLogger.BeginAuthoringAsync();
        using var _ = await ArticleWriteLock.AcquireAsync(id);
        var existing = await articleRepo.GetByIdAsync(id);
        if (existing != null) ThrowIfMirrored(existing);
        else if (await articleRepo.GetByIdUnfilteredAsync(id, includeDeleted: true) is { Status: "D" })
        {
            // Deleted already: nothing to write, and an event sent now would name no folder. Who may ask at all is the
            // deletion's guard's to say, by the folder the article was deleted from; it finds no live row to delete.
            await articleRepo.SoftDeleteAsync(id, RowVersion.Of(0, null));
            return;
        }

        using (var conn = connFactory.CreateConnection())
        using (var tx = conn.BeginWriteTransaction())
        {
            try
            {
                await mediaRepo.SoftDeleteByArticleIdAsync(id, tx);
                // Log first, delete second: the log mints the version and the row has to carry
                // exactly it. Deleting first would mean inventing a version here and hoping the
                // logger picks the same one. Both writes are inside the caller's transaction, so
                // nothing is observable in between.
                var version = await eventLogger.LogDeleteAsync(id, tx, existing?.TreePath, existing?.FolderId);
                // A host that logs no events gives no version: the deletion still comes after what was written.
                if (version == default) version = RowVersion.Of(clock.Tick(), (await nodeRepo.GetAsync())?.NodeId);
                await articleRepo.SoftDeleteAsync(id, version, tx);
                if (existing != null)
                    await folderRepo.ApplyFolderTrashAsync(new ArticleFolderWrite(id, existing.TreePath, version)
                    {
                        FolderId = existing.FolderId,
                        FolderKey = existing.FolderId is { } folderId ? await folderRepo.FolderKeyAsync(folderId, tx) : null,
                    }, tx);

                tx.Commit();
            }
            catch
            {
                try { tx.Rollback(); } catch { /* SQLite may have already auto-rolled back; don't mask the real failure */ }
                throw;
            }
        }

        eventLogger.SignalSync();
    }

    /// <summary>
    /// List of article metadata, optionally filtered by tree path and/or a strict updatedAfter
    /// cutoff. ACL filtering and (when <paramref name="limit"/> is given) pagination both run in
    /// SQL — see <see cref="IArticleRepository.ListAsync"/>.
    /// </summary>
    public Task<List<Article>> ListAsync(string? treePath = null, DateTime? updatedAfter = null, int? limit = null, int offset = 0)
        => articleRepo.ListAsync(treePath, updatedAfter, limit, offset);

    /// <summary>Count-only companion to <see cref="ListAsync"/> — see <see cref="IArticleRepository.CountAsync"/>.</summary>
    public Task<int> CountAsync(string? treePath = null, DateTime? updatedAfter = null)
        => articleRepo.CountAsync(treePath, updatedAfter);

    /// <summary>Moves an article to another folder (tree_path only, no content re-signing).</summary>
    public Task MoveAsync(Guid id, string newPath, string? expectedVersion = null) =>
        UpdateAsync(id, treePath: newPath, expectedVersion: expectedVersion);

    /// <summary>
    /// Moves the article to <paramref name="newPath"/>; when <paramref name="clearHistory"/> is true,
    /// deletes previous version rows and suppresses snapshotting the old state in the same transaction.
    /// </summary>
    public async Task MoveAsync(Guid id, string newPath, bool clearHistory, string? expectedVersion = null)
    {
        if (!clearHistory)
        {
            await UpdateAsync(id, treePath: newPath, expectedVersion: expectedVersion);
            return;
        }
        using var authoring = await eventLogger.BeginAuthoringAsync();
        using var _ = await ArticleWriteLock.AcquireAsync(id);
        var article = await LoadForWriteAsync(id, expectedVersion);
        await UpdateCoreAsync(article, title: null, treePath: newPath, tags: null, plaintext: null,
            protectionHint: null, updateHint: false, suppressVersion: true, clearHistory: true);
    }

    public async Task<int> DeleteByPathAsync(string path)
    {
        using var authoring = await eventLogger.BeginAuthoringAsync();
        var articles = await articleRepo.ListAsync(path);
        foreach (var article in articles)
            await DeleteAsync(article.Id);
        return articles.Count;
    }

    /// <summary>The folder the article is written into, made where there is none, in the write's transaction.</summary>
    private async Task PlaceAsync(Article article, System.Data.IDbTransaction tx)
    {
        var version = RowVersion.Of(article.LamportTs, article.SourceNodeId);
        var place = await folderRepo.PlaceLocalWriteAsync(article.Id, article.TreePath, version, tx);
        (article.FolderId, article.TreePath) = (place.FolderId, place.Path);
    }

    private async Task LinkOrphanMediaAsync(Guid articleId, string body)
    {
        var mediaIds = MediaRefRegex().Matches(body)
            .Select(m => Guid.TryParse(m.Groups[1].Value, out var g) ? g : Guid.Empty)
            .Where(g => g != Guid.Empty)
            .Distinct()
            .ToList();
        await LinkOrphanMediaIdsAsync(articleId, mediaIds);
    }

    /// <summary>
    /// Links file attachments that were uploaded BEFORE their article existed (the "new article"
    /// page uploads them unlinked and hands their ids over on save). Unlike body images they are
    /// never referenced in the Markdown, so <see cref="LinkOrphanMediaAsync"/> can't find them.
    /// Only still-unlinked, active rows of kind "attachment" are taken — an id that already belongs
    /// to another article is ignored, never moved — and a protected article gets nothing (same
    /// rule as body media). <paramref name="uploadedBy"/> restricts it to rows that same caller
    /// uploaded, so an id learned from someone else can't be used to pull their file into a
    /// readable article; pass null only for a superadmin, who can see every unlinked row anyway.
    /// Anything left unlinked is swept by the orphan-media GC. Returns the ids actually linked.
    /// </summary>
    public async Task<List<Guid>> LinkAttachmentsAsync(Guid articleId, IEnumerable<Guid> mediaIds, string? uploadedBy)
    {
        var ids = mediaIds.Where(g => g != Guid.Empty).Distinct().ToList();
        if (ids.Count == 0) return [];
        using var authoring = await eventLogger.BeginAuthoringAsync();
        var target = await articleRepo.GetByIdAsync(articleId);
        if (target is null or { Protected: true }) return [];

        var lamportTs = clock.Tick();
        var identity = await nodeRepo.GetAsync();
        return await LinkAndLogAsync(articleId, lamportTs,
            tx => mediaRepo.LinkOrphanAttachmentsAsync(ids, articleId, uploadedBy, lamportTs, identity?.NodeId, tx));
    }

    private async Task LinkOrphanMediaIdsAsync(Guid articleId, List<Guid> mediaIds)
    {
        if (mediaIds.Count == 0) return;

        // A protected (second-layer passphrase) article must never gain attached media. Media is
        // wrapped by the MASTER DEK, not the article passphrase, so a body-embedded image linked
        // here would be readable without the passphrase — the exact guarantee
        // MediaService.CreateAsync refuses to undermine for directly-attached media. Embedding via
        // the body bypasses that check, so refuse it here too by leaving the media unlinked (it
        // stays an orphan and is swept by the media GC), so a protected article never carries a
        // master-DEK-readable attachment.
        var target = await articleRepo.GetByIdAsync(articleId);
        if (target is { Protected: true }) return;

        var lamportTs = clock.Tick();
        var identity = await nodeRepo.GetAsync();
        await LinkAndLogAsync(articleId, lamportTs,
            tx => mediaRepo.LinkOrphansToArticleAsync(mediaIds, articleId, lamportTs, identity?.NodeId, tx));
    }

    /// <summary>The links and their events are committed together: no attachment is linked here and unknown to the peers.</summary>
    private async Task<List<Guid>> LinkAndLogAsync(Guid articleId, long lamportTs, Func<IDbTransaction, Task<List<Guid>>> link)
    {
        List<Guid> linked;
        using (var conn = connFactory.CreateConnection())
        using (var tx = conn.BeginWriteTransaction())
        {
            linked = await link(tx);
            foreach (var id in linked)
                await eventLogger.LogMediaLinkAsync(id, articleId, lamportTs, tx);
            tx.Commit();
        }
        if (linked.Count > 0) eventLogger.SignalSync();
        return linked;
    }
}
