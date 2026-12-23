using System.Text.Json;
using BeeMemoryBank.Core.Models;
using BeeMemoryBank.Core.Services;
using BeeMemoryBank.Storage;
using BeeMemoryBank.Storage.Sqlite;
using Dapper;

namespace BeeMemoryBank.Sync.Tests;

/// <summary>
/// Tests EventApplier: applying events from a remote node.
/// Scenario: NodeA creates articles and events, NodeB applies them.
/// </summary>
public class EventApplierTests : IAsyncLifetime
{
    // NodeA — event source
    private SyncTestFixture _nodeA = null!;
    // NodeB — applies events
    private SyncTestFixture _nodeB = null!;

    public async Task InitializeAsync()
    {
        _nodeA = new ConcreteFixture();
        await _nodeA.InitializeAsync();
        await _nodeA.InitService.InitializeAsync("admin", "NodeA", "passwordA");
        await _nodeA.Session.UnlockAsync("passwordA");

        _nodeB = new ConcreteFixture();
        await _nodeB.InitializeAsync();
        await _nodeB.InitService.InitializeAsync("admin", "NodeB", "passwordB");
        await _nodeB.Session.UnlockAsync("passwordB");

        // NodeA adds NodeB to its whitelist (and vice versa)
        await CrossAddToWhitelists();
    }

    private async Task CrossAddToWhitelists()
    {
        var identityA = (await _nodeA.NodeRepo.GetAsync())!;
        var identityB = (await _nodeB.NodeRepo.GetAsync())!;
        var now = DateTime.UtcNow;

        // NodeB adds NodeA to whitelist so NodeB can apply events from NodeA
        await _nodeB.WhitelistRepo.CreateAsync(new WhitelistEntry
        {
            NodeId = identityA.NodeId,
            DisplayName = identityA.DisplayName,
            Ed25519PublicKey = identityA.Ed25519PublicKey,
            Status = "A", CreatedAt = now, UpdatedAt = now
        });

        // NodeA adds NodeB to whitelist (symmetric)
        await _nodeA.WhitelistRepo.CreateAsync(new WhitelistEntry
        {
            NodeId = identityB.NodeId,
            DisplayName = identityB.DisplayName,
            Ed25519PublicKey = identityB.Ed25519PublicKey,
            Status = "A", CreatedAt = now, UpdatedAt = now
        });
    }

    public async Task DisposeAsync()
    {
        await _nodeA.DisposeAsync();
        await _nodeB.DisposeAsync();
    }

    // ───────────────────── Main scenarios ─────────────────────

    [Fact]
    public async Task ValidEvent_AppliesChanges()
    {
        var article = await _nodeA.ArticleService.CreateAsync("Test", "/Root", [], "body");
        var events = await _nodeA.EventLogRepo.GetAfterSequenceAsync(0);

        await _nodeB.ApplyFromAsync(_nodeA, events[0]);

        var applied = await _nodeB.ArticleRepo.GetByIdAsync(article.Id);
        applied.Should().NotBeNull();
        applied!.Title.Should().Be("Test");
    }

    [Fact]
    public async Task ValidEvent_Idempotent()
    {
        var article = await _nodeA.ArticleService.CreateAsync("A", "/", [], "x");
        var events = await _nodeA.EventLogRepo.GetAfterSequenceAsync(0);

        await _nodeB.ApplyFromAsync(_nodeA, events[0]);
        await _nodeB.ApplyFromAsync(_nodeA, events[0]); // second time — no-op

        var articles = await _nodeB.ArticleRepo.ListAsync();
        articles.Should().ContainSingle(a => a.Id == article.Id);
    }

    [Fact]
    public async Task InvalidSignature_Throws()
    {
        await _nodeA.ArticleService.CreateAsync("A", "/", [], "x");
        var events = await _nodeA.EventLogRepo.GetAfterSequenceAsync(0);

        // Tamper with signature
        var tampered = events[0];
        tampered.Signature[0] ^= 0xFF;

        var act = () => _nodeB.ApplyFromAsync(_nodeA, tampered);
        await act.Should().ThrowAsync<InvalidDataException>();
    }

    [Fact]
    public async Task NodeNotInWhitelist_Throws()
    {
        // NodeA creates an event
        await _nodeA.ArticleService.CreateAsync("A", "/", [], "x");
        var events = await _nodeA.EventLogRepo.GetAfterSequenceAsync(0);

        // NodeC (unknown node) — use NodeA as source but change NodeId
        var spoofed = events[0];
        spoofed.NodeId = Guid.NewGuid(); // unknown nodeId

        var act = () => _nodeB.ApplyFromAsync(_nodeA, spoofed);
        await act.Should().ThrowAsync<UnauthorizedAccessException>();
    }

