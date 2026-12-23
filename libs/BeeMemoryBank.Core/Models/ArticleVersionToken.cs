using System.Globalization;

namespace BeeMemoryBank.Core.Models;

/// <summary>
/// The version of an article as callers see it: the ETag of the web API, the <c>version</c> member of the MCP and chat
/// tools, and what a write names as "the text I changed". It is the whole <see cref="RowVersion"/> (Lamport number and
/// author node), because two nodes that each write once produce the same number.
///
/// <para>Callers treat the text as opaque. The older form, the number alone (<c>v12</c>), is still understood and compares
/// the number only.</para>
/// </summary>
public static class ArticleVersionToken
{
    public static string Of(Article article) => Format(RowVersion.Of(article.LamportTs, article.SourceNodeId));

    public static string Format(RowVersion version) =>
        $"v{version.LamportTs.ToString(CultureInfo.InvariantCulture)}.{version.SourceNodeId:N}";

    /// <summary>Reads a token; <paramref name="node"/> is null for the older form that names the number only.</summary>
    public static bool TryParse(string? text, out long lamportTs, out Guid? node)
    {
        lamportTs = 0;
        node = null;
        var value = text?.Trim().Trim('"');
        if (string.IsNullOrEmpty(value)) return false;
        if (value[0] is 'v' or 'V') value = value[1..];

        var dot = value.IndexOf('.');
        if (dot >= 0)
        {
            if (!Guid.TryParseExact(value[(dot + 1)..], "N", out var parsed)) return false;
            node = parsed;
            value = value[..dot];
        }

        return long.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out lamportTs);
    }

    /// <summary>Whether the token names the version <paramref name="article"/> is at now.</summary>
    /// <exception cref="ArgumentException">The text is not a version.</exception>
    public static bool Matches(string token, Article article)
    {
        if (!TryParse(token, out var lamportTs, out var node))
            throw new ArgumentException("That is not an article version. Pass the 'version' value of the article exactly as it was given.");
        return lamportTs == article.LamportTs && (node == null || node == (article.SourceNodeId ?? Guid.Empty));
    }
}
