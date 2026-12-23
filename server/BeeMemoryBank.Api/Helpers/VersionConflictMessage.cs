using BeeMemoryBank.Core.Exceptions;

namespace BeeMemoryBank.Api.Helpers;

/// <summary>
/// What an agent is told when a write named an old <c>expectedVersion</c>, on both tool surfaces (MCP and the built-in
/// chat): what happened, and what to do so that the other writer's change is not lost.
/// </summary>
internal static class VersionConflictMessage
{
    public const string ParameterDescription =
        "Optional. The 'version' of the article you read before this change (bee_get_article or bee_list_articles). " +
        "If the article was changed since, nothing is written and the answer says so.";

    public const string NotAVersion =
        "expectedVersion is not an article version. Pass the 'version' value of the article exactly as it was given.";

    public static string For(Guid id, VersionConflictException conflict) =>
        $"article {id} was changed after you read it, so nothing was written. Its version is now \"{conflict.CurrentVersion}\". " +
        "Read it again with bee_get_article, make your change to the current text, and call again with that version as expectedVersion.";
}
