using System.Data;
using BeeMemoryBank.Core.Interfaces;
using BeeMemoryBank.Core.Models;
using BeeMemoryBank.Storage.Sqlite;
using Dapper;
using Microsoft.Extensions.Logging;

namespace BeeMemoryBank.Sync;

/// <summary>
/// Attachment links this node did not make when they came (tbl_media_waiting_link, migration 058). A link that came before
/// its attachment - a page of a log, a row held while the vault was locked, the order of an older node - is made when the
/// attachment arrives. A link from a node that may not publish another node's upload is refused: it keeps the file from the
/// orphan clean-up while the article that names it lives.
/// </summary>
public static class WaitingLinks
{
    /// <summary>One media_link event: what it links, its version, and whether its author was a superadmin here.</summary>
    public sealed record Link(Guid MediaId, Guid ArticleId, long LamportTs, Guid SourceNodeId, bool ByAdmin);

    public static async Task NoteAsync(IDbConnectionFactory db, Link link, bool refused)
    {
        using var conn = db.CreateConnection();
        await NoteAsync(conn, null, link, refused);
    }

    /// <summary>
    /// Keeps a link whose attachment is not here; false when it is. The look and the note are one write transaction and the
    /// insert of an attachment is another: either it comes after and finds the note, or it came before and is found here.
    /// </summary>
    internal static async Task<bool> NoteUnlessHereAsync(IDbConnectionFactory db, Link link)
    {
        using var conn = db.CreateConnection();
        using var tx = conn.BeginWriteTransaction();
        if (await conn.ExecuteScalarAsync<long>("SELECT COUNT(*) FROM tbl_media WHERE id = @media COLLATE NOCASE",
                new { media = link.MediaId.ToString() }, tx) > 0)
            return false;
        await NoteAsync(conn, tx, link, refused: false);
        tx.Commit();
        return true;
    }

    private static Task NoteAsync(IDbConnection conn, IDbTransaction? tx, Link link, bool refused) =>
        conn.ExecuteAsync(
            @"INSERT INTO tbl_media_waiting_link (media_id, article_id, lamport_ts, source_node_id, by_admin, refused, noted_at)
              VALUES (@media, @article, @lamport, @source, @byAdmin, @refused, @at)
              ON CONFLICT(media_id, article_id, source_node_id) DO UPDATE SET
                  lamport_ts = excluded.lamport_ts, by_admin = excluded.by_admin, refused = excluded.refused",
            new
            {
                media = link.MediaId.ToString(), article = link.ArticleId.ToString(), lamport = link.LamportTs,
                source = link.SourceNodeId.ToString(), byAdmin = link.ByAdmin, refused, at = DateTime.UtcNow.ToString("O"),
            }, tx);

    /// <summary>Makes the links that wait for this attachment and drops the ones it read.</summary>
    internal static async Task MakeAsync(IDbConnectionFactory db, IMediaRepository mediaRepo, IArticleRepository articleRepo,
        ILogger logger, Guid mediaId)
    {
        var waiting = await WaitingForAsync(db, mediaId);
        foreach (var link in waiting)
            if (await mediaRepo.GetByIdAsync(mediaId, includeDeleted: true) is { } row)
                await LinkAsync(db, mediaRepo, articleRepo, logger, row, link);
        await ForgetWaitingAsync(db, waiting);
    }

