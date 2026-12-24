using System.Data;
using System.Text.Json;
using BeeMemoryBank.Core.Interfaces;
using BeeMemoryBank.Core.Models;
using BeeMemoryBank.Core.Services;
using BeeMemoryBank.Crypto;
using BeeMemoryBank.Sync.Metadata;
using BeeMemoryBank.Vault.Metadata;

namespace BeeMemoryBank.Sync;

/// <summary>
/// Records local operations to the event log with Ed25519 signature.
/// Used by ArticleService for every create/update/delete operation.
/// </summary>
public class EventLogger(
    INodeIdentityRepository nodeRepo,
    IEventLogRepository eventLogRepo,
    ILamportClock clock,
    IActorProvider actorProvider,
    ISyncTrigger syncTrigger,
    SessionService session,
    IBlobRepository blobRepo,
    // Step A (docs/design/step-a-spec.md 3.9): after this node applied the metadata activation it writes protocol 4 and
    // seals every content event with the key ring's current key. Without a policy it writes protocol 3, as 2.5.1 did.
    ISyncProtocolPolicy? protocolPolicy = null,
    IMetadataKeyRing? keyRing = null,
    // While a DEK rotation's new metadata key is not published, nothing is sealed (spec 4.4): the previous generation is one a
    // node the rotation left out can still open.
    IMetadataKeyPublishGate? publishGate = null,
    // Holds a DEK rotation's commit back while an operation that seals is in flight (spec 4.4), see BeginAuthoringAsync.
    AuthoringBarrier? barrier = null,
    // The folder history, so an article event can say which renames its writer knew of.
    IFolderRepository? folders = null) : IEventLogger
{
    public void SignalSync() => syncTrigger.Signal();

    /// <summary>
    /// Enters the authoring barrier and refuses, before the caller changed anything, while the new metadata key of the last DEK
    /// rotation is not published. Deliberately not <c>async</c>: the flow that counts the operation's nested scopes is raised in
    /// the caller's context, before the first await.
    /// </summary>
    public ValueTask<IDisposable> BeginAuthoringAsync()
    {
        var flow = Flow.Value;
        var nested = flow is not null && Volatile.Read(ref flow.Depth) > 0;
        if (nested) Interlocked.Increment(ref flow!.Depth);
        else { flow = new AuthoringFlow { Depth = 1 }; Flow.Value = flow; }
        var entering = barrier?.EnterShared() ?? new ValueTask<IDisposable>(NullAuthoringScope.Instance);
        return RefuseWhilePendingAsync(entering, flow, nested);
    }

    private async ValueTask<IDisposable> RefuseWhilePendingAsync(ValueTask<IDisposable> entering, AuthoringFlow flow, bool nested)
    {
        IDisposable? scope = null, eventWrite = null;
        try
        {
            scope = await entering;
            ThrowIfPublishPending();
            // The outermost scope of the flow takes the event-write admission that covers the whole operation; a nested one (a
            // copy, an import, a composite endpoint scope hold one outer scope over writes that each begin their own) is already
            // inside it. A nested call that queued a second admission instead would let a cutover block a write the cutover is
            // itself waiting for — both forever.
            eventWrite = nested ? null : await EventWriteGate.Instance.EnterAuthoringAsync();
            await CountFromTheLogAsync();
            return new AuthoringScope(scope, eventWrite, flow);
        }
        catch
        {
            eventWrite?.Dispose();
            LeaveFlow(flow);
            scope?.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Another process on this database has a clock of its own (the command line beside a running server). What it wrote is
    /// in the log, and what is written here next has to be above it: folder operations and article writes are put in order by
    /// Lamport time. A locked node writes nothing, and its database is not opened.
    /// </summary>
    private async Task CountFromTheLogAsync()
    {
        if (!session.IsUnlocked) return;
        var logged = await eventLogRepo.GetMaxLamportTimestampAsync();
        if (logged > clock.Current && logged < SnapshotJoin.MaxAcceptedLamport) clock.RaiseTo(logged);
    }

    // The authoring scopes of one logical flow, the way the barrier counts the shared scopes of one flow: a copy or an import
    // holds one outer scope over writes that each open their own, and only the outermost of them holds the event-write admission.
    // The flow object survives an await that fails (the slot must not keep a count the caller's context cannot see), which is why
    // the count lives here and not in the AsyncLocal slot itself.
    private sealed class AuthoringFlow
    {
        public int Depth;
    }

    private static readonly AsyncLocal<AuthoringFlow?> Flow = new();

    private static void LeaveFlow(AuthoringFlow flow)
    {
        if (Interlocked.Decrement(ref flow.Depth) == 0 && ReferenceEquals(Flow.Value, flow)) Flow.Value = null;
    }

    /// <summary>
    /// Keeps the metadata authoring barrier and the event-write admission together. A baseline
    /// snapshot excludes this scope before it starts its SQLite copy, so a local write cannot race
    /// that copy after it has passed the metadata-key check.
    /// </summary>
    private sealed class AuthoringScope(IDisposable metadataAuthoring, IDisposable? eventWrite, AuthoringFlow flow) : IDisposable
    {
        private int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            eventWrite?.Dispose();
            LeaveFlow(flow);
            metadataAuthoring.Dispose();
        }
    }

    /// <summary>Nothing is sealed between the DEK commit of a rotation and the publication of its new key (spec 4.4).</summary>
    private void ThrowIfPublishPending()
    {
        if (protocolPolicy is { SealsMetadata: true } && publishGate is { IsPending: true })
            throw new Core.Exceptions.MetadataKeyPublishPendingException();
    }

    /// <summary>
    /// Makes sure the bytes an event is about to reference exist in tbl_blob, in the caller's
    /// transaction, and returns their hash. For article bodies this is normally a no-op —
    /// ArticleBodyRepository.UpsertAsync already stored the blob in the same transaction — but
    /// doing it here too keeps one invariant in one place: an event this class writes never names
    /// a blob this node does not hold. For media it is the only insert: the file on disk is the
    /// media's home, and the blob row exists so the pusher can ship the bytes ahead of the event.
    /// </summary>
    private Task<string> EnsureBlobAsync(byte[] ciphertext, IDbTransaction? transaction) =>
        blobRepo.StoreAsync(ciphertext, transaction);

    private async Task<Guid?> FolderKeyAsync(Guid? folderId, IDbTransaction? transaction) =>
        folders != null && folderId is { } id ? await folders.FolderKeyAsync(id, transaction) : null;

    private async Task<string?> FolderBaseAsync(string treePath, IDbTransaction? transaction) =>
        folders != null && await folders.NewestRenameFromAsync(treePath, transaction) is { } renamed
            ? ArticleVersionToken.Format(renamed)
            : null;

    public async Task LogCreateAsync(Article article, EncryptedArticleBody body, string[] conceptTags, IDbTransaction? transaction = null)
    {
        var identity = await nodeRepo.GetAsync()
            ?? throw new InvalidOperationException("Node is not initialized.");

        var payload = new ArticleEventPayload(
            Title: article.Title,
            TreePath: article.TreePath,
            ConceptTags: conceptTags,
            CiphertextB64: null,
            IvB64: Convert.ToBase64String(body.IV),
            EncryptedDekB64: Convert.ToBase64String(body.EncryptedDek),
            DekIvB64: Convert.ToBase64String(body.DekIV),
            Status: article.Status,
            CreatedAt: article.CreatedAt,
            UpdatedAt: article.UpdatedAt,
            DekEpoch: identity.DekEpoch,
            Protected: article.Protected,
            ProtectionHint: article.ProtectionHint,
            CiphertextSha256: await EnsureBlobAsync(body.Ciphertext, transaction),
            FolderBase: await FolderBaseAsync(article.TreePath, transaction),
            FolderId: article.FolderId,
            FolderKey: await FolderKeyAsync(article.FolderId, transaction)
        );

        await AppendEventAsync(identity, EventTypes.ArticleCreate, article.Id, article.LamportTs,
            JsonSerializer.Serialize(payload), transaction: transaction);
    }

    public async Task LogUpdateAsync(Article article, EncryptedArticleBody? body, string[] conceptTags, IDbTransaction? transaction = null,
        string? baseVersion = null, bool protectionReset = false)
    {
        var identity = await nodeRepo.GetAsync()
            ?? throw new InvalidOperationException("Node is not initialized.");

        if (body == null) return;

        var payload = new ArticleEventPayload(
            Title: article.Title,
            TreePath: article.TreePath,
            ConceptTags: conceptTags,
            CiphertextB64: null,
            IvB64: Convert.ToBase64String(body.IV),
            EncryptedDekB64: Convert.ToBase64String(body.EncryptedDek),
            DekIvB64: Convert.ToBase64String(body.DekIV),
            Status: article.Status,
            CreatedAt: article.CreatedAt,
            UpdatedAt: article.UpdatedAt,
            DekEpoch: identity.DekEpoch,
            Protected: article.Protected,
            ProtectionHint: article.ProtectionHint,
            CiphertextSha256: await EnsureBlobAsync(body.Ciphertext, transaction),
            BaseVersion: baseVersion,
            ProtectionReset: protectionReset ? true : null,
            FolderBase: await FolderBaseAsync(article.TreePath, transaction),
            FolderId: article.FolderId,
            FolderKey: await FolderKeyAsync(article.FolderId, transaction)
        );

        await AppendEventAsync(identity, EventTypes.ArticleUpdate, article.Id, article.LamportTs,
            JsonSerializer.Serialize(payload), transaction: transaction);
    }

    public async Task<RowVersion> LogDeleteAsync(Guid articleId, IDbTransaction? transaction = null, string? treePath = null,
        Guid? folderId = null)
    {
        var identity = await nodeRepo.GetAsync()
            ?? throw new InvalidOperationException("Node is not initialized.");

        var lamportTs = clock.Tick();
        var payload = new ArticleDeletePayload(DeletedAt: DateTime.UtcNow, TreePath: treePath, FolderId: folderId,
            FolderKey: await FolderKeyAsync(folderId, transaction));

        await AppendEventAsync(identity, EventTypes.ArticleDelete, articleId, lamportTs,
            JsonSerializer.Serialize(payload), transaction: transaction);

        return new RowVersion(lamportTs, identity.NodeId);
    }

    public async Task<RowVersion> LogWhitelistAddAsync(WhitelistEntry entry, Guid? eventId = null)
    {
        var identity = await nodeRepo.GetAsync()
            ?? throw new InvalidOperationException("Node is not initialized.");

        var rawNormalized = OwnershipKinds.NormalizeOrNull(entry.Ownership);
        if (entry.NodeId == identity.NodeId && OwnershipKinds.IsKnown(rawNormalized))
            throw new InvalidOperationException("A node cannot change its own ownership.");

        var (normalizedOwnership, ownerPersonId, ownerLabel) =
            OwnershipKinds.Resolve(rawNormalized, entry.OwnerPersonId, entry.OwnerLabel);
        // If personal was passed without an owner, downgrade explicitly to "unknown" in the payload;
        // an already-unknown row omits ownership so it does not clobber another node's explicit answer.
        var downgradedInvalidPersonal = rawNormalized == OwnershipKinds.Personal && normalizedOwnership == OwnershipKinds.Unknown;
        var includeOwnership = OwnershipKinds.IsKnown(normalizedOwnership) || downgradedInvalidPersonal;
        var lamportTs = clock.Tick();
        var payload = new WhitelistAddPayload(
            NodeId: entry.NodeId,
            DisplayName: entry.DisplayName,
            PublicKeyB64: Convert.ToBase64String(entry.Ed25519PublicKey),
            ApiAddress: entry.ApiAddress,
            CanGenerateEmbeddings: entry.CanGenerateEmbeddings,
            IsSuperadmin: entry.IsSuperadmin,
            TlsSpki: entry.TlsSpki,
            TlsTrust: entry.TlsTrust,
            Ownership: includeOwnership ? normalizedOwnership : null,
            OwnerPersonId: ownerPersonId,
            OwnerLabel: ownerLabel);

        await AppendEventAsync(identity, EventTypes.WhitelistAdd, null, lamportTs,
            JsonSerializer.Serialize(payload), eventId: eventId);

        return new RowVersion(lamportTs, identity.NodeId);
    }

    public async Task<RowVersion> LogWhitelistRevokeAsync(Guid nodeId)
    {
        var identity = await nodeRepo.GetAsync()
            ?? throw new InvalidOperationException("Node is not initialized.");

        var lamportTs = clock.Tick();
        var payload = new WhitelistRevokePayload(NodeId: nodeId);

        await AppendEventAsync(identity, EventTypes.WhitelistRevoke, null, lamportTs,
            JsonSerializer.Serialize(payload));

        return new RowVersion(lamportTs, identity.NodeId);
    }

    public async Task<RowVersion> LogWhitelistUpdateAsync(Guid nodeId, string? apiAddress, string? displayName, bool? isSuperadmin = null, string? tlsSpki = null, string? tlsTrust = null, string? ownership = null, Guid? ownerPersonId = null, string? ownerLabel = null)
    {
        var identity = await nodeRepo.GetAsync()
            ?? throw new InvalidOperationException("Node is not initialized.");

        string? normalizedOwnership = null;
        Guid? resolvedPersonId = null;
        string? resolvedLabel = null;
        if (ownership is not null)
        {
            var rawNormalized = OwnershipKinds.NormalizeOrNull(ownership)
                ?? throw new ArgumentException($"Invalid ownership kind '{ownership}'.", nameof(ownership));
            if (nodeId == identity.NodeId)
                throw new InvalidOperationException("A node cannot change its own ownership.");
            (normalizedOwnership, resolvedPersonId, resolvedLabel) =
                OwnershipKinds.Resolve(rawNormalized, ownerPersonId, ownerLabel);
        }

        var lamportTs = clock.Tick();
        var payload = new WhitelistUpdatePayload(
            NodeId: nodeId,
            ApiAddress: apiAddress,
            DisplayName: displayName,
            IsSuperadmin: isSuperadmin,
            TlsSpki: tlsSpki,
            TlsTrust: tlsTrust,
            Ownership: normalizedOwnership,
            OwnerPersonId: resolvedPersonId,
            OwnerLabel: resolvedLabel);

        await AppendEventAsync(identity, EventTypes.WhitelistUpdate, null, lamportTs,
            JsonSerializer.Serialize(payload));

        return new RowVersion(lamportTs, identity.NodeId);
    }

    public async Task LogCommentCreateAsync(Comment comment, IDbTransaction? transaction = null)
    {
        var identity = await nodeRepo.GetAsync()
            ?? throw new InvalidOperationException("Node is not initialized.");

        var lamportTs = clock.Tick();
        var payload = new CommentEventPayload(
            CommentId: comment.CommentId,
            ArticleId: comment.ArticleId,
            Text: comment.Encrypted ? "" : comment.Text,
            CreatedAt: comment.CreatedAt,
            CiphertextB64: comment.Ciphertext != null ? Convert.ToBase64String(comment.Ciphertext) : null,
            IvB64: comment.IV != null ? Convert.ToBase64String(comment.IV) : null,
            Encrypted: comment.Encrypted);

        await AppendEventAsync(identity, EventTypes.CommentCreate, comment.ArticleId, lamportTs,
            JsonSerializer.Serialize(payload), transaction: transaction);
    }

    public async Task LogCommentDeleteAsync(Guid commentId, IDbTransaction? transaction = null)
    {
        var identity = await nodeRepo.GetAsync()
            ?? throw new InvalidOperationException("Node is not initialized.");

        var lamportTs = clock.Tick();
        var payload = new CommentDeletePayload(CommentId: commentId);

        await AppendEventAsync(identity, EventTypes.CommentDelete, null, lamportTs,
            JsonSerializer.Serialize(payload), transaction: transaction);
    }

    public async Task LogFolderCreateAsync(Core.Models.Folder folder, IDbTransaction? transaction = null)
    {
        var identity = await nodeRepo.GetAsync()
            ?? throw new InvalidOperationException("Node is not initialized.");

        var payload = new FolderCreatePayload(
            FolderId: folder.Id,
            Path: folder.Path,
            Name: folder.Name,
            ParentPath: folder.ParentPath,
            CreatedAt: folder.CreatedAt,
            UpdatedAt: folder.UpdatedAt);

        await AppendEventAsync(identity, EventTypes.FolderCreate, null, folder.LamportTs,
            JsonSerializer.Serialize(payload), folder.Path, transaction: transaction);
    }

    public async Task LogFolderRenameAsync(Guid folderId, string oldPath, string newPath, string newName,
        string? newParentPath, long lamportTs, DateTime updatedAt, IDbTransaction? transaction = null)
    {
        var identity = await nodeRepo.GetAsync()
            ?? throw new InvalidOperationException("Node is not initialized.");

        var payload = new FolderRenamePayload(
            FolderId: folderId,
            OldPath: oldPath,
            NewPath: newPath,
            NewName: newName,
            NewParentPath: newParentPath,
            UpdatedAt: updatedAt,
            Kind: ParentOf(oldPath) == ParentOf(newPath) ? "rename" : "move",
            FolderKey: await FolderKeyAsync(folderId, transaction));

        await AppendEventAsync(identity, EventTypes.FolderRename, null, lamportTs,
            JsonSerializer.Serialize(payload), newPath, transaction: transaction);
    }

    private static string ParentOf(string path) => path[..Math.Max(path.LastIndexOf('/'), 0)];

    public async Task<RowVersion> LogFolderDeleteAsync(Guid folderId, string path, DateTime deletedAt, IDbTransaction? transaction = null)
    {
        var identity = await nodeRepo.GetAsync()
            ?? throw new InvalidOperationException("Node is not initialized.");

        var lamportTs = clock.Tick();
        var payload = new FolderDeletePayload(
            FolderId: folderId,
            Path: path,
            DeletedAt: deletedAt,
            FolderKey: await FolderKeyAsync(folderId, transaction));

        await AppendEventAsync(identity, EventTypes.FolderDelete, null, lamportTs,
            JsonSerializer.Serialize(payload), path, transaction: transaction);

        return new RowVersion(lamportTs, identity.NodeId);
    }

    public async Task LogMediaCreateAsync(Media media, byte[] ciphertext, IDbTransaction? transaction = null)
    {
        var identity = await nodeRepo.GetAsync()
            ?? throw new InvalidOperationException("Node is not initialized.");

        var lamportTs = clock.Tick();
        var payload = new MediaEventPayload(
            MediaId: media.Id,
            ArticleId: media.ArticleId,
            FileName: media.FileName,
            ContentType: media.ContentType,
            FileSize: media.FileSize,
            CiphertextB64: null,
            IvB64: Convert.ToBase64String(media.IV),
            EncryptedDekB64: Convert.ToBase64String(media.EncryptedDek),
            DekIvB64: Convert.ToBase64String(media.DekIV),
            CreatedAt: media.CreatedAt,
            Kind: media.Kind,
            CiphertextSha256: await EnsureBlobAsync(ciphertext, transaction));

        await AppendEventAsync(identity, EventTypes.MediaCreate, null, lamportTs,
            JsonSerializer.Serialize(payload), transaction: transaction);
    }

    public async Task LogMediaDeleteAsync(Guid mediaId, IDbTransaction? transaction = null)
    {
        var identity = await nodeRepo.GetAsync()
            ?? throw new InvalidOperationException("Node is not initialized.");

        var lamportTs = clock.Tick();
        var payload = new MediaDeletePayload(MediaId: mediaId, DeletedAt: DateTime.UtcNow);

        await AppendEventAsync(identity, EventTypes.MediaDelete, null, lamportTs,
            JsonSerializer.Serialize(payload), transaction: transaction);
    }

    public async Task<RowVersion> LogConceptTagRenameAsync(string oldName, string newName, IDbTransaction? transaction = null)
    {
        var identity = await nodeRepo.GetAsync()
            ?? throw new InvalidOperationException("Node is not initialized.");

        var lamportTs = clock.Tick();
        var payload = new ConceptTagRenamePayload(OldName: oldName, NewName: newName);

        await AppendEventAsync(identity, EventTypes.ConceptTagRename, Guid.Empty, lamportTs,
            JsonSerializer.Serialize(payload), transaction: transaction);
        return new RowVersion(lamportTs, identity.NodeId);
    }

    public async Task<RowVersion> LogConceptTagMergeAsync(string source, string target, IDbTransaction? transaction = null)
    {
        var identity = await nodeRepo.GetAsync()
            ?? throw new InvalidOperationException("Node is not initialized.");

        var lamportTs = clock.Tick();
        var payload = new ConceptTagMergePayload(Source: source, Target: target);

        await AppendEventAsync(identity, EventTypes.ConceptTagMerge, Guid.Empty, lamportTs,
            JsonSerializer.Serialize(payload), transaction: transaction);
        return new RowVersion(lamportTs, identity.NodeId);
    }

    public async Task<RowVersion> LogConceptTagDeleteAsync(string name, IDbTransaction? transaction = null)
    {
        var identity = await nodeRepo.GetAsync()
            ?? throw new InvalidOperationException("Node is not initialized.");

        var lamportTs = clock.Tick();
        var payload = new ConceptTagDeletePayload(Name: name);

        await AppendEventAsync(identity, EventTypes.ConceptTagDelete, Guid.Empty, lamportTs,
            JsonSerializer.Serialize(payload), transaction: transaction);
        return new RowVersion(lamportTs, identity.NodeId);
    }

    public async Task LogMediaLinkAsync(Guid mediaId, Guid articleId, long lamportTs, IDbTransaction? transaction = null)
    {
        var identity = await nodeRepo.GetAsync();
        if (identity == null) return;
        var payload = new MediaLinkEventPayload(mediaId, articleId);
        await AppendEventAsync(identity, EventTypes.MediaLink, articleId, lamportTs,
            JsonSerializer.Serialize(payload), transaction: transaction);
    }

    public async Task LogHardDeleteAsync(string entityType, string entityIdentifier, long lamportTs, IDbTransaction? transaction = null,
        HardDeleteScope? scope = null)
    {
        var identity = await nodeRepo.GetAsync()
            ?? throw new InvalidOperationException("Node is not initialized.");

        var payload = new HardDeleteEventPayload(
            EntityType: entityType,
            EntityIdentifier: entityIdentifier,
            DeletedAt: DateTime.UtcNow,
            FolderPath: scope?.FolderPath,
            FolderStatus: scope?.FolderStatus,
            FolderIds: scope?.FolderIds,
            ArticleIds: scope?.ArticleIds,
            DeadFolders: scope?.DeadFolders);

        await AppendEventAsync(identity, EventTypes.HardDelete, null, lamportTs,
            JsonSerializer.Serialize(payload), entityIdentifier, transaction);
    }

    /// <param name="changedAt">
    /// The instant the caller recorded as this node's own last password change. Passed in rather
    /// than read from the clock here so the two agree exactly: the receiving applier drops a
    /// notice whose ChangedAt is at or before the recipient's own last change, and a second
    /// UtcNow would make this node's broadcast strictly later than what it stored about itself.
    /// </param>
    public async Task LogMasterPasswordChangedAsync(DateTime changedAt)
    {
        var identity = await nodeRepo.GetAsync()
            ?? throw new InvalidOperationException("Node is not initialized.");

        var lamportTs = clock.Tick();
        var payload = new MasterPasswordChangedPayload(
            ChangedAt: changedAt,
            NodeName: identity.DisplayName);

        await AppendEventAsync(identity, EventTypes.MasterPasswordChanged, null, lamportTs,
            JsonSerializer.Serialize(payload));
    }

    public async Task<bool> LogPersonRemovedAsync(Guid personId, string outcome, DateTime removedAt, Guid eventId)
    {
        if (outcome is not ("deleted" or "demoted"))
            throw new ArgumentException("The outcome of a removal is deleted or demoted.", nameof(outcome));
        if (await eventLogRepo.ExistsAsync(eventId)) return false;

        var identity = await nodeRepo.GetAsync()
            ?? throw new InvalidOperationException("Node is not initialized.");
        var payload = new PersonRemovedPayload(personId.ToString("D"), outcome, removedAt.ToUniversalTime());
        await AppendEventAsync(identity, EventTypes.PersonRemoved, null, clock.Tick(), JsonSerializer.Serialize(payload), eventId: eventId);
        return true;
    }

    public async Task<long> LogOffboardingStateAsync(Guid processId, Guid personId, Guid accountsNodeId, Guid driverNodeId, string target, int step,
        DateTime startedAt, DateTime? closedAt, string? outcome)
    {
        var identity = await nodeRepo.GetAsync()
            ?? throw new InvalidOperationException("Node is not initialized.");
        var lamportTs = clock.Tick();
        var payload = new OffboardingStatePayload(processId.ToString("D"), personId.ToString("D"), accountsNodeId.ToString("D"),
            driverNodeId.ToString("D"), target, step, startedAt.ToUniversalTime(), closedAt?.ToUniversalTime(), outcome);
        await AppendEventAsync(identity, EventTypes.OffboardingState, null, lamportTs,
            JsonSerializer.Serialize(payload, new JsonSerializerOptions { DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull }));
        return lamportTs;
    }

    public async Task LogNodeRekeyRequestAsync(Guid processId, IReadOnlyList<Guid> nodes)
    {
        if (nodes.Count == 0) throw new ArgumentException("A request names at least one node.", nameof(nodes));
        var identity = await nodeRepo.GetAsync()
            ?? throw new InvalidOperationException("Node is not initialized.");
        var payload = new NodeRekeyRequestPayload(processId.ToString("D"), EventApplier.RemovalRekeyReason(processId),
            nodes.Distinct().OrderBy(n => n).Select(n => n.ToString("D")).ToList());
        await AppendEventAsync(identity, EventTypes.NodeRekeyRequest, null, clock.Tick(), JsonSerializer.Serialize(payload));
    }

    public async Task LogSnapshotCheckpointAsync(long cpSeq, int eventsRemoved, string snapshotFileName, string snapshotSha256, string? prevCheckpointSha256, DateTime producedAt)
    {
        var identity = await nodeRepo.GetAsync()
            ?? throw new InvalidOperationException("Node is not initialized.");

        var lamportTs = clock.Tick();
        var payload = new SnapshotCheckpointPayload(
            CpSeq: cpSeq,
            EventsRemoved: eventsRemoved,
            SnapshotFileName: snapshotFileName,
            SnapshotSha256: snapshotSha256,
            PrevCheckpointSha256: prevCheckpointSha256,
            ProducedAt: producedAt);

        await AppendEventAsync(identity, EventTypes.SnapshotCheckpoint, null, lamportTs,
            JsonSerializer.Serialize(payload));
    }

    private async Task AppendEventAsync(
        NodeIdentity identity,
        string eventType,
        Guid? articleId,
        long lamportTs,
        string payloadJson,
        string? entityId = null,
        IDbTransaction? transaction = null,
        Guid? eventId = null)
    {
        var now = DateTime.UtcNow;
        var evt = new SyncEvent
        {
            EventId = eventId ?? Guid.NewGuid(),
            NodeId = identity.NodeId,
            LamportTs = lamportTs,
            EventType = eventType,
            ArticleId = articleId,
            // Derived, never supplied: the same rule the receiving side applies in EventApplier,
            // so what we write locally and what a peer reconstructs from the signed fields cannot
            // drift apart. The entityId parameter stays only as the caller's declaration of intent
            // — it is cross-checked below.
            EntityId = EventEntityId.Derive(eventType, articleId, payloadJson),
            Payload = payloadJson,
            Signature = [],
            // What this node declares: 3 until it applied the metadata activation, 4 after (control events stay clear).
            ProtocolVersion = protocolPolicy?.Declared ?? SyncProtocolVersion.Current,
            CreatedAt = now,
            ActorType = actorProvider.ActorType,
            ActorName = actorProvider.ActorName,
            ViaAgentName = actorProvider.ViaAgentName
        };

        // A caller that names an entity the payload does not is writing an event whose identity a
        // peer will reconstruct differently — the hard-delete gate would then key on one value here
        // and another there. That is a bug in the caller, and a silent one, so refuse it at the
        // source rather than shipping an event nobody can agree about.
        if (entityId != null && entityId != evt.EntityId)
            throw new InvalidOperationException(
                $"Event of type {eventType} was given entity id '{entityId}', but its signed fields " +
                $"derive '{evt.EntityId ?? "(none)"}'. Put the identifier in the payload instead.");

        // The source half of the authorship ban (plan 3.2; EventApplier enforces the receiving
        // half): a blind node authors nothing. Refusing here keeps a stray local write on a blind
        // node from entering its log, where every peer that pulls it would reject it again. This
        // is also why event signing has no v=2 (external key) branch — only blind nodes have one.
        if (BlindNodeId.IsBlind(identity.NodeId))
            throw new InvalidOperationException(
                $"Refusing to log a {eventType} event: this is a blind node, and blind nodes never author events.");

        // After activation a content event travels sealed (spec 3.9): the event just built is the inner one, the row
        // written and signed is the outer `sealed` event. This node's own activity views keep the inner type and article
        // as local columns, the entity id and actor columns as before; none of them is ever served.
        var written = evt;
        EventRowLocal? local = null;
        // Sealing and appending are one step as far as a DEK rotation is concerned (spec 4.4): the rotation cannot commit between
        // them, or the row would be appended under a generation the rotation retired. Reentrant when the caller's operation holds it.
        IDisposable? authoring = null;
        try
        {
            if (protocolPolicy is { SealsMetadata: true } && EventClasses.IsSealable(eventType))
            {
                authoring = await BeginAuthoringAsync();
                written = Seal(evt);
                local = new EventRowLocal(LocalType: evt.EventType, LocalArticleId: evt.ArticleId);
            }

            var sigPayload = EventSignature.BuildPayload(written);
            written.Signature = await NodeIdentityVault.SignWithIdentityOrGetDekRetryAsync(
                identity, nodeRepo, session.GetMasterDek, sigPayload);

            await eventLogRepo.AppendAsync(written, transaction, local);
            if (transaction == null)
            {
                syncTrigger.Signal();
            }
        }
        finally
        {
            authoring?.Dispose();
        }
    }

    /// <summary>
    /// The outer event of a content event (spec 3.9), sealed with the current key (spec 4.8). No key this node can open:
    /// the write fails. Clear content is never written after activation.
    /// </summary>
    private SyncEvent Seal(SyncEvent inner)
    {
        if (keyRing?.Current is not { } current)
            throw new InvalidOperationException(
                $"Refusing to log a {inner.EventType} event: metadata is encrypted on this network and this node holds no metadata key it can open now.");
        var eventKey = keyRing.DeriveKey(current.KeyId, MetadataKeyCrypto.EventKeyInfo, ReadOnlySpan<byte>.Empty);
        try
        {
            var outer = MetadataEnvelope.Seal(inner, current.KeyId, eventKey);
            outer.EntityId = inner.EntityId;
            outer.ActorType = inner.ActorType;
            outer.ActorName = inner.ActorName;
            outer.ViaAgentName = inner.ViaAgentName;
            return outer;
        }
        finally
        {
            System.Security.Cryptography.CryptographicOperations.ZeroMemory(eventKey);
        }
    }
}