    [Fact]
    public async Task WrongProtocolVersion_Throws()
    {
        await _nodeA.ArticleService.CreateAsync("A", "/", [], "x");
        var events = await _nodeA.EventLogRepo.GetAfterSequenceAsync(0);

        var badVersion = events[0];
        badVersion.ProtocolVersion = 99;

        var act = () => _nodeB.ApplyFromAsync(_nodeA, badVersion);
        await act.Should().ThrowAsync<NotSupportedException>();
    }

    [Fact]
    public async Task ArticleCreate_WritesEventLog_OnNodeA()
    {
        await _nodeA.ArticleService.CreateAsync("Article", "/Dev", ["c#"], "code");

        var events = await _nodeA.EventLogRepo.GetAfterSequenceAsync(0);
        events.Should().ContainSingle(e => e.EventType == EventTypes.ArticleCreate);
    }

    // ───────────────────── ConflictResolver via EventApplier ─────────────────────

    [Fact]
    public async Task ConflictResolver_HigherLamport_Wins()
    {
        // NodeA creates article → NodeB applies → both know the article
        var article = await _nodeA.ArticleService.CreateAsync("Original", "/", [], "original");
        var createEvents = await _nodeA.EventLogRepo.GetAfterSequenceAsync(0);
        await _nodeB.ApplyFromAsync(_nodeA, createEvents[0]);

        // NodeB updates title (after apply, NodeB clock is higher → LamportTs is higher)
        await _nodeB.ArticleService.UpdateAsync(article.Id, title: "Version B");
        var bEvents = await _nodeB.EventLogRepo.GetAfterSequenceAsync(0);

        // NodeA also updates — LamportTs lower than NodeB
        await _nodeA.ArticleService.UpdateAsync(article.Id, title: "Version A");

        // NodeA applies update from NodeB (NodeB has higher Lamport)
        await _nodeA.ApplyFromAsync(_nodeB, bEvents.Last());

        // NodeA should accept version B
        var result = await _nodeA.ArticleRepo.GetByIdAsync(article.Id);
        result!.Title.Should().Be("Version B");

        // There should be a conflict_version with version A
        var conflicts = await _nodeA.ConflictRepo.GetByArticleIdAsync(article.Id);
        conflicts.Should().NotBeEmpty();
    }

    [Fact]
    public async Task ConflictResolver_LoserSavedAsConflictVersion()
    {
        var article = await _nodeA.ArticleService.CreateAsync("Shared", "/", [], "v0");
        var createEvents = await _nodeA.EventLogRepo.GetAfterSequenceAsync(0);
        await _nodeB.ApplyFromAsync(_nodeA, createEvents[0]);

        // NodeA updates — LamportTs lower (NodeA doesn't know about ApplyAsync on NodeB)
        await _nodeA.ArticleService.UpdateAsync(article.Id, title: "NodeA Version");

        // NodeB updates — LamportTs higher (NodeB already accounted for create event from NodeA)
        await _nodeB.ArticleService.UpdateAsync(article.Id, title: "NodeB Version");

        var bEvents = await _nodeB.EventLogRepo.GetAfterSequenceAsync(createEvents.Count);
        bEvents.Should().NotBeEmpty("NodeB should create an update event");

        // NodeA applies event from NodeB (Lamport NodeB > NodeA → NodeB wins)
        await _nodeA.ApplyFromAsync(_nodeB, bEvents.Last());

        var winner = await _nodeA.ArticleRepo.GetByIdAsync(article.Id);
        winner!.Title.Should().Be("NodeB Version");

        var conflicts = await _nodeA.ConflictRepo.GetByArticleIdAsync(article.Id);
        conflicts.Should().ContainSingle();
        conflicts[0].SourceNodeId.Should().Be((await _nodeA.NodeRepo.GetAsync())!.NodeId);
    }

    [Fact]
    public async Task Tombstone_PreventsDeletionReversal()
    {
        var article = await _nodeA.ArticleService.CreateAsync("Article", "/", [], "x");
        var createEvts = await _nodeA.EventLogRepo.GetAfterSequenceAsync(0);

        // NodeA updates article (event with LamportTs=2)
        await _nodeA.ArticleService.UpdateAsync(article.Id, title: "Updated");
        var updateEvts = await _nodeA.EventLogRepo.GetAfterSequenceAsync(createEvts.Count);

        // NodeA deletes article (LamportTs=3)
        await _nodeA.ArticleService.DeleteAsync(article.Id);
        var deleteEvts = await _nodeA.EventLogRepo.GetAfterSequenceAsync(createEvts.Count + updateEvts.Count);

        // NodeB applies create and immediately delete (skipping update)
        await _nodeB.ApplyFromAsync(_nodeA, createEvts[0]);
        await _nodeB.ApplyFromAsync(_nodeA, deleteEvts[0]);

        // Tombstone created
        (await _nodeB.TombstoneRepo.ExistsAsync(article.Id)).Should().BeTrue();

        // NodeB receives a 'delayed' update — tombstone should block it
        if (updateEvts.Count > 0)
        {
            await _nodeB.ApplyFromAsync(_nodeA, updateEvts[0]);
            var afterAttempt = await _nodeB.ArticleRepo.GetByIdAsync(article.Id);
            afterAttempt.Should().BeNull(); // article is still deleted
        }
    }