    /// <summary>The same for every attachment that is here and still has a link waiting: one left beside its attachment is made.</summary>
    internal static async Task MakeAllHereAsync(IDbConnectionFactory db, IMediaRepository mediaRepo, IArticleRepository articleRepo,
        ILogger logger)
    {
        List<string> here;
        using (var conn = db.CreateConnection())
            here = (await conn.QueryAsync<string>(
                @"SELECT DISTINCT l.media_id FROM tbl_media_waiting_link l JOIN tbl_media m ON l.media_id = m.id
                  WHERE l.refused = 0")).ToList();
        foreach (var id in here)
            await MakeAsync(db, mediaRepo, articleRepo, logger, Guid.Parse(id));
    }

    /// <summary>Makes one link, unless this node may not take it: a refused one is noted, so that it keeps the file.</summary>
    internal static async Task LinkAsync(IDbConnectionFactory db, IMediaRepository mediaRepo, IArticleRepository articleRepo,
        ILogger logger, Media existing, Link link)
    {
        if (existing.ArticleId != null) return;
        // Linking publishes the file to everyone who can read the article. A node without a superadmin's right does that only
        // for a file it uploaded itself; otherwise it could show others what its owner has not published yet. The file is
        // not removed for it either: somebody's article names it.
        if (!link.ByAdmin && existing.SourceNodeId != link.SourceNodeId)
        {
            await NoteAsync(db, link, refused: true);
            logger.LogWarning("media_link from {NodeId}, which is not a superadmin, for a file it did not upload; not made",
                link.SourceNodeId);
            return;
        }
        // Symmetric with ArticleService.LinkOrphanMediaAsync: never attach media to a protected
        // article, even via a peer's media_link event. Media is master-DEK-wrapped, not passphrase-
        // wrapped, so linking it to a second-layer-protected article would expose it without the
        // passphrase. A peer that links anyway (bug or malice) must not undermine that guarantee here.
        var article = await articleRepo.GetByIdAsync(link.ArticleId, includeDeleted: true);
        if (article is { Protected: true }) return;
        if (!ConflictResolver.IncomingWins(
                RowVersion.Of(existing.LamportTs, existing.SourceNodeId),
                new RowVersion(link.LamportTs, link.SourceNodeId)))
        {
            // Sent again: the first delivery may have set the row aside and failed before linking it.
            await mediaRepo.AttachAwaitingAsync(link.ArticleId);
            return;
        }
        if (article == null)
        {
            // Setting aside takes a local upload from its uploader before any article shows it; only a superadmin's link does that
            // for a file of another node.
            await mediaRepo.AwaitArticleAsync(link.MediaId, link.ArticleId, link.LamportTs, link.SourceNodeId, takeLocalUpload: link.ByAdmin);
            // As in media_create: the article may have arrived, and linked what waited, since it was looked for.
            await mediaRepo.AttachAwaitingAsync(link.ArticleId);
            return;
        }
        await mediaRepo.LinkOrphansToArticleAsync(new[] { link.MediaId }, link.ArticleId, link.LamportTs, link.SourceNodeId);
    }

    /// <summary>The links that wait for this attachment, oldest version first.</summary>
    public static async Task<List<Link>> WaitingForAsync(IDbConnectionFactory db, Guid mediaId)
    {
        using var conn = db.CreateConnection();
        var rows = await conn.QueryAsync<(string Article, long Lamport, string Source, long ByAdmin)>(
            @"SELECT article_id, lamport_ts, source_node_id, by_admin FROM tbl_media_waiting_link
              WHERE media_id = @media AND refused = 0 ORDER BY lamport_ts, source_node_id",
            new { media = mediaId.ToString() });
        return rows.Select(r => new Link(mediaId, Guid.Parse(r.Article), r.Lamport, Guid.Parse(r.Source), r.ByAdmin != 0)).ToList();
    }

    /// <summary>Drops the waiting links that have been dealt with, those and no others; refused ones stay.</summary>
    public static async Task ForgetWaitingAsync(IDbConnectionFactory db, IReadOnlyList<Link> read)
    {
        using var conn = db.CreateConnection();
        foreach (var link in read)
            await conn.ExecuteAsync(
                @"DELETE FROM tbl_media_waiting_link WHERE media_id = @media AND article_id = @article AND source_node_id = @source
                    AND lamport_ts = @lamport AND refused = 0",
                new
                {
                    media = link.MediaId.ToString(), article = link.ArticleId.ToString(), source = link.SourceNodeId.ToString(),
                    lamport = link.LamportTs,
                });
    }

    /// <summary>
    /// Drops links whose attachment never came, and refused ones that keep nothing: the file is gone or in an article, or for
    /// as long as the cutoff says there has been no live article naming it.
    /// </summary>
    public static async Task ForgetOlderThanAsync(IDbConnectionFactory db, DateTime cutoff)
    {
        using var conn = db.CreateConnection();
        await conn.ExecuteAsync(
            @"DELETE FROM tbl_media_waiting_link WHERE refused = 0 AND julianday(noted_at) < julianday(@cutoff);
              DELETE FROM tbl_media_waiting_link WHERE refused = 1 AND (
                  NOT EXISTS (SELECT 1 FROM tbl_media m WHERE tbl_media_waiting_link.media_id = m.id AND m.article_id IS NULL)
                  OR (julianday(noted_at) < julianday(@cutoff) AND NOT EXISTS (
                      SELECT 1 FROM tbl_article a WHERE tbl_media_waiting_link.article_id = a.id AND a.status = 'A')));",
            new { cutoff = cutoff.ToString("O") });
    }
}
