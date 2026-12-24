using BeeMemoryBank.Core.Interfaces;
using BeeMemoryBank.Core.Models;
using BeeMemoryBank.Core.Services;
using BeeMemoryBank.Sync;
using Dapper;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace BeeMemoryBank.Sync.Tests;

/// <summary>
/// Delete Forever seen by two nodes: what a purge may take with it, and that every node ends with the same articles
/// whatever order the purge and the other events reach it in.
/// </summary>
public class HardDeleteSafetySyncTests : IAsyncLifetime
{
    private SyncTestFixture _a = null!;
    private SyncTestFixture _b = null!;

    /// <summary>Per direction, the last sequence of the source's log already handed over.</summary>
    private readonly Dictionary<SyncTestFixture, long> _sent = [];

    public async Task InitializeAsync()
    {
        _a = await NewNodeAsync("NodeA");
        _b = await NewNodeAsync("NodeB");
        var identityA = (await _a.NodeRepo.GetAsync())!;
        var identityB = (await _b.NodeRepo.GetAsync())!;
        await TrustAsync(_b, identityA);
        await TrustAsync(_a, identityB);
    }

    public async Task DisposeAsync()
    {
        await _a.DisposeAsync();
        await _b.DisposeAsync();
    }

    // ── A deleted folder row and a live folder at the same path ─────────────────

    [Fact]
    public async Task PurgingADeletedFolderRow_LeavesTheLiveFolderOfThatPathAlone_OnBothNodes()
    {
        var dead = await DeadAndLiveFolderAsync("/Projects");
        var live = await LiveFolderIdAsync(_a, "/Projects");
        var articles = new List<Article>();
        for (var i = 0; i < 3; i++)
            articles.Add(await _a.ArticleService.CreateAsync($"Live {i}", "/Projects", [], $"body {i}"));
        await AddCommentRowAsync(_a, articles[0].Id);
        var mediaId = await AddMediaAsync(_a, articles[0].Id);
        await SyncAsync(_a, _b);
        await AddCommentRowAsync(_b, articles[0].Id);
        await AddUserRuleAsync(_a, "guest", live, "allow");
        await AddUserRuleAsync(_b, "guest", await LiveFolderIdAsync(_b, "/Projects"), "allow");

        await PurgeRowAsync(_a, dead);
        await SyncAsync(_a, _b);

        foreach (var node in new[] { _a, _b })
        {
            foreach (var article in articles)
                (await node.ArticleRepo.GetByIdAsync(article.Id)).Should().NotBeNull("the live articles are not part of the deleted folder");
            (await CountAsync(node, "SELECT COUNT(*) FROM tbl_comment WHERE article_id = @id", new { id = articles[0].Id })).Should().BeGreaterThan(0);
            (await CountAsync(node, "SELECT COUNT(*) FROM tbl_media WHERE id = @id", new { id = mediaId })).Should().Be(1);
            (await CountAsync(node, "SELECT COUNT(*) FROM tbl_folder WHERE path = '/Projects' AND status = 'A'", null)).Should().Be(1);
            (await CountAsync(node, "SELECT COUNT(*) FROM tbl_folder WHERE path = '/Projects' AND status = 'D'", null)).Should().Be(0);
            (await CountAsync(node, "SELECT COUNT(*) FROM tbl_folder_acl_entry", null)).Should().Be(1, "the rule on the live folder stays");
        }
    }

    [Fact]
    public async Task PurgingADeletedFolderRow_TakesTheArticlesInItsTrash_OnBothNodes()
    {
        var old = await _a.FolderService.CreateAsync("/Old");
        await _a.FolderService.CreateAsync("/Old/Sub");
        var trashed = await _a.ArticleService.CreateAsync("Trashed", "/Old", [], "body");
        var deeper = await _a.ArticleService.CreateAsync("Trashed deeper", "/Old/Sub", [], "body");
        var survivor = await _a.ArticleService.CreateAsync("Moved to the root", "/Old", [], "body");
        var elsewhere = await _a.ArticleService.CreateAsync("Trashed elsewhere", "/Other", [], "body");
        await SyncAsync(_a, _b);
        foreach (var article in new[] { trashed, deeper, elsewhere })
            await _a.ArticleService.DeleteAsync(article.Id);
        await _a.FolderService.DeleteAsync(old.Id);
        await SyncAsync(_a, _b);

        var preview = (await _a.HardDeleteService.PreviewFolderAsync(old.Id, CancellationToken.None))!;
        preview.ArticlesCount.Should().Be(2);
        preview.LiveArticlesCount.Should().Be(0);
        var result = await _a.HardDeleteService.DeleteFolderAsync(old.Id, preview.Status, preview.Token, 1, null, CancellationToken.None);
        result.DeletedArticles.Should().Be(2);
        await SyncAsync(_a, _b);

        foreach (var node in new[] { _a, _b })
        {
            (await node.ArticleRepo.GetByIdAsync(trashed.Id, includeDeleted: true)).Should().BeNull();
            (await node.ArticleRepo.GetByIdAsync(deeper.Id, includeDeleted: true)).Should().BeNull();
            (await node.ArticleRepo.GetByIdAsync(survivor.Id))!.TreePath.Should().Be("/");
            (await node.ArticleRepo.GetByIdAsync(elsewhere.Id, includeDeleted: true)).Should().NotBeNull();
        }
    }

    [Fact]
    public async Task ATrashedArticleThePurgingNodeNeverHeardOf_StaysOnEveryNode()
    {
        var old = await _a.FolderService.CreateAsync("/Old");
        await SyncAsync(_a, _b);
        var unheard = await _b.ArticleService.CreateAsync("Written and trashed there", "/Old", [], "body");
        await _b.ArticleService.DeleteAsync(unheard.Id);
        _a.Clock.Update(1_000);
        await _a.FolderService.DeleteAsync(old.Id);

        await PurgeRowAsync(_a, old.Id);
        await SyncAsync(_a, _b);
        await SyncAsync(_b, _a);

        foreach (var node in new[] { _a, _b })
            (await node.ArticleRepo.GetByIdAsync(unheard.Id, includeDeleted: true)).Should().NotBeNull("the event names what goes");
    }

    // ── A live folder and the trash of its deleted subfolders ───────────────────

    [Fact]
    public async Task PurgingALiveFolder_TakesTheTrashOfItsDeletedSubfolders_OnBothNodes()
    {
        await _a.FolderService.CreateAsync("/Old");
        var sub = await _a.FolderService.CreateAsync("/Old/Sub");
        var trashed = await _a.ArticleService.CreateAsync("Trashed deeper", "/Old/Sub", [], "body");
        var elsewhere = await _a.ArticleService.CreateAsync("Trashed elsewhere", "/Other", [], "body");
        await _a.ArticleService.DeleteAsync(trashed.Id);
        await _a.ArticleService.DeleteAsync(elsewhere.Id);
        await _a.FolderService.DeleteAsync(sub.Id);
        await SyncAsync(_a, _b);

        var preview = (await _a.HardDeleteService.PreviewFolderAsync(await LiveFolderIdAsync(_a, "/Old"), CancellationToken.None))!;
        preview.ArticlesCount.Should().Be(1);
        preview.LiveArticlesCount.Should().Be(0);
        var result = await _a.HardDeleteService.DeleteFolderAsync(preview.FolderId, preview.Status, preview.Token, 1, null, CancellationToken.None);
        result.DeletedArticles.Should().Be(1);
        var purge = (await OwnEventsAsync(_a)).Single(e => e.EventType == EventTypes.HardDelete);
        System.Text.Json.JsonSerializer.Deserialize<HardDeleteEventPayload>(purge.Payload)!.ArticleIds.Should().Equal(trashed.Id);
        await SyncAsync(_a, _b);

        foreach (var node in new[] { _a, _b })
        {
            (await node.ArticleRepo.GetByIdAsync(trashed.Id, includeDeleted: true)).Should().BeNull();
            (await node.ArticleRepo.GetByIdAsync(elsewhere.Id, includeDeleted: true)).Should().NotBeNull();
        }
    }