    // ───────────────────── Comment tombstone (migration 004) ─────────────────────

    /// <summary>
    /// Core resurrection scenario:
    /// Node B receives Delete BEFORE Create (out-of-order delivery).
    /// After tombstone-aware EventApplier: comment must stay dead.
    /// </summary>
    [Fact]
    public async Task CommentTombstone_DeleteArrivesFirst_PreventResurrection()
    {
        // Node A: create article, then create and delete a comment
        var article = await _nodeA.ArticleService.CreateAsync("Article with comment", "/", [], "body");
        var createArticleEvts = await _nodeA.EventLogRepo.GetAfterSequenceAsync(0);

        // Node B applies the article create so it knows the article
        await _nodeB.ApplyFromAsync(_nodeA, createArticleEvts[0]);

        // Node A: create a comment in DB (no service — direct insert), then log create/delete events
        var comment = await _nodeA.CommentRepo.CreateAsync(article.Id, "Hello world");
        await _nodeA.EventLogger.LogCommentCreateAsync(comment);
        var afterCommentCreate = await _nodeA.EventLogRepo.GetAfterSequenceAsync(createArticleEvts.Count);

        await _nodeA.CommentRepo.DeleteAsync(comment.Id);
        await _nodeA.EventLogger.LogCommentDeleteAsync(comment.CommentId);
        var afterCommentDelete = await _nodeA.EventLogRepo.GetAfterSequenceAsync(createArticleEvts.Count + afterCommentCreate.Count);

        var createEvt = afterCommentCreate.Single(e => e.EventType == EventTypes.CommentCreate);
        var deleteEvt = afterCommentDelete.Single(e => e.EventType == EventTypes.CommentDelete);

        // Node B receives events OUT OF ORDER: Delete first, then Create
        await _nodeB.ApplyFromAsync(_nodeA, deleteEvt);
        await _nodeB.ApplyFromAsync(_nodeA, createEvt);

        // Assert: ghost row exists but is soft-deleted — resurrection was blocked
        var survived = await _nodeB.CommentRepo.GetByCommentIdAsync(comment.CommentId);
        survived.Should().NotBeNull("a ghost row should exist for the out-of-order delete");
        survived!.DeletedAt.Should().NotBeNull("delete arrived with higher lamport_ts, comment must stay dead");
        survived.DeleteLamportTs.Should().Be(deleteEvt.LamportTs);
    }

    /// <summary>
    /// Normal order: Create arrives before Delete.
    /// Comment should be created and then deleted (no resurrection issue).
    /// Tombstone is still written to protect against future late creates.
    /// </summary>
    [Fact]
    public async Task CommentTombstone_NormalOrder_CommentDeletedAndTombstoned()
    {
        var article = await _nodeA.ArticleService.CreateAsync("Article 2", "/", [], "body");
        var createArticleEvts = await _nodeA.EventLogRepo.GetAfterSequenceAsync(0);
        await _nodeB.ApplyFromAsync(_nodeA, createArticleEvts[0]);

        var comment = await _nodeA.CommentRepo.CreateAsync(article.Id, "Transient comment");
        await _nodeA.EventLogger.LogCommentCreateAsync(comment);
        var afterCreate = await _nodeA.EventLogRepo.GetAfterSequenceAsync(createArticleEvts.Count);

        await _nodeA.CommentRepo.DeleteAsync(comment.Id);
        await _nodeA.EventLogger.LogCommentDeleteAsync(comment.CommentId);
        var afterDelete = await _nodeA.EventLogRepo.GetAfterSequenceAsync(createArticleEvts.Count + afterCreate.Count);

        var createEvt = afterCreate.Single(e => e.EventType == EventTypes.CommentCreate);
        var deleteEvt = afterDelete.Single(e => e.EventType == EventTypes.CommentDelete);

        // Node B receives events in normal order
        await _nodeB.ApplyFromAsync(_nodeA, createEvt);
        await _nodeB.ApplyFromAsync(_nodeA, deleteEvt);

        // Comment row should be soft-deleted
        var survived = await _nodeB.CommentRepo.GetByCommentIdAsync(comment.CommentId);
        survived.Should().NotBeNull("soft-deleted row should exist");
        survived!.DeletedAt.Should().NotBeNull("comment was deleted with higher lamport_ts");
    }

