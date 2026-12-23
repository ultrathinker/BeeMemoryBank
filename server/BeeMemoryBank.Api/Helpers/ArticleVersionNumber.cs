using BeeMemoryBank.Core.Models;

namespace BeeMemoryBank.Api.Helpers;

/// <summary>
/// The <c>version</c> member of the <c>bee_get_article</c> and <c>bee_list_articles</c> answers on both tool
/// surfaces, <see cref="McpTools.BeeReadTools"/> over MCP and <see cref="Services.ChatToolDispatcher"/> in the
/// built-in chat: the article's version, to compare with an earlier one and to name in <c>expectedVersion</c> of a write.
/// </summary>
/// <remarks>
/// The <see cref="ArticleVersionToken"/>, the same text the web API sends in its ETag. A mirror of another node's
/// article moves it too: <c>RemoteEventApplier</c> ticks the local version with every change it applies.
/// </remarks>
internal static class ArticleVersionNumber
{
    /// <summary>The article's version as the tools report it.</summary>
    public static string Of(Article article) => ArticleVersionToken.Of(article);
}