    [Fact]
    public async Task PurgingALiveFolder_TakesThereOnlyWhatIsInTheDeletedSubfoldersItNames()
    {
        await _a.FolderService.CreateAsync("/Old");
        var named = await _a.FolderService.CreateAsync("/Old/Named");
        await SyncAsync(_a, _b);
        // Node B, offline: an article the other node never hears of in the subfolder it knows, and a whole subfolder it never hears of.
        var inNamed = await _b.ArticleService.CreateAsync("Written and trashed there", "/Old/Named", [], "body");
        await _b.ArticleService.DeleteAsync(inNamed.Id);
        var unheard = await _b.FolderService.CreateAsync("/Old/Unheard");
        var inUnheard = await _b.ArticleService.CreateAsync("In a folder only there", "/Old/Unheard", [], "body");
        await _b.ArticleService.DeleteAsync(inUnheard.Id);
        await _b.FolderService.DeleteAsync(unheard.Id);
        _a.Clock.Update(1_000);
        await _a.FolderService.DeleteAsync(named.Id);
        await SyncAsync(_a, _b);

        await PurgeLiveFolderAsync(_a, "/Old");
        await SyncAsync(_a, _b);
        await SyncAsync(_b, _a);

        foreach (var node in new[] { _a, _b })
            (await node.ArticleRepo.GetByIdAsync(inNamed.Id, includeDeleted: true)).Should()
                .BeNull("a live folder's purge takes what is older than it in the subfolders it names");
        (await _b.ArticleRepo.GetByIdAsync(inUnheard.Id, includeDeleted: true)).Should().NotBeNull("its folder was never named");
        (await CountAsync(_b, "SELECT COUNT(*) FROM tbl_folder WHERE id = @id", new { id = unheard.Id })).Should().Be(1);
    }

    [Fact]
    public async Task PurgingALiveFolder_KeepsASubfolderOfAnEarlierLifeThere_WhateverItsOwnDeletionTimeSays()
    {
        var old = await _a.FolderService.CreateAsync("/Old");
        var sub = await _a.FolderService.CreateAsync("/Old/Sub");
        var trashed = await _a.ArticleService.CreateAsync("Trashed long ago", "/Old/Sub", [], "body");
        await _a.ArticleService.DeleteAsync(trashed.Id);
        await SyncAsync(_a, _b);

        // Node A deletes the folder and makes a new one of its name; node B, not having heard, deletes the subfolder a little later.
        await _a.FolderService.DeleteAsync(old.Id);
        await _a.FolderService.CreateAsync("/Old");
        await Task.Delay(20);
        await _b.FolderService.DeleteAsync(sub.Id);
        await SyncAsync(_a, _b);
        await SyncAsync(_b, _a);
        (await CountAsync(_b, "SELECT COUNT(*) FROM tbl_folder s, tbl_folder o WHERE s.id = @sub AND o.id = @old AND s.deleted_at > o.deleted_at",
            new { sub = sub.Id, old = old.Id })).Should().Be(1, "node B holds its own time of the subfolder's deletion");

        var preview = (await _a.HardDeleteService.PreviewFolderAsync(await LiveFolderIdAsync(_a, "/Old"), CancellationToken.None))!;
        preview.ArticlesCount.Should().Be(0);
        await PurgeLiveFolderAsync(_a, "/Old");
        await SyncAsync(_a, _b);

        foreach (var node in new[] { _a, _b })
        {
            (await node.ArticleRepo.GetByIdAsync(trashed.Id, includeDeleted: true)).Should().NotBeNull("the preview named nothing");
            (await CountAsync(node, "SELECT COUNT(*) FROM tbl_folder WHERE id = @id", new { id = sub.Id })).Should().Be(1);
        }
    }

    [Fact]
    public async Task PurgingALiveFolder_LeavesTheTrashOfAnEarlierFolderOfThatPath()
    {
        var earlier = await _a.FolderService.CreateAsync("/Old");
        var sub = await _a.FolderService.CreateAsync("/Old/Sub");
        var trashed = await _a.ArticleService.CreateAsync("Trashed long ago", "/Old/Sub", [], "body");
        await _a.ArticleService.DeleteAsync(trashed.Id);
        await _a.FolderService.DeleteAsync(sub.Id);
        await _a.FolderService.DeleteAsync(earlier.Id);
        await _a.FolderService.CreateAsync("/Old");
        await SyncAsync(_a, _b);

        var preview = (await _a.HardDeleteService.PreviewFolderAsync(await LiveFolderIdAsync(_a, "/Old"), CancellationToken.None))!;
        preview.ArticlesCount.Should().Be(0);
        await PurgeLiveFolderAsync(_a, "/Old");
        await SyncAsync(_a, _b);

        foreach (var node in new[] { _a, _b })
            (await node.ArticleRepo.GetByIdAsync(trashed.Id, includeDeleted: true)).Should().NotBeNull();
    }

    // ── Versions: what the receiver keeps ───────────────────────────────────────

    [Fact]
    public async Task AnArticleNewerThanThePurge_IsKeptOnBothNodes()
    {
        var edited = await _a.ArticleService.CreateAsync("Edited", "/Old", [], "v1");
        await SyncAsync(_a, _b);

        _b.Clock.Update(1_000);
        await _b.ArticleService.UpdateAsync(edited.Id, title: "Edited later");
        var added = await _b.ArticleService.CreateAsync("Added later", "/Old/Sub", [], "new");

        await PurgeLiveFolderAsync(_a, "/Old");
        await SyncAsync(_a, _b);
        await SyncAsync(_b, _a);

        foreach (var node in new[] { _a, _b })
        {
            (await node.ArticleRepo.GetByIdAsync(edited.Id))!.Title.Should().Be("Edited later");
            (await node.ArticleRepo.GetByIdAsync(added.Id)).Should().NotBeNull();
        }
    }