    /// <summary>
    /// Create arrives AFTER Delete, but create has HIGHER lamport_ts (create wins LWW).
    /// Comment should be resurrected — the older delete does not block it.
    /// Validates the actual LWW comparison: delete_lamport_ts (lower) &lt; create.lamport_ts (higher).
    /// </summary>
    [Fact]
    public async Task CommentTombstone_CreateWithHigherLamport_Wins()
    {
        // Node A creates article; Node B applies it so both nodes know about it.
        var article = await _nodeA.ArticleService.CreateAsync("Article 3", "/", [], "body");
        var createArticleEvts = await _nodeA.EventLogRepo.GetAfterSequenceAsync(0);
        await _nodeB.ApplyFromAsync(_nodeA, createArticleEvts[0]);

        // Node B: create a comment and log a CommentCreate event.
        // Node B's clock is bumped by applying nodeA's event, so LamportTs >= 2.
        var comment = await _nodeB.CommentRepo.CreateAsync(article.Id, "Persistent comment");
        await _nodeB.EventLogger.LogCommentCreateAsync(comment);
        var createEvts = await _nodeB.EventLogRepo.GetAfterSequenceAsync(0);
        var createEvt = createEvts.Last(e => e.EventType == EventTypes.CommentCreate);

        // Simulate out-of-order delivery on Node A: a delete for this comment arrived first
        // and was recorded as a ghost soft-deleted row with a LOWER Lamport timestamp.
        var deleteLamport = createEvt.LamportTs - 1; // strictly lower than the create
        await _nodeA.CommentRepo.SoftDeletePlaceholderAsync(comment.CommentId, deleteLamport, null);

        var ghost = await _nodeA.CommentRepo.GetByCommentIdAsync(comment.CommentId);
        ghost.Should().NotBeNull("ghost row should exist before create arrives");
        ghost!.DeleteLamportTs.Should().Be(deleteLamport, "ghost row must carry the delete's lamport");

        // Node A applies the create event: delete_lamport_ts(N-1) < create.lamport_ts(N) → create wins.
        await _nodeA.ApplyFromAsync(_nodeB, createEvt);

        var result = await _nodeA.CommentRepo.GetByCommentIdAsync(comment.CommentId);
        result.Should().NotBeNull("create with higher lamport_ts should win over older delete");
        result!.DeletedAt.Should().BeNull("soft-delete cleared — create wins LWW");
        result.ArticleId.Should().Be(article.Id, "resurrected row should carry the correct article");
    }

    // ───────────────────── Concept tag events ─────────────────────

    [Fact]
    public async Task ConceptTagRename_AppliesAcrossNodes()
    {
        var article = await _nodeA.ArticleService.CreateAsync("Tagged", "/", ["alpha"], "body");
        var createEvts = await _nodeA.EventLogRepo.GetAfterSequenceAsync(0);
        await _nodeB.ApplyFromAsync(_nodeA, createEvts[0]);

        await _nodeA.EventLogger.LogConceptTagRenameAsync("alpha", "beta");
        var renameEvts = await _nodeA.EventLogRepo.GetAfterSequenceAsync(createEvts.Count);

        await _nodeB.ApplyFromAsync(_nodeA, renameEvts[0]);

        var tags = await new BeeMemoryBank.Storage.Sqlite.ConceptTagRepository(_nodeB.Factory, new BeeMemoryBank.Core.Services.CallerScopeHolder()).GetByArticleIdAsync(article.Id);
        tags.Should().BeEquivalentTo(["beta"]);
    }

    [Fact]
    public async Task ConceptTagMerge_AppliesAcrossNodes()
    {
        var article = await _nodeA.ArticleService.CreateAsync("Multi-tag", "/", ["foo", "bar"], "body");
        var createEvts = await _nodeA.EventLogRepo.GetAfterSequenceAsync(0);
        await _nodeB.ApplyFromAsync(_nodeA, createEvts[0]);

        await _nodeA.EventLogger.LogConceptTagMergeAsync("bar", "foo");
        var mergeEvts = await _nodeA.EventLogRepo.GetAfterSequenceAsync(createEvts.Count);

        await _nodeB.ApplyFromAsync(_nodeA, mergeEvts[0]);

        var tags = await new BeeMemoryBank.Storage.Sqlite.ConceptTagRepository(_nodeB.Factory, new BeeMemoryBank.Core.Services.CallerScopeHolder()).GetByArticleIdAsync(article.Id);
        tags.Should().BeEquivalentTo(["foo"]);
    }

