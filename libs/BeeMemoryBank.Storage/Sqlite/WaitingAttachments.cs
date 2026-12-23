using BeeMemoryBank.Core.Models;

namespace BeeMemoryBank.Storage.Sqlite;

/// <summary>
/// Attachments waiting for their article (<see cref="Media.AwaitingByCreate"/>, <see cref="Media.AwaitingByLink"/>): the one
/// statement of when such a row is linked, used by everything that links it. A row whose article is here must never be
/// taken for an orphan.
///
/// <para>The mark holds the article id as .NET prints it (lower case), the article row usually as SQLite binds a Guid
/// (upper case): both are looked up, by the primary key.</para>
/// </summary>
internal static class WaitingAttachments
{
    private static string MarkedId(string media) => $"substr({media}.uploaded_by, instr({media}.uploaded_by, ':') + 1)";

    private static string ItsArticle(string media) =>
        $"SELECT a.id FROM tbl_article a WHERE a.id IN (upper({MarkedId(media)}), lower({MarkedId(media)}))";

    /// <summary>A waiting row of <paramref name="media"/> (tbl_media or its alias) whose article is here, linkable or not.</summary>
    public static string ArticleIsHere(string media) =>
        $"({media}.uploaded_by LIKE '{Media.AwaitingPrefix}%' AND EXISTS ({ItsArticle(media)}))";

    /// <summary>
    /// Links every waiting row whose article is here: a deleted row stays as it is, and a link never reaches a protected
    /// article. A caller narrows it by appending conditions with AND.
    /// </summary>
    public static readonly string AttachSql = $@"
        UPDATE tbl_media SET article_id = ({ItsArticle("tbl_media")}), uploaded_by = NULL
        WHERE article_id IS NULL AND status = 'A' AND uploaded_by LIKE '{Media.AwaitingPrefix}%'
          AND EXISTS ({ItsArticle("tbl_media")}
                      AND (tbl_media.uploaded_by LIKE '{Media.AwaitingPrefix}create:%' OR a.protected = 0))";
}
