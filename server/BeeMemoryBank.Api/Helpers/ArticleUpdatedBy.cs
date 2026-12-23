using System.Text.Json;
using System.Text.Json.Nodes;
using BeeMemoryBank.Core.Interfaces;
using BeeMemoryBank.Core.Models;

namespace BeeMemoryBank.Api.Helpers;

/// <summary>
/// The <c>updatedBy</c> member of the <c>bee_get_article</c> answer on both tool surfaces,
/// <see cref="McpTools.BeeReadTools"/> over MCP and <see cref="Services.ChatToolDispatcher"/> in the built-in chat,
/// so the two cannot name different authors for one article.
/// </summary>
/// <remarks>
/// A version row is the snapshot taken before an edit of the body and carries the author of that edit
/// (<c>ArticleService.UpdateCoreAsync</c>). Only such an edit, made on this node, writes one: changing the title,
/// the path or the tags alone does not, and neither does an edit that arrives from another node by sync. So the
/// author is named only while the newest version row is the article's own last write; after any other edit the
/// member is absent rather than naming someone who made an earlier one.
/// </remarks>
internal static class ArticleUpdatedBy
{
    /// <summary>
    /// Who made the article's last edit, when this node knows it; null otherwise. An article mirrored from another
    /// node keeps no versions here: for it, the author its owner node reported with the latest change, which may be
    /// unknown too. For an article of this node it is the author on the newest saved version, but only while that
    /// version was saved by the last edit, which only an edit of the body made here does. An article not yet
    /// edited here, or one last edited in a way that saves no version, has nobody to name.
    /// </summary>
    public static async Task<string?> OfAsync(Article article, IArticleVersionRepository versionRepo)
    {
        if (article.RemoteSubscriptionId != null)
            return article.RemoteUpdatedBy;

        return Of(article, (await versionRepo.GetNewestOwnAsync([article.Id])).GetValueOrDefault(article.Id));
    }

    /// <summary>The same for a caller that has already read the newest rows of many articles at once
    /// (<see cref="IArticleVersionRepository.GetNewestOwnAsync"/>).</summary>
    public static string? Of(Article article, ArticleVersion? newestOwn)
    {
        if (article.RemoteSubscriptionId != null)
            return article.RemoteUpdatedBy;

        // One write stamps the version and the article from one clock reading (ArticleService.UpdateCoreAsync); a later
        // edit that saves no version moves only the article. A row the sync applier wrote holds a text somebody else's
        // edit replaced, not this node's last edit, so it is not among these.
        return newestOwn != null && IsSameInstant(newestOwn.CreatedAt, article.UpdatedAt) ? newestOwn.UpdatedBy : null;
    }

    /// <summary>
    /// Whether two timestamps read back from the database denote the same instant. They are stored as text and
    /// come back through two parsers, so one text yields different <see cref="DateTime.Kind"/> values: the article's
    /// row is marked UTC by the app's reader, which takes an unmarked text for UTC, while the version row is left
    /// Unspecified when its text is unmarked and converted to this machine's time when its text carries Z or an
    /// offset. Comparing ticks alone would then differ by the local offset, so both are taken to the instant they
    /// denote.
    /// </summary>
    private static bool IsSameInstant(DateTime first, DateTime second) => AsUtc(first) == AsUtc(second);

    // Unspecified is an unmarked text, and every value this app writes is UTC (see DapperConfig). Local is a marked
    // text that the parser already converted to this machine's time, so it converts back.
    private static DateTime AsUtc(DateTime value) => value.Kind == DateTimeKind.Local
        ? value.ToUniversalTime()
        : DateTime.SpecifyKind(value, DateTimeKind.Utc);

    /// <summary>
    /// The answer as JSON text with <c>updatedBy</c> as its last member, and with no such member at all when it is
    /// unknown. The shapes that withhold the body keep <c>content</c> as an explicit null, so the serializer options
    /// cannot drop null members for them; adding the one optional member to the serialized node leaves every other
    /// member exactly as a direct serialization writes it.
    /// </summary>
    public static string AppendTo(object answer, string? updatedBy, JsonSerializerOptions options)
    {
        var node = JsonSerializer.SerializeToNode(answer, options)!;
        if (updatedBy != null)
            node["updatedBy"] = updatedBy;
        return node.ToJsonString(options);
    }
}