    [Fact]
    public async Task ConceptTagDelete_AppliesAcrossNodes()
    {
        var article = await _nodeA.ArticleService.CreateAsync("To untag", "/", ["removeme"], "body");
        var createEvts = await _nodeA.EventLogRepo.GetAfterSequenceAsync(0);
        await _nodeB.ApplyFromAsync(_nodeA, createEvts[0]);

        await _nodeA.EventLogger.LogConceptTagDeleteAsync("removeme");
        var deleteEvts = await _nodeA.EventLogRepo.GetAfterSequenceAsync(createEvts.Count);

        await _nodeB.ApplyFromAsync(_nodeA, deleteEvts[0]);

        var tags = await new BeeMemoryBank.Storage.Sqlite.ConceptTagRepository(_nodeB.Factory, new BeeMemoryBank.Core.Services.CallerScopeHolder()).GetByArticleIdAsync(article.Id);
        tags.Should().BeEmpty();
    }

    // ===== TreePath payload gate (TreePathCanonicalizer.IsIllegal in EventApplier) =====

    [Fact]
    public async Task ApplyAsync_silently_drops_ArticleCreate_with_dotdot_path()
    {
        var evt = await BuildArticleCreateEventOnNodeA(treePath: "/Work/../Admin/Sneaky");

        var result = await _nodeB.ApplyFromAsync(_nodeA, evt);

        result.Should().Be(EventApplyResult.SilentlyDropped);
        // Article must not be persisted on NodeB.
        var stored = await _nodeB.ArticleRepo.GetByIdAsync(evt.ArticleId!.Value, includeDeleted: true);
        stored.Should().BeNull();
    }

    [Fact]
    public async Task ApplyAsync_silently_drops_FolderCreate_with_dot_segment()
    {
        var evt = await BuildFolderCreateEventOnNodeA(path: "/Work/./Notes");

        var result = await _nodeB.ApplyFromAsync(_nodeA, evt);

        result.Should().Be(EventApplyResult.SilentlyDropped);
    }

    [Fact]
    public async Task ApplyAsync_accepts_cosmetic_double_slash_for_compat_with_old_peers()
    {
        // review feedback: don't permanently diverge from peers running
        // pre-canonicalisation code. "//" is non-canonical but not strictly illegal.
        var evt = await BuildArticleCreateEventOnNodeA(treePath: "/Work//Notes");

        var result = await _nodeB.ApplyFromAsync(_nodeA, evt);

        result.Should().Be(EventApplyResult.Applied);
    }

    // ===== Superadmin gate on whitelist_add / hard_delete / restore_network =====

    [Fact]
    public async Task ApplyAsync_throws_when_non_superadmin_peer_sends_whitelist_add()
    {
        // Demote NodeA on NodeB so the gate triggers.
        var nodeAEntry = (await _nodeB.WhitelistRepo.GetAllActiveAsync()).Single();
        nodeAEntry.IsSuperadmin = false;
        await _nodeB.WhitelistRepo.UpdateAsync(nodeAEntry);

        var evt = await BuildSimpleWhitelistAddEventAsync();

        var act = () => _nodeB.ApplyFromAsync(_nodeA, evt);
        await act.Should().ThrowAsync<UnauthorizedAccessException>();
    }

    [Fact]
    public async Task ApplyAsync_accepts_whitelist_add_when_peer_is_superadmin()
    {
        var nodeAEntry = (await _nodeB.WhitelistRepo.GetAllActiveAsync()).Single();
        nodeAEntry.IsSuperadmin = true;
        await _nodeB.WhitelistRepo.UpdateAsync(nodeAEntry);

        var evt = await BuildSimpleWhitelistAddEventAsync();

        var result = await _nodeB.ApplyFromAsync(_nodeA, evt);

        result.Should().Be(EventApplyResult.Applied);
    }

    // ===== WhitelistAddPayload IsSuperadmin propagation =====

    [Fact]
    public async Task ApplyAsync_propagates_IsSuperadmin_from_payload_into_local_whitelist()
    {
        // Promote NodeA so it's allowed to send whitelist_add.
        var nodeAEntry = (await _nodeB.WhitelistRepo.GetAllActiveAsync()).Single();
        nodeAEntry.IsSuperadmin = true;
        await _nodeB.WhitelistRepo.UpdateAsync(nodeAEntry);

        // NodeA pushes a NEW node (NodeC) as superadmin.
        var newNodeId = Guid.NewGuid();
        var (newPub, _) = BeeMemoryBank.Crypto.Ed25519Signer.GenerateKeyPair();
        var payload = new WhitelistAddPayload(
            NodeId: newNodeId,
            DisplayName: "NodeC",
            PublicKeyB64: Convert.ToBase64String(newPub),
            ApiAddress: null,
            CanGenerateEmbeddings: false,
            IsSuperadmin: true);

        var nodeAIdentity = (await _nodeA.NodeRepo.GetAsync())!;
        var evt = await Sign(new SyncEvent
        {
            EventId = Guid.NewGuid(),
            EventType = EventTypes.WhitelistAdd,
            ArticleId = null,
            EntityId = newNodeId.ToString(),
            NodeId = nodeAIdentity.NodeId,
            LamportTs = _nodeA.Clock.Tick(),
            Payload = JsonSerializer.Serialize(payload),
            CreatedAt = DateTime.UtcNow,
            ActorType = "user"
        });

        await _nodeB.ApplyFromAsync(_nodeA, evt);

        var stored = await _nodeB.WhitelistRepo.GetByNodeIdAsync(newNodeId);
        stored.Should().NotBeNull();
        stored!.IsSuperadmin.Should().BeTrue("the IsSuperadmin bit must survive the whitelist_add → sync → apply round trip");
    }