    [Fact]
    public async Task AnArticleWrittenOfflineIntoThePurgedFolderBeforeThePurge_IsGoneOnBothNodes()
    {
        await _a.ArticleService.CreateAsync("Known", "/Old", [], "v1");
        var moved = await _a.ArticleService.CreateAsync("Moved in", "/Other", [], "v1");
        await SyncAsync(_a, _b);

        var offline = await _b.ArticleService.CreateAsync("Offline", "/Old", [], "written before the purge");
        var offlineDeeper = await _b.ArticleService.CreateAsync("Offline deeper", "/Old/New", [], "written before the purge");
        await _b.ArticleService.UpdateAsync(moved.Id, treePath: "/Old");

        _a.Clock.Update(1_000);
        await PurgeLiveFolderAsync(_a, "/Old");
        await SyncAsync(_a, _b);
        await SyncAsync(_b, _a);

        foreach (var node in new[] { _a, _b })
        {
            (await node.ArticleRepo.GetByIdAsync(offline.Id, includeDeleted: true)).Should().BeNull();
            (await node.ArticleRepo.GetByIdAsync(offlineDeeper.Id, includeDeleted: true)).Should().BeNull();
            (await CountAsync(node, "SELECT COUNT(*) FROM tbl_folder WHERE path LIKE '/Old%'", null)).Should().Be(0);
        }
        // The move is dropped where the purge came first; the copy there was never in the purged folder, so nothing erases it.
        (await _a.ArticleRepo.GetByIdAsync(moved.Id))!.TreePath.Should().Be("/Other");
        (await _b.ArticleRepo.GetByIdAsync(moved.Id, includeDeleted: true)).Should().BeNull("the purge found it in the folder there");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AWriteIntoAPurgedFolder_ErasesNothingHere(bool sentByASuperadmin)
    {
        var elsewhere = await _a.ArticleService.CreateAsync("Elsewhere", "/Other", [], "body");
        await _a.ArticleService.CreateAsync("In the old folder", "/Old", [], "body");
        await SyncAsync(_a, _b);
        _b.Clock.Update(2_000);
        await PurgeLiveFolderAsync(_b, "/Old");
        if (!sentByASuperadmin)
        {
            var sender = (await _a.NodeRepo.GetAsync())!.NodeId;
            using var conn = _b.Factory.CreateConnection();
            await conn.ExecuteAsync("UPDATE tbl_whitelist SET is_superadmin = 0 WHERE lower(node_id) = lower(@id)", new { id = sender.ToString() });
        }

        await _a.ArticleService.UpdateAsync(elsewhere.Id, treePath: "/Old");   // older than the purge by its number
        await SyncAsync(_a, _b);

        (await _b.ArticleRepo.GetByIdAsync(elsewhere.Id))!.TreePath.Should().Be("/Other");
    }

    // ── A purge that arrives before what it purges ──────────────────────────────

    [Fact]
    public async Task APurgeThatArrivesBeforeTheArticle_KeepsTheLateCreateAway()
    {
        var article = await _a.ArticleService.CreateAsync("Short lived", "/Work", [], "secret");
        await _a.HardDeleteService.DeleteArticleAsync(article.Id, 1, null, CancellationToken.None);
        var events = await OwnEventsAsync(_a);
        var purge = events.Single(e => e.EventType == EventTypes.HardDelete);
        var create = events.Single(e => e.EventType == EventTypes.ArticleCreate);

        await _b.ApplyFromAsync(_a, purge);
        await _b.ApplyFromAsync(_a, create);

        (await _b.ArticleRepo.GetByIdAsync(article.Id, includeDeleted: true)).Should().BeNull();
    }

    [Fact]
    public async Task AnAttachmentOfAPurgedArticle_IsDroppedWithoutAnError()
    {
        var article = await _a.ArticleService.CreateAsync("With a file", "/Work", [], "body");
        await SyncAsync(_a, _b);
        var mediaId = await AddMediaAsync(_a, article.Id);
        var upload = (await OwnEventsAsync(_a)).Single(e => e.EventType == EventTypes.MediaCreate);

        _b.Clock.Update(1_000);
        await _b.HardDeleteService.DeleteArticleAsync(article.Id, 1, null, CancellationToken.None);
        var apply = async () => await _b.ApplyFromAsync(_a, upload);

        await apply.Should().NotThrowAsync();
        (await CountAsync(_b, "SELECT COUNT(*) FROM tbl_media WHERE id = @id", new { id = mediaId })).Should().Be(0);
    }

    [Fact]
    public async Task AnAttachmentOfAnArticleNotHereYet_WaitsAside_AndIsLinkedWhenTheArticleArrives()
    {
        var article = await _a.ArticleService.CreateAsync("With a file", "/Work", [], "body");
        var mediaId = await AddMediaAsync(_a, article.Id);
        var events = await OwnEventsAsync(_a);

        await _b.ApplyFromAsync(_a, events.Single(e => e.EventType == EventTypes.MediaCreate));
        (await MediaArticleAsync(_b, mediaId)).Should().BeNull("it has no article to hang on yet");

        await _b.ApplyFromAsync(_a, events.Single(e => e.EventType == EventTypes.ArticleCreate));
        (await MediaArticleAsync(_b, mediaId)).Should().Be(article.Id.ToString());
    }

    [Fact]
    public async Task ALinkThatArrivesBeforeItsArticle_IsMadeWhenTheArticleArrives()
    {
        var mediaId = await AddMediaAsync(_a, null);
        var article = await _a.ArticleService.CreateAsync("With a file", "/Work", [], "body");
        await _a.EventLogger.LogMediaLinkAsync(mediaId, article.Id, _a.Clock.Tick());
        var events = await OwnEventsAsync(_a);

        await _b.ApplyFromAsync(_a, events.Single(e => e.EventType == EventTypes.MediaCreate));
        await _b.ApplyFromAsync(_a, events.Single(e => e.EventType == EventTypes.MediaLink));
        (await MediaArticleAsync(_b, mediaId)).Should().BeNull();

        await _b.ApplyFromAsync(_a, events.Single(e => e.EventType == EventTypes.ArticleCreate));
        (await MediaArticleAsync(_b, mediaId)).Should().Be(article.Id.ToString());
    }

    [Fact]
    public async Task ALinkToAPurgedArticle_AppliesWithoutAnError()
    {
        var article = await _a.ArticleService.CreateAsync("With a file", "/Work", [], "body");
        await SyncAsync(_a, _b);
        await _b.HardDeleteService.DeleteArticleAsync(article.Id, 1, null, CancellationToken.None);
        _a.Clock.Update(1_000);
        var mediaId = await AddMediaAsync(_a, null);
        await _a.EventLogger.LogMediaLinkAsync(mediaId, article.Id, _a.Clock.Tick());

        var sync = async () => await SyncAsync(_a, _b);

        await sync.Should().NotThrowAsync();
        (await MediaArticleAsync(_b, mediaId)).Should().BeNull();
    }

    // The purge of an article (P), an attachment (M) and an edit (E) made by another node, in every order on a third one.
    [Theory]
    [InlineData("PME")]
    [InlineData("PEM")]
    [InlineData("MPE")]
    [InlineData("MEP")]
    [InlineData("EPM")]
    [InlineData("EMP")]
    public async Task AnAttachmentNewerThanThePurge_StaysWithTheArticleThatSurvived(string order)
    {
        var (c, article, mediaId) = await PurgeMediaEditAsync(order, attachmentIsNewer: true);
        await using var _ = new Disposer(c);

        (await c.ArticleRepo.GetByIdAsync(article))!.Title.Should().Be("Edited after the purge");
        (await MediaArticleAsync(c, mediaId)).Should().Be(article.ToString());
    }

    [Theory]
    [InlineData("PME")]
    [InlineData("PEM")]
    [InlineData("MPE")]
    [InlineData("MEP")]
    [InlineData("EPM")]
    [InlineData("EMP")]
    public async Task AnAttachmentOlderThanThePurge_IsGoneWhateverTheOrder(string order)
    {
        var (c, article, mediaId) = await PurgeMediaEditAsync(order, attachmentIsNewer: false);
        await using var _ = new Disposer(c);

        (await c.ArticleRepo.GetByIdAsync(article))!.Title.Should().Be("Edited after the purge");
        (await CountAsync(c, "SELECT COUNT(*) FROM tbl_media WHERE id = @id AND article_id IS NOT NULL", new { id = mediaId })).Should().Be(0);
    }

    [Fact]
    public async Task AnAttachmentSetAsideByAPurge_GetsItsWholeDayAgain()
    {
        var (c, _, mediaId) = await PurgeMediaEditAsync("M", attachmentIsNewer: true);
        await using var disposer = new Disposer(c);
        await AgeAsync(c, mediaId); // it came two days ago
        await c.ApplyFromAsync(_a, (await OwnEventsAsync(_a)).Single(e => e.EventType == EventTypes.HardDelete));

        await CleanUpAsync(c, role: null);

        (await CountAsync(c, "SELECT COUNT(*) FROM tbl_media WHERE id = @id", new { id = mediaId }))
            .Should().Be(1, "it waits again for the edit that brings its article back");
    }

    // ── Waiting attachments ─────────────────────────────────────────────────────

    // A push from one peer and a pull from another apply at the same time: the article lands at the worst moment.
    [Theory]
    [InlineData(EventTypes.MediaCreate, "the check and the write")]
    [InlineData(EventTypes.MediaCreate, "the article and its linking")]
    [InlineData(EventTypes.MediaLink, "the check and the write")]
    [InlineData(EventTypes.MediaLink, "the article and its linking")]
    public async Task AnAttachmentAppliedAtTheSameTimeAsItsArticle_EndsLinked(string kind, string between)
    {
        var (c, article, mediaId, attachment, write) = await AttachmentAndItsArticleAsync(kind);
        await using var _ = new Disposer(c);

        if (between == "the check and the write")
        {
            c.Media.RunBefore(WaitingWriteOf(kind), () => c.ApplyFromAsync(_a, write));
            await c.ApplyFromAsync(_a, attachment);
        }
        else
        {
            c.Media.RunBefore(nameof(IMediaRepository.AttachAwaitingAsync), () => c.ApplyFromAsync(_a, attachment));
            await c.ApplyFromAsync(_a, write);
        }

        c.Media.Ran.Should().BeTrue("the other apply must have landed in between");
        (await MediaArticleAsync(c, mediaId)).Should().Be(article.Id.ToString());
    }

    // The process died, or the write failed, between setting the attachment aside and linking it: the peer sends it again.
    [Theory]
    [InlineData(EventTypes.MediaCreate)]
    [InlineData(EventTypes.MediaLink)]
    public async Task AnAttachmentEventSentAgainAfterAFailedLinking_LinksIt(string kind)
    {
        var (c, article, mediaId, attachment, write) = await AttachmentAndItsArticleAsync(kind);
        await using var _ = new Disposer(c);
        await LeaveWaitingBesideItsArticleAsync(c, kind, attachment, write);

        await c.ApplyFromAsync(_a, attachment);

        (await MediaArticleAsync(c, mediaId)).Should().Be(article.Id.ToString());
    }

    [Theory]
    [InlineData(EventTypes.MediaCreate)]
    [InlineData(EventTypes.MediaLink)]
    public async Task TheCleanUp_LinksAWaitingAttachmentWhoseArticleArrived_InsteadOfRemovingIt(string kind)
    {
        var (c, article, mediaId, attachment, write) = await AttachmentAndItsArticleAsync(kind);
        await using var _ = new Disposer(c);
        await LeaveWaitingBesideItsArticleAsync(c, kind, attachment, write);
        await AgeAsync(c, mediaId);

        await CleanUpAsync(c, role: null);

        (await MediaArticleAsync(c, mediaId)).Should().Be(article.Id.ToString());
    }

    // Node A put an upload of node B into its article, and the link reaches B before the article does.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ALinkToALocalUpload_ThatComesBeforeItsArticle_IsKeptOnlyFromASuperadmin(bool sentByASuperadmin)
    {
        var mediaId = await AddMediaAsync(_b, null, uploadedBy: "u5");
        await SyncAsync(_b, _a);
        var article = await _a.ArticleService.CreateAsync("With their file", "/Work", [], "body");
        await _a.EventLogger.LogMediaLinkAsync(mediaId, article.Id, _a.Clock.Tick());
        if (!sentByASuperadmin)
        {
            var sender = (await _a.NodeRepo.GetAsync())!.NodeId;
            using var conn = _b.Factory.CreateConnection();
            await conn.ExecuteAsync("UPDATE tbl_whitelist SET is_superadmin = 0 WHERE lower(node_id) = lower(@id)", new { id = sender.ToString() });
        }
        var events = await OwnEventsAsync(_a);

        await _b.ApplyFromAsync(_a, events.Single(e => e.EventType == EventTypes.MediaLink));
        (await MediaArticleAsync(_b, mediaId)).Should().BeNull("there is no article yet");
        var uploader = await UploadedByAsync(_b, mediaId);
        await _b.ApplyFromAsync(_a, events.Single(e => e.EventType == EventTypes.ArticleCreate));

        if (sentByASuperadmin)
        {
            uploader.Should().Be(BeeMemoryBank.Core.Models.Media.AwaitingByLink(article.Id));
            (await MediaArticleAsync(_b, mediaId)).Should().Be(article.Id.ToString());
        }
        else
        {
            uploader.Should().Be("u5", "a node without that right cannot take an upload away from the person who made it");
            (await MediaArticleAsync(_b, mediaId)).Should().BeNull();
        }
    }

    [Fact]
    public async Task AWaitingAttachmentThatWasDeleted_StaysUnlinkedWhenTheArticleArrives()
    {
        var article = await _a.ArticleService.CreateAsync("With a file", "/Work", [], "body");
        var mediaId = await AddMediaAsync(_a, article.Id);
        await _a.EventLogger.LogMediaDeleteAsync(mediaId);
        var events = await OwnEventsAsync(_a);

        foreach (var type in new[] { EventTypes.MediaCreate, EventTypes.MediaDelete, EventTypes.ArticleCreate })
            await _b.ApplyFromAsync(_a, events.Single(e => e.EventType == type));

        (await CountAsync(_b, "SELECT COUNT(*) FROM tbl_media WHERE id = @id AND status = 'D' AND article_id IS NULL", new { id = mediaId }))
            .Should().Be(1);
    }

    // A blind node stores a sealed article without applying it, so nothing there ever links what waits for it.
    [Theory]
    [InlineData("blind", 1)]
    [InlineData(null, 0)]
    public async Task TheCleanUp_KeepsAWaitingAttachmentOnABlindNodeOnly(string? role, int kept)
    {
        var article = await _a.ArticleService.CreateAsync("With a file", "/Work", [], "body");
        var mediaId = await AddMediaAsync(_a, article.Id);
        await _b.ApplyFromAsync(_a, (await OwnEventsAsync(_a)).Single(e => e.EventType == EventTypes.MediaCreate));
        await AgeAsync(_b, mediaId);

        await CleanUpAsync(_b, role);

        (await CountAsync(_b, "SELECT COUNT(*) FROM tbl_media WHERE id = @id", new { id = mediaId })).Should().Be(kept);
    }

    // The clean-up has picked its rows; what happens to one before its turn decides whether it still goes.
    [Theory]
    [InlineData("nothing happens")]
    [InlineData("its article arrives")]
    [InlineData("a new upload takes its name")]
    public async Task TheCleanUp_AsksAgainAtTheMomentItRemovesAnOrphan(string meanwhile)
    {
        var article = await _a.ArticleService.CreateAsync("With a file", "/Work", [], "body");
        var mediaId = await AddMediaAsync(_a, article.Id);
        var events = await OwnEventsAsync(_a);
        await _b.ApplyFromAsync(_a, events.Single(e => e.EventType == EventTypes.MediaCreate));
        await AgeAsync(_b, mediaId);
        var (mediaDir, file) = MediaFile(mediaId);
        var (media, hooks) = Hooked(_b);
        hooks.RunAfter(nameof(IMediaRepository.GetOrphanedOlderThanAsync), meanwhile switch
        {
            "its article arrives" => () => _b.ApplyFromAsync(_a, events.Single(e => e.EventType == EventTypes.ArticleCreate)),
            // As a restore does: the row is replaced by one that has only now begun to wait.
            "a new upload takes its name" => () => ExecuteAsync(_b, "UPDATE tbl_media SET created_at = @at, received_at = @at WHERE id = @mediaId",
                new { at = DateTime.UtcNow, mediaId }),
            _ => () => Task.CompletedTask,
        });

        await CleanUpAsync(_b, role: null, media, mediaDir);

        hooks.Ran.Should().BeTrue();
        var stays = meanwhile != "nothing happens";
        (await CountAsync(_b, "SELECT COUNT(*) FROM tbl_media WHERE id = @id", new { id = mediaId })).Should().Be(stays ? 1 : 0);
        File.Exists(file).Should().Be(stays);
        if (meanwhile == "its article arrives")
            (await MediaArticleAsync(_b, mediaId)).Should().Be(article.Id.ToString());
    }

    [Fact]
    public async Task TheCleanUp_KeepsADeletedRowThatCameBackBeforeItsTurn()
    {
        var mediaId = await AddMediaAsync(_b, null, uploadedBy: "u5");
        await ExecuteAsync(_b, "UPDATE tbl_media SET status = 'D', deleted_at = @at WHERE id = @mediaId",
            new { at = DateTime.UtcNow.AddDays(-40).ToString("o"), mediaId });
        var (mediaDir, file) = MediaFile(mediaId);
        var (media, hooks) = Hooked(_b);
        hooks.RunAfter(nameof(IMediaRepository.GetDeletedOlderThanAsync),
            () => ExecuteAsync(_b, "UPDATE tbl_media SET status = 'A', deleted_at = NULL WHERE id = @mediaId", new { mediaId }));

        await CleanUpAsync(_b, role: null, media, mediaDir);

        hooks.Ran.Should().BeTrue();
        (await CountAsync(_b, "SELECT COUNT(*) FROM tbl_media WHERE id = @id AND status = 'A'", new { id = mediaId })).Should().Be(1);
        File.Exists(file).Should().BeTrue();
    }

    [Fact]
    public async Task AFolderPurge_RecordsNoDeletedArticleForOneItKept()
    {
        var edited = await _a.ArticleService.CreateAsync("Edited", "/Old", [], "v1");
        await SyncAsync(_a, _b);
        _b.Clock.Update(1_000);
        await _b.ArticleService.UpdateAsync(edited.Id, title: "Edited later");

        await PurgeLiveFolderAsync(_a, "/Old");
        await SyncAsync(_a, _b);

        (await AuditedArticlesAsync(_a, edited.Id)).Should().Equal(1);
        (await AuditedArticlesAsync(_b, edited.Id)).Should().Equal(0);
    }

    // ── One transaction, one number ─────────────────────────────────────────────

    [Fact]
    public async Task WhenTheEventCannotBeWritten_NothingIsPurged()
    {
        var article = await _a.ArticleService.CreateAsync("Stays", "/Work", [], "body");
        using (var conn = _a.Factory.CreateConnection())
            await conn.ExecuteAsync(@"CREATE TRIGGER refuse_hard_delete BEFORE INSERT ON tbl_event WHEN NEW.event_type = 'hard_delete'
                BEGIN SELECT RAISE(ABORT, 'refused by the test'); END");

        var byArticle = async () => await _a.HardDeleteService.DeleteArticleAsync(article.Id, 1, null, CancellationToken.None);
        var byFolder = async () => await PurgeLiveFolderAsync(_a, "/Work");

        await byArticle.Should().ThrowAsync<Exception>();
        await byFolder.Should().ThrowAsync<Exception>();
        (await _a.ArticleRepo.GetByIdAsync(article.Id)).Should().NotBeNull();
        (await CountAsync(_a, "SELECT COUNT(*) FROM tbl_hard_delete_audit", null)).Should().Be(0);
    }

    [Fact]
    public async Task TheAuditRowAndTheEventCarryTheSameNumber()
    {
        await _a.ArticleService.CreateAsync("Gone", "/Work", [], "body");

        await PurgeLiveFolderAsync(_a, "/Work");

        var purge = (await OwnEventsAsync(_a)).Single(e => e.EventType == EventTypes.HardDelete);
        var audited = await CountAsync(_a,
            "SELECT COUNT(*) FROM tbl_hard_delete_audit WHERE lamport_ts <> @ts AND entity_type <> 'folder_trace'", new { ts = purge.LamportTs });
        audited.Should().Be(0);
        (await CountAsync(_a, "SELECT COUNT(*) FROM tbl_hard_delete_audit WHERE entity_identifier = '/Work' AND lamport_ts = @ts",
            new { ts = purge.LamportTs })).Should().Be(1);
    }

    // ── Mixed versions ──────────────────────────────────────────────────────────

    [Fact]
    public async Task AnEventThatNamesOnlyAPath_PurgesOnlyWhatIsOlderThanIt()
    {
        var old = await _a.ArticleService.CreateAsync("Old", "/Old", [], "v1");
        await SyncAsync(_a, _b);
        _b.Clock.Update(1_000);
        var newer = await _b.ArticleService.CreateAsync("Newer", "/Old/Sub", [], "after the purge");

        await LogPathOnlyPurgeAsync(_a, "/Old");
        await SyncAsync(_a, _b);

        (await _b.ArticleRepo.GetByIdAsync(old.Id)).Should().BeNull();
        (await _b.ArticleRepo.GetByIdAsync(newer.Id)).Should().NotBeNull();
        (await CountAsync(_b, "SELECT COUNT(*) FROM tbl_folder WHERE path IN ('/Old', '/Old/Sub') AND status = 'A'", null)).Should().Be(2);
    }

    [Fact]
    public async Task AnEventThatNamesOnlyAPath_TakesNothingFromTheTrashOfDeletedSubfolders()
    {
        await _a.FolderService.CreateAsync("/Old");
        var sub = await _a.FolderService.CreateAsync("/Old/Sub");
        var trashed = await _a.ArticleService.CreateAsync("Trashed", "/Old/Sub", [], "body");
        await _a.ArticleService.DeleteAsync(trashed.Id);
        await _a.FolderService.DeleteAsync(sub.Id);
        await SyncAsync(_a, _b);

        _a.Clock.Update(1_000);
        await LogPathOnlyPurgeAsync(_a, "/Old");
        await SyncAsync(_a, _b);

        (await _b.ArticleRepo.GetByIdAsync(trashed.Id, includeDeleted: true)).Should().NotBeNull("the event names no subfolder");
    }

    // ── What the purge of a deleted folder row remembers ────────────────────────

    [Fact]
    public async Task AnArticleWrittenBeforeItsFolderWasDeletedAndPurged_LandsInTheRootOnBothNodes()
    {
        var folder = await _a.FolderService.CreateAsync("/Gone");
        await SyncAsync(_a, _b);
        var offline = await _b.ArticleService.CreateAsync("Offline", "/Gone", [], "written before the deletion");
        _a.Clock.Update(1_000);
        await _a.FolderService.DeleteAsync(folder.Id);
        await PurgeRowAsync(_a, folder.Id);

        await SyncAsync(_a, _b);
        await SyncAsync(_b, _a);

        foreach (var node in new[] { _a, _b })
        {
            (await node.ArticleRepo.GetByIdAsync(offline.Id))!.TreePath.Should().Be("/");
            (await CountAsync(node, "SELECT COUNT(*) FROM tbl_folder WHERE path = '/Gone'", null)).Should().Be(0);
        }
    }

    [Fact]
    public async Task ALateDeleteOfThePurgedFolder_DoesNotReachTheLiveFolderOfThatPath()
    {
        var dead = await DeadAndLiveFolderAsync("/Projects");
        await SyncAsync(_a, _b);
        _b.Clock.Update(2_000);
        await PurgeRowAsync(_b, dead);

        // The same deletion again, as a node that made it too would send it: newer than the live folder, older than the purge.
        _a.Clock.Update(1_000);
        await _a.EventLogger.LogFolderDeleteAsync(dead, "/Projects", DateTime.UtcNow);
        var again = (await OwnEventsAsync(_a)).Last();
        await _b.ApplyFromAsync(_a, again);

        (await CountAsync(_b, "SELECT COUNT(*) FROM tbl_folder WHERE path = '/Projects' AND status = 'A'", null)).Should().Be(1);
    }

    [Fact]
    public async Task ADeletionOfThePurgedFolderNewerThanThePurge_DoesNotReachTheNewFolderOfThatPath_OnEitherNode()
    {
        var old = await _a.FolderService.CreateAsync("/Projects");
        await SyncAsync(_a, _b);
        await _a.FolderService.DeleteAsync(old.Id);
        await PurgeRowAsync(_a, old.Id);
        var created = await _a.FolderService.CreateAsync("/Projects");
        var article = await _a.ArticleService.CreateAsync("In the new one", "/Projects", [], "body");
        // Node B deletes the old folder too, offline and much later by its clock.
        _b.Clock.Update(1_000);
        await _b.FolderService.DeleteAsync(old.Id);

        await SyncAsync(_a, _b);
        await SyncAsync(_b, _a);

        foreach (var node in new[] { _a, _b })
        {
            (await CountAsync(node, "SELECT COUNT(*) FROM tbl_folder WHERE id = @id AND status = 'A'", new { id = created.Id })).Should().Be(1);
            (await node.ArticleRepo.GetByIdAsync(article.Id))!.TreePath.Should().Be("/Projects");
        }
    }

    [Fact]
    public async Task APurgeAppliedAgain_BecauseItsEventWasNotWritten_TakesNothingMore()
    {
        var first = await _a.FolderService.CreateAsync("/Twin");
        await _a.FolderService.DeleteAsync(first.Id);
        var second = await _a.FolderService.CreateAsync("/Twin");
        await _a.FolderService.DeleteAsync(second.Id);
        await SyncAsync(_a, _b);
        await PurgeRowAsync(_a, first.Id);
        var purge = (await OwnEventsAsync(_a)).Single(e => e.EventType == EventTypes.HardDelete);
        using (var conn = _b.Factory.CreateConnection())
            await conn.ExecuteAsync(@"CREATE TRIGGER lose_hard_delete BEFORE INSERT ON tbl_event WHEN NEW.event_type = 'hard_delete'
                BEGIN SELECT RAISE(ABORT, 'lost by the test'); END");

        var interrupted = async () => await _b.ApplyFromAsync(_a, purge);
        await interrupted.Should().ThrowAsync<Exception>();
        using (var conn = _b.Factory.CreateConnection())
            await conn.ExecuteAsync("DROP TRIGGER lose_hard_delete");
        await _b.ApplyFromAsync(_a, purge);

        (await CountAsync(_b, "SELECT COUNT(*) FROM tbl_folder WHERE id = @id", new { id = first.Id })).Should().Be(0);
        (await CountAsync(_b, "SELECT COUNT(*) FROM tbl_folder WHERE id = @id", new { id = second.Id })).Should().Be(1);
        (await CountAsync(_b, "SELECT COUNT(*) FROM tbl_hard_delete_audit WHERE entity_type = 'folder'", null)).Should().Be(1);
    }

    [Fact]
    public async Task AFolderRenamedOntoThePurgedPathAfterThePurge_KeepsItsArticles()
    {
        var old = await _a.FolderService.CreateAsync("/Old");
        var photos = await _a.FolderService.CreateAsync("/Photos");
        var photo = await _a.ArticleService.CreateAsync("Photo", "/Photos", [], "body");
        await SyncAsync(_a, _b);

        // Node B, offline and later by its clock: the old folder goes to the trash and another one takes its name.
        _b.Clock.Update(2_000);
        await _b.FolderService.DeleteAsync(old.Id);
        await _b.FolderService.RenameAsync(photos.Id, "Old");

        await PurgeLiveFolderAsync(_a, "/Old");
        await SyncAsync(_a, _b);

        (await _b.ArticleRepo.GetByIdAsync(photo.Id)).Should().NotBeNull("the article was never in the purged folder");
        (await CountAsync(_b, "SELECT COUNT(*) FROM tbl_folder WHERE id = @id AND status = 'A'", new { id = photos.Id })).Should().Be(1);

        await SyncAsync(_b, _a);
        (await _a.ArticleRepo.GetByIdAsync(photo.Id))!.TreePath.Should().Be("/Old");
    }

    // ── Mixed versions: what a 2.12 node does with the new event ────────────────

    [Fact]
    public async Task ANodeThatReadsOnlyTypeAndIdentifier_FindsNothingToPurgeForADeletedFolderRow()
    {
        var dead = await DeadAndLiveFolderAsync("/Projects");
        await _a.ArticleService.CreateAsync("Live", "/Projects", [], "body");
        await _a.ArticleService.CreateAsync("Deeper", "/Projects/Sub", [], "body");
        await SyncAsync(_a, _b);

        await PurgeRowAsync(_a, dead);
        var purge = (await OwnEventsAsync(_a)).Single(e => e.EventType == EventTypes.HardDelete);
        var old = System.Text.Json.JsonSerializer.Deserialize<PayloadOfTwoTwelve>(purge.Payload)!;

        // The selection of 2.12 (HardDeleteService.PurgeFolderSubtreeAsync at d120abd0), by the identifier it reads.
        var (lo, hi) = BeeMemoryBank.Core.Services.TreePathSql.DescendantRange(old.entity_identifier);
        var args = new { folderPath = old.entity_identifier, lo, hi };
        old.entity_type.Should().Be("folder");
        (await CountAsync(_b, "SELECT COUNT(*) FROM tbl_article WHERE tree_path = @folderPath OR (tree_path >= @lo AND tree_path < @hi)", args)).Should().Be(0);
        (await CountAsync(_b, "SELECT COUNT(*) FROM tbl_folder WHERE path = @folderPath OR (path >= @lo AND path < @hi)", args)).Should().Be(0);
    }

    [Fact]
    public async Task ANodeThatReadsOnlyTypeAndIdentifier_GetsThePathOfALiveFolder()
    {
        await _a.ArticleService.CreateAsync("Live", "/Work", [], "body");

        await PurgeLiveFolderAsync(_a, "/Work");

        var purge = (await OwnEventsAsync(_a)).Single(e => e.EventType == EventTypes.HardDelete);
        System.Text.Json.JsonSerializer.Deserialize<PayloadOfTwoTwelve>(purge.Payload)!.entity_identifier.Should().Be("/Work");
    }

    private sealed record PayloadOfTwoTwelve(string entity_type, string entity_identifier, DateTime deleted_at);

    // ── Preview and deletion ────────────────────────────────────────────────────

    [Theory]
    [InlineData("article")]
    [InlineData("edit")]
    [InlineData("comment")]
    [InlineData("rule")]
    public async Task WhenTheFolderChangedSinceThePreview_TheDeletionRefuses(string change)
    {
        var article = await _a.ArticleService.CreateAsync("Seen", "/Work", [], "body");
        var folder = await LiveFolderIdAsync(_a, "/Work");
        var preview = (await _a.HardDeleteService.PreviewFolderAsync(folder, CancellationToken.None))!;

        if (change == "article") await _a.ArticleService.CreateAsync("Unseen", "/Work/Sub", [], "body");
        else if (change == "edit") await _a.ArticleService.UpdateAsync(article.Id, title: "Rewritten");
        else if (change == "comment") await AddCommentRowAsync(_a, article.Id);
        else await AddUserRuleAsync(_a, "guest", folder, "deny");
        var delete = async () => await _a.HardDeleteService.DeleteFolderAsync(folder, preview.Status, preview.Token, 1, null, CancellationToken.None);

        await delete.Should().ThrowAsync<HardDeletePreviewOutdatedException>();
        (await _a.ArticleRepo.GetByIdAsync(article.Id)).Should().NotBeNull();
    }

    [Fact]
    public async Task APurgeThatExpectsAnotherStatus_Refuses()
    {
        await _a.ArticleService.CreateAsync("Seen", "/Work", [], "body");
        var folder = await LiveFolderIdAsync(_a, "/Work");
        var preview = (await _a.HardDeleteService.PreviewFolderAsync(folder, CancellationToken.None))!;

        var delete = async () => await _a.HardDeleteService.DeleteFolderAsync(folder, "D", preview.Token, 1, null, CancellationToken.None);

        await delete.Should().ThrowAsync<HardDeletePreviewOutdatedException>();
    }

    // ── Helpers ─────────────────────────────────────────────────────────────────

    private static async Task<SyncTestFixture> NewNodeAsync(string name)
    {
        var node = new ConcreteFixture();
        await InitializeNodeAsync(node, name);
        return node;
    }

    private static async Task InitializeNodeAsync(SyncTestFixture node, string name)
    {
        await node.InitializeAsync();
        await node.InitService.InitializeAsync("admin", name, "pass");
        await node.Session.UnlockAsync("pass");
    }

    private static async Task<List<int>> AuditedArticlesAsync(SyncTestFixture node, Guid articleId)
    {
        using var conn = node.Factory.CreateConnection();
        return (await conn.QueryAsync<int>(
            "SELECT deleted_articles FROM tbl_hard_delete_audit WHERE entity_type = 'article' AND lower(entity_identifier) = @id",
            new { id = articleId.ToString() })).ToList();
    }

    private static Task TrustAsync(SyncTestFixture node, NodeIdentity peer) => node.WhitelistRepo.CreateAsync(new WhitelistEntry
    {
        NodeId = peer.NodeId, DisplayName = peer.DisplayName, Ed25519PublicKey = peer.Ed25519PublicKey,
        Status = "A", CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow,
        IsSuperadmin = true  // hard-delete events require a superadmin originator
    });

    private async Task<List<SyncEvent>> OwnEventsAsync(SyncTestFixture node)
    {
        var id = (await node.NodeRepo.GetAsync())!.NodeId;
        return (await node.EventLogRepo.GetAfterSequenceAsync(0, 10_000)).Where(e => e.NodeId == id).ToList();
    }

    private async Task SyncAsync(SyncTestFixture from, SyncTestFixture to)
    {
        var after = _sent.GetValueOrDefault(from);
        foreach (var evt in (await OwnEventsAsync(from)).Where(e => e.SequenceNum > after))
        {
            await to.ApplyFromAsync(from, evt);
            _sent[from] = evt.SequenceNum;
        }
    }

    /// <summary>A deleted folder row at <paramref name="path"/> and a live one created after it; returns the deleted row's id.</summary>
    private async Task<Guid> DeadAndLiveFolderAsync(string path)
    {
        var dead = await _a.FolderService.CreateAsync(path);
        await _a.FolderService.DeleteAsync(dead.Id);
        await _a.FolderService.CreateAsync(path);
        return dead.Id;
    }

    private static async Task<Guid> LiveFolderIdAsync(SyncTestFixture node, string path) =>
        (await node.FolderRepo.GetByPathAsync(path))!.Id;

    /// <summary>What "Delete Forever" on one folder row of the list does: the preview, then the deletion it describes.</summary>
    private static async Task<HardDeleteResult> PurgeRowAsync(SyncTestFixture node, Guid folderId)
    {
        var preview = (await node.HardDeleteService.PreviewFolderAsync(folderId, CancellationToken.None))!;
        return await node.HardDeleteService.DeleteFolderAsync(folderId, preview.Status, preview.Token, 1, null, CancellationToken.None);
    }

    private static async Task PurgeLiveFolderAsync(SyncTestFixture node, string path) =>
        await PurgeRowAsync(node, await LiveFolderIdAsync(node, path));

    /// <summary>A purge as a 2.12 node writes it: the path and nothing else.</summary>
    private static Task LogPathOnlyPurgeAsync(SyncTestFixture node, string path) =>
        node.EventLogger.LogHardDeleteAsync("folder", path, node.Clock.Tick());

    private static async Task<int> CountAsync(SyncTestFixture node, string sql, object? args)
    {
        using var conn = node.Factory.CreateConnection();
        return await conn.ExecuteScalarAsync<int>(sql, args);
    }

    private static async Task AddCommentRowAsync(SyncTestFixture node, Guid articleId)
    {
        using var conn = node.Factory.CreateConnection();
        await conn.ExecuteAsync(
            "INSERT INTO tbl_comment (article_id, text, created_at, comment_id) VALUES (@articleId, 'a comment', @now, @commentId)",
            new { articleId, now = DateTime.UtcNow, commentId = Guid.NewGuid() });
    }

    private static string WaitingWriteOf(string kind) =>
        kind == EventTypes.MediaCreate ? nameof(IMediaRepository.CreateAsync) : nameof(IMediaRepository.AwaitArticleAsync);

    /// <summary>Node A's article with an attachment, and a third node that has neither yet (only the upload, for a link).</summary>
    private async Task<(HookedFixture C, Article Article, Guid Media, SyncEvent Attachment, SyncEvent Write)> AttachmentAndItsArticleAsync(string kind)
    {
        var c = new HookedFixture();
        await InitializeNodeAsync(c, "NodeC");
        await TrustAsync(c, (await _a.NodeRepo.GetAsync())!);
        Article article;
        Guid mediaId;
        if (kind == EventTypes.MediaCreate)
        {
            article = await _a.ArticleService.CreateAsync("With a file", "/Work", [], "body");
            mediaId = await AddMediaAsync(_a, article.Id);
        }
        else
        {
            mediaId = await AddMediaAsync(_a, null);
            article = await _a.ArticleService.CreateAsync("With a file", "/Work", [], "body");
            await _a.EventLogger.LogMediaLinkAsync(mediaId, article.Id, _a.Clock.Tick());
        }
        var events = await OwnEventsAsync(_a);
        if (kind == EventTypes.MediaLink)
            await c.ApplyFromAsync(_a, events.Single(e => e.EventType == EventTypes.MediaCreate));
        return (c, article, mediaId, events.Single(e => e.EventType == kind), events.Single(e => e.EventType == EventTypes.ArticleCreate));
    }

    /// <summary>The article arrives between the check and the write, and the linking after the write fails.</summary>
    private async Task LeaveWaitingBesideItsArticleAsync(HookedFixture c, string kind, SyncEvent attachment, SyncEvent write)
    {
        c.Media.RunBefore(WaitingWriteOf(kind), async () =>
        {
            await c.ApplyFromAsync(_a, write);
            c.Media.RunBefore(nameof(IMediaRepository.AttachAwaitingAsync), () => throw new IOException("the process died here"));
        });
        var first = async () => await c.ApplyFromAsync(_a, attachment);
        await first.Should().ThrowAsync<IOException>();
    }

    private static async Task AgeAsync(SyncTestFixture node, Guid mediaId)
    {
        using var conn = node.Factory.CreateConnection();
        await conn.ExecuteAsync("UPDATE tbl_media SET created_at = @at, received_at = @at WHERE id = @mediaId", new { at = DateTime.UtcNow.AddDays(-2), mediaId });
    }

    private static async Task ExecuteAsync(SyncTestFixture node, string sql, object args)
    {
        using var conn = node.Factory.CreateConnection();
        await conn.ExecuteAsync(sql, args);
    }

    private static (string Dir, string File) MediaFile(Guid mediaId)
    {
        var dir = Path.Combine(Path.GetTempPath(), $"bmb_media_{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        var file = Path.Combine(dir, $"{mediaId}.enc");
        File.WriteAllBytes(file, [1, 2, 3]);
        return (dir, file);
    }

    private static (IMediaRepository Repository, HookedMediaRepository Hooks) Hooked(SyncTestFixture node)
    {
        var proxy = System.Reflection.DispatchProxy.Create<IMediaRepository, HookedMediaRepository>();
        var hooks = (HookedMediaRepository)(object)proxy;
        hooks.Inner = new BeeMemoryBank.Storage.Sqlite.MediaRepository(node.Factory, new CallerScopeHolder());
        return (proxy, hooks);
    }

    private static async Task CleanUpAsync(SyncTestFixture node, string? role, IMediaRepository? media = null, string? mediaDir = null)
    {
        await using var services = new ServiceCollection()
            .AddSingleton(node.BodyRepo).AddSingleton(node.TombstoneRepo).AddSingleton(node.ConflictRepo).AddSingleton(node.CommentRepo)
            .AddSingleton<IMediaRepository>(media ?? new BeeMemoryBank.Storage.Sqlite.MediaRepository(node.Factory, new CallerScopeHolder()))
            .AddSingleton<IBlobRepository>(new BeeMemoryBank.Storage.Sqlite.BlobRepository(node.Factory))
            .AddSingleton(new MediaStorageOptions(mediaDir ?? Path.Combine(Path.GetTempPath(), $"bmb_no_media_{Guid.NewGuid():N}")))
            .AddSingleton<INodeRole>(new EnvironmentNodeRole(role))
            .BuildServiceProvider();
        await new CleanupService(services.GetRequiredService<IServiceScopeFactory>(), NullLogger<CleanupService>.Instance)
            .RunCleanupAsync(CancellationToken.None);
    }

    private static async Task<string?> UploadedByAsync(SyncTestFixture node, Guid mediaId)
    {
        using var conn = node.Factory.CreateConnection();
        return await conn.ExecuteScalarAsync<string?>("SELECT uploaded_by FROM tbl_media WHERE id = @mediaId", new { mediaId });
    }

    private static async Task<Guid> AddMediaAsync(SyncTestFixture node, Guid? articleId, string? uploadedBy = null)
    {
        var media = new BeeMemoryBank.Core.Models.Media
        {
            Id = Guid.NewGuid(), ArticleId = articleId, FileName = "a.png", ContentType = "image/png", FileSize = 3,
            EncryptedDek = [1], DekIV = [2], IV = [3], Status = "A", LamportTs = node.Clock.Tick(), CreatedAt = DateTime.UtcNow,
            UploadedBy = uploadedBy,
        };
        await new BeeMemoryBank.Storage.Sqlite.MediaRepository(node.Factory, new BeeMemoryBank.Core.Services.CallerScopeHolder()).CreateAsync(media);
        await node.EventLogger.LogMediaCreateAsync(media, [9, 9, 9]);
        return media.Id;
    }

    private static async Task<string?> MediaArticleAsync(SyncTestFixture node, Guid mediaId)
    {
        using var conn = node.Factory.CreateConnection();
        var rows = (await conn.QueryAsync<string?>("SELECT article_id FROM tbl_media WHERE id = @mediaId AND status = 'A'", new { mediaId })).ToList();
        rows.Should().ContainSingle("the attachment is kept");
        return rows[0]?.ToLowerInvariant();
    }

    private async Task<(SyncTestFixture C, Guid Article, Guid Media)> PurgeMediaEditAsync(string order, bool attachmentIsNewer)
    {
        var c = await NewNodeAsync("NodeC");
        await TrustAsync(c, (await _a.NodeRepo.GetAsync())!);
        await TrustAsync(c, (await _b.NodeRepo.GetAsync())!);

        var article = await _a.ArticleService.CreateAsync("Purged", "/Work", [], "body");
        var create = (await OwnEventsAsync(_a)).Single(e => e.EventType == EventTypes.ArticleCreate);
        await SyncAsync(_a, _b);
        await c.ApplyFromAsync(_a, create);

        Guid mediaId;
        if (attachmentIsNewer)
        {
            await _a.HardDeleteService.DeleteArticleAsync(article.Id, 1, null, CancellationToken.None);
            _b.Clock.Update(1_000);
            mediaId = await AddMediaAsync(_b, article.Id);
        }
        else
        {
            mediaId = await AddMediaAsync(_b, article.Id);
            _a.Clock.Update(1_000);
            await _a.HardDeleteService.DeleteArticleAsync(article.Id, 1, null, CancellationToken.None);
            _b.Clock.Update(2_000);
        }
        await _b.ArticleService.UpdateAsync(article.Id, title: "Edited after the purge");

        var events = new Dictionary<char, (SyncTestFixture From, SyncEvent Event)>
        {
            ['P'] = (_a, (await OwnEventsAsync(_a)).Single(e => e.EventType == EventTypes.HardDelete)),
            ['M'] = (_b, (await OwnEventsAsync(_b)).Single(e => e.EventType == EventTypes.MediaCreate)),
            ['E'] = (_b, (await OwnEventsAsync(_b)).Single(e => e.EventType == EventTypes.ArticleUpdate)),
        };
        foreach (var step in order)
            await c.ApplyFromAsync(events[step].From, events[step].Event);
        return (c, article.Id, mediaId);
    }

    private sealed class Disposer(SyncTestFixture node) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync() => await node.DisposeAsync();
    }

    private static async Task AddUserRuleAsync(SyncTestFixture node, string username, Guid folderId, string effect)
    {
        using var conn = node.Factory.CreateConnection();
        await conn.ExecuteAsync(
            @"INSERT OR IGNORE INTO tbl_user (username, display_name, password_hash, created_at) VALUES (@username, @username, 'x', @now)",
            new { username, now = DateTime.UtcNow });
        await conn.ExecuteAsync(
            @"INSERT INTO tbl_folder_acl_entry (user_id, folder_id, effect, created_at, is_read_only)
              SELECT id, @folderId, @effect, @now, 0 FROM tbl_user WHERE username = @username",
            new { username, folderId, effect, now = DateTime.UtcNow });
    }

    private class ConcreteFixture : SyncTestFixture { }

    private sealed class HookedFixture : SyncTestFixture
    {
        public HookedMediaRepository Media { get; private set; } = null!;

        protected override IMediaRepository ApplierMediaRepository(IMediaRepository repository)
        {
            var proxy = System.Reflection.DispatchProxy.Create<IMediaRepository, HookedMediaRepository>();
            Media = (HookedMediaRepository)(object)proxy;
            Media.Inner = repository;
            return proxy;
        }
    }

    /// <summary>A media repository that runs one step, once, just before a chosen call: another apply that lands there.</summary>
    internal class HookedMediaRepository : System.Reflection.DispatchProxy
    {
        public IMediaRepository Inner { get; set; } = null!;
        public bool Ran { get; private set; }
        private string? _method;
        private Func<Task>? _step;
        private bool _after;

        public void RunBefore(string method, Func<Task> step) => (_method, _step, _after) = (method, step, false);

        /// <summary>The same, once a call that returns media rows has read them.</summary>
        public void RunAfter(string method, Func<Task> step) => (_method, _step, _after) = (method, step, true);

        protected override object? Invoke(System.Reflection.MethodInfo? method, object?[]? args)
        {
            if (_step is not { } step || method!.Name != _method) return method!.Invoke(Inner, args);
            _step = null;
            return _after ? ReadThenRunAsync(step, method, args) : RunFirstAsync(step, method, args);
        }

        private async Task<List<BeeMemoryBank.Core.Models.Media>> ReadThenRunAsync(Func<Task> step, System.Reflection.MethodInfo method, object?[]? args)
        {
            var rows = await (Task<List<BeeMemoryBank.Core.Models.Media>>)method.Invoke(Inner, args)!;
            await step();
            Ran = true;
            return rows;
        }

        private async Task RunFirstAsync(Func<Task> step, System.Reflection.MethodInfo method, object?[]? args)
        {
            await step();
            Ran = true;
            await (Task)method.Invoke(Inner, args)!;
        }
    }
}