    // ===== Blob store (protocol 2) =====

    [Fact]
    public async Task ArticleCreate_EventCarriesHashNotBody()
    {
        var article = await _nodeA.ArticleService.CreateAsync("Blob", "/Work", [], "the body text");
        var evt = (await _nodeA.EventLogRepo.GetAfterSequenceAsync(0)).Single(e => e.EventType == EventTypes.ArticleCreate);

        using var doc = JsonDocument.Parse(evt.Payload);
        doc.RootElement.TryGetProperty("ciphertext_sha256", out var hashProp).Should().BeTrue();
        BlobReferences.IsWellFormedHash(hashProp.GetString()).Should().BeTrue();
        // Nullable properties still serialize as null; what matters is that no base64 body is
        // in the signed payload — that is where the 42MB of a 151MB production database went.
        doc.RootElement.GetProperty("ciphertext").ValueKind.Should().Be(JsonValueKind.Null);

        // The hash names exactly the bytes ArticleBodyRepository stored for the article.
        var body = (await _nodeA.BodyRepo.GetByArticleIdAsync(article.Id))!;
        BlobHash.Compute(body.Ciphertext).Should().Be(hashProp.GetString());
        (await new BlobRepository(_nodeA.Factory).GetAsync(hashProp.GetString()!)).Should().BeEquivalentTo(body.Ciphertext);
    }

    [Fact]
    public async Task ArticleCreate_WithoutTheBlob_ThrowsBlobMissing_ThenAppliesOnceItArrives()
    {
        var article = await _nodeA.ArticleService.CreateAsync("Blob", "/Work", [], "the body text");
        var evt = (await _nodeA.EventLogRepo.GetAfterSequenceAsync(0)).Single(e => e.EventType == EventTypes.ArticleCreate);

        // Straight to the applier, bypassing the transport: the blob is not on NodeB.
        var act = () => _nodeB.EventApplier.ApplyAsync(evt);
        await act.Should().ThrowAsync<BlobMissingException>();
        (await _nodeB.ArticleRepo.GetByIdAsync(article.Id, includeDeleted: true)).Should().BeNull(
            "a failed apply must leave nothing behind, so the retry starts clean");

        // Same event again once the transport has delivered the bytes — applies normally.
        await _nodeB.ApplyFromAsync(_nodeA, evt);
        var bodyOnB = (await _nodeB.BodyRepo.GetByArticleIdAsync(article.Id))!;
        var bodyOnA = (await _nodeA.BodyRepo.GetByArticleIdAsync(article.Id))!;
        bodyOnB.Ciphertext.Should().BeEquivalentTo(bodyOnA.Ciphertext);
    }

    /// <summary>
    /// The event log is full of protocol-1 events (body inline as base64), and a peer that has not
    /// upgraded still emits them. They must keep applying — and the inline bytes must land in the
    /// blob store too, so a later relay of that event can ship them by hash.
    /// </summary>
    [Fact]
    public async Task LegacyInlineCiphertextEvent_StillApplies()
    {
        var ciphertext = new byte[] { 9, 8, 7, 6, 5 };
        var articleId = Guid.NewGuid();
        var nodeAIdentity = (await _nodeA.NodeRepo.GetAsync())!;
        var payload = new ArticleEventPayload(
            Title: "legacy", TreePath: "/Work", ConceptTags: [],
            CiphertextB64: Convert.ToBase64String(ciphertext),
            IvB64: Convert.ToBase64String(new byte[12]),
            EncryptedDekB64: Convert.ToBase64String(new byte[48]),
            DekIvB64: Convert.ToBase64String(new byte[12]),
            Status: "A", CreatedAt: DateTime.UtcNow, UpdatedAt: DateTime.UtcNow);
        var evt = await Sign(new SyncEvent
        {
            EventId = Guid.NewGuid(), EventType = EventTypes.ArticleCreate, ArticleId = articleId,
            NodeId = nodeAIdentity.NodeId, LamportTs = _nodeA.Clock.Tick(),
            Payload = JsonSerializer.Serialize(payload), CreatedAt = DateTime.UtcNow, ActorType = "user",
            ProtocolVersion = 1
        });

        await _nodeB.EventApplier.ApplyAsync(evt);

        (await _nodeB.BodyRepo.GetByArticleIdAsync(articleId))!.Ciphertext.Should().BeEquivalentTo(ciphertext);
        (await new BlobRepository(_nodeB.Factory).GetAsync(BlobHash.Compute(ciphertext))).Should().BeEquivalentTo(ciphertext);
    }

    // ===== Helpers =====

    private async Task<SyncEvent> Sign(SyncEvent evt)
    {
        var identity = (await _nodeA.NodeRepo.GetAsync())!;
        var dek = _nodeA.Session.GetMasterDek();
        try
        {
            evt.Signature = BeeMemoryBank.Crypto.NodeIdentityVault.SignWithIdentity(
                identity.Ed25519PrivateKey,
                identity.Ed25519PrivateKeyIV,
                identity.Ed25519PrivateKeyV,
                identity.NodeId,
                dek,
                EventSignature.BuildPayload(evt));
            return evt;
        }
        finally { Array.Clear(dek); }
    }

    private async Task<SyncEvent> BuildArticleCreateEventOnNodeA(string treePath)
    {
        var article = await _nodeA.ArticleService.CreateAsync("title", "/Work", new(), "body");
        // Direct event craft so we can pass an arbitrary treePath bypassing
        // ArticleService.CreateAsync's own canonicalisation.
        var nodeAIdentity = (await _nodeA.NodeRepo.GetAsync())!;
        var payload = new ArticleEventPayload(
            Title: article.Title,
            TreePath: treePath,
            ConceptTags: Array.Empty<string>(),
            CiphertextB64: Convert.ToBase64String(new byte[] { 1, 2, 3 }),
            IvB64: Convert.ToBase64String(new byte[12]),
            EncryptedDekB64: Convert.ToBase64String(new byte[48]),
            DekIvB64: Convert.ToBase64String(new byte[12]),
            Status: "A",
            CreatedAt: DateTime.UtcNow,
            UpdatedAt: DateTime.UtcNow);
        return await Sign(new SyncEvent
        {
            EventId = Guid.NewGuid(),
            EventType = EventTypes.ArticleCreate,
            ArticleId = Guid.NewGuid(),
            NodeId = nodeAIdentity.NodeId,
            LamportTs = _nodeA.Clock.Tick(),
            Payload = JsonSerializer.Serialize(payload),
            CreatedAt = DateTime.UtcNow,
            ActorType = "user"
        });
    }

    private async Task<SyncEvent> BuildFolderCreateEventOnNodeA(string path)
    {
        var nodeAIdentity = (await _nodeA.NodeRepo.GetAsync())!;
        var payload = new FolderCreatePayload(
            FolderId: Guid.NewGuid(),
            Path: path,
            Name: "x",
            ParentPath: "/",
            CreatedAt: DateTime.UtcNow,
            UpdatedAt: DateTime.UtcNow);
        return await Sign(new SyncEvent
        {
            EventId = Guid.NewGuid(),
            EventType = EventTypes.FolderCreate,
            ArticleId = null,
            EntityId = path,
            NodeId = nodeAIdentity.NodeId,
            LamportTs = _nodeA.Clock.Tick(),
            Payload = JsonSerializer.Serialize(payload),
            CreatedAt = DateTime.UtcNow,
            ActorType = "user"
        });
    }

    private async Task<SyncEvent> BuildSimpleWhitelistAddEventAsync()
    {
        var nodeAIdentity = (await _nodeA.NodeRepo.GetAsync())!;
        var (newPub, _) = BeeMemoryBank.Crypto.Ed25519Signer.GenerateKeyPair();
        var payload = new WhitelistAddPayload(
            NodeId: Guid.NewGuid(),
            DisplayName: "NodeX",
            PublicKeyB64: Convert.ToBase64String(newPub),
            ApiAddress: null,
            CanGenerateEmbeddings: false,
            IsSuperadmin: false);
        return await Sign(new SyncEvent
        {
            EventId = Guid.NewGuid(),
            EventType = EventTypes.WhitelistAdd,
            ArticleId = null,
            NodeId = nodeAIdentity.NodeId,
            LamportTs = _nodeA.Clock.Tick(),
            Payload = JsonSerializer.Serialize(payload),
            CreatedAt = DateTime.UtcNow,
            ActorType = "user"
        });
    }

    [Fact]
    public async Task ArticleProtectEvent_InvalidatesVectorCache_BeforeWorkerRuns()
    {
        var article = await _nodeA.ArticleService.CreateAsync("Secret diary", "/", [], "private body");
        var createEvt = (await _nodeA.EventLogRepo.GetAfterSequenceAsync(0)).Single();
        await _nodeB.ApplyFromAsync(_nodeA, createEvt);

        var random = new Random(42);
        const int dim = 16;
        float[] RandVec() => Enumerable.Range(0, dim).Select(_ => (float)(random.NextDouble() * 2 - 1)).ToArray();
        var basis = RandVec();
        byte[] Bytes(float[] v) => System.Runtime.InteropServices.MemoryMarshal.AsBytes(v.AsSpan()).ToArray();

        // Seed a subject article, the target article with a nearly identical vector, and fillers on node B.
        var subject = await _nodeB.ArticleService.CreateAsync("Subject", "/", [], "subject body");
        using (var conn = _nodeB.Factory.CreateConnection())
        {
            await conn.ExecuteAsync(
                "UPDATE tbl_article SET embedding_projection = @b WHERE id = @id",
                new { id = subject.Id, b = Bytes(basis) });
            await conn.ExecuteAsync(
                "UPDATE tbl_article SET embedding_projection = @b WHERE id = @id",
                new { id = article.Id, b = Bytes(basis.Select(x => x + 0.01f).ToArray()) });
            var now = DateTime.UtcNow.ToString("o");
            for (int i = 0; i < 40; i++)
            {
                await conn.ExecuteAsync(
                    @"INSERT INTO tbl_article (id, title, tree_path, status, created_at, updated_at, embedding_projection)
                      VALUES (@id, @title, '/', 'A', @now, @now, @b)",
                    new { id = Guid.NewGuid(), title = $"Filler {i}", now, b = Bytes(RandVec()) });
            }
        }

        // Warm the vector cache on node B before protection arrives.
        _nodeB.VectorCache.Invalidate();
        var beforeSnapshot = _nodeB.VectorCache.GetOrRebuild();
        beforeSnapshot.Score(basis, 10).Should().Contain(article.Id);
        (await _nodeB.ArticleRepo.SearchByEmbeddingAsync(basis, 10)).Select(a => a.Id).Should().Contain(article.Id);
        (await _nodeB.ConceptTagRepo.GetRelatedArticlesAsync(subject.Id)).Select(r => r.Id).Should().Contain(article.Id);

        // Node A enables protection and sends the update event to Node B.
        await _nodeA.ArticleService.ProtectAsync(article.Id, "pass-123", null);
        var protectEvt = (await _nodeA.EventLogRepo.GetAfterSequenceAsync(0)).Last();
        await _nodeB.ApplyFromAsync(_nodeA, protectEvt);

        // Without running the embedding worker, the warm cache must be invalidated immediately.
        var afterSnapshot = _nodeB.VectorCache.GetOrRebuild();
        afterSnapshot.Score(basis, 10).Should().NotContain(article.Id);
        (await _nodeB.ArticleRepo.SearchByEmbeddingAsync(basis, 10)).Select(a => a.Id).Should().NotContain(article.Id);
        (await _nodeB.ConceptTagRepo.GetRelatedArticlesAsync(subject.Id)).Select(r => r.Id).Should().NotContain(article.Id);
    }

    [Fact]
    public async Task ArticleProtectEvent_ClearsSearchQueryCache_Immediately()
    {
        const string needle = "protectcacheremoteneedle";
        var article = await _nodeA.ArticleService.CreateAsync("Remote secret", "/", [], $"body has {needle}");
        var createEvt = (await _nodeA.EventLogRepo.GetAfterSequenceAsync(0)).Single();
        await _nodeB.ApplyFromAsync(_nodeA, createEvt);

        var indexBuilder = new BeeMemoryBank.Search.Indexing.IndexBuilder();
        indexBuilder.AddOrUpdateDocument(article.Id, article.FolderId ?? Guid.Empty, $"body has {needle}");
        await _nodeB.ArticleRepo.MarkIndexedUnscopedAsync((await _nodeB.ArticleRepo.GetByIdAsync(article.Id))!, indexBuilder.Generation, null);

        var scopeHolder = new CallerScopeHolder();
        var searchService = new SearchService(
            _nodeB.ArticleRepo, _nodeB.BodyRepo, _nodeB.FolderRepo,
            _nodeB.Session, scopeHolder, _nodeB.QueryCache,
            indexBuilder);

        // Warm the cached web content search path on node B before the protect event arrives.
        (await searchService.SearchWebContentAsync(needle)).Articles.Select(a => a.Id).Should().Contain(article.Id);
        _nodeB.QueryCache.EntryCount.Should().Be(1);

        await _nodeA.ArticleService.ProtectAsync(article.Id, "pass-123", null);
        var protectEvt = (await _nodeA.EventLogRepo.GetAfterSequenceAsync(0)).Last();
        await _nodeB.ApplyFromAsync(_nodeA, protectEvt);

        _nodeB.QueryCache.EntryCount.Should().Be(0,
            "a remote protect event must clear the search result cache immediately after commit");
        (await searchService.SearchWebContentAsync(needle)).Articles.Select(a => a.Id).Should().NotContain(article.Id,
            "a remote protect event must drop cached web content search results immediately");
    }

    // Concrete fixture for test creation
    private sealed class ConcreteFixture : SyncTestFixture { }
}
