using BeeMemoryBank.Search;

namespace BeeMemoryBank.Storage.Sqlite;

/// <summary>
/// Turns a raw user search string into an FTS5 <c>MATCH</c> expression using
/// <see cref="TokenizeForFts"/> and <see cref="DefaultStemmer"/> (matching the index pipeline while
/// preserving Cyrillic short-i), emitting a quoted prefix token when the stem is at least
/// <see cref="MinPrefixStemLength"/> characters long and a bounded <c>OR</c> list of inflectional
/// forms otherwise.
/// </summary>
/// <remarks>
/// <para>
/// <b>Why short stems expand to explicit inflectional forms instead of prefix wildcards.</b> The
/// FTS5 index stores raw word forms found in title/tree_path/name/path/tag columns. Prefix queries
/// on stems shorter than <see cref="MinPrefixStemLength"/> over-match unrelated words and folder
/// names (<c>"string"</c> → <c>"str"*</c> hitting <c>"Street"</c>/<c>"Strategy"</c>,
/// <c>"forest"</c> → <c>"for"*</c> hitting <c>"/Forms"</c>). At the same time, falling back to a
/// single exact token would break inflection recall for short words (<c>note</c>↔<c>notes</c>,
/// <c>server</c>↔<c>servers</c>, and short Russian nouns such as <c>\u0434\u043e\u043c</c>↔
/// <c>\u0434\u043e\u043c\u0430</c> and <c>\u0444\u0430\u0439\u043b</c>↔<c>\u0444\u0430\u0439\u043b\u044b</c>).
/// Short stems therefore expand to an <c>OR</c> group built directly from the language stemmer's
/// own inflectional rule table (derivational/false-friend suffixes such as <c>-ness</c>,
/// <c>-ment</c>, <c>-ing</c>, <c>-ion</c>, <c>-est</c>, <c>-er</c>, <c>-ly</c> are excluded by
/// <see cref="EnglishStemmer"/>), keeping only forms whose full <c>Stem(form)</c> matches the
/// query token's stem — with no trailing wildcard.
/// </para>
/// <para>
/// <b>Multi-term semantics: AND.</b> Terms without parenthesized <c>OR</c> groups are joined with
/// a single space (FTS5 implicit AND); when any term is an <c>OR</c> group, explicit
/// <c>" AND "</c> is emitted because SQLite FTS5 rejects space-AND next to a group. Repeated
/// normalized tokens are deduplicated, and the expression is capped at
/// <see cref="MaxDistinctTerms"/> distinct terms. When a column filter is supplied it is applied
/// to every term or group (<c>column : ("a" OR "b")</c>). Exact-match ranking expressions built by
/// <see cref="BuildExactExpression"/> keep only the normalized query tokens so exact hits always
/// rank ahead of expanded/prefix hits.
/// </para>
/// <para>
/// <b>Escaping.</b> Each term is emitted as an FTS5 string literal: wrapped in double quotes with
/// any internal double-quote doubled, per the FTS5 dialect. A trailing <c>*</c> (when present)
/// sits outside the quotes and turns the literal into a prefix token.
/// </para>
/// <para>
/// <b>Empty input.</b> Returns <c>null</c>; callers short-circuit to an empty result set rather
/// than sending <c>MATCH ''</c> to SQLite.
/// </para>
/// </remarks>
internal static class FtsQueryBuilder
{
    /// <summary>Minimum stem length required before emitting a trailing prefix wildcard (<c>*</c>).</summary>
    internal const int MinPrefixStemLength = 5;

    /// <summary>Upper bound on distinct terms emitted in a single FTS5 MATCH expression.</summary>
    internal const int MaxDistinctTerms = 32;

    private static readonly DefaultStemmer Stemmer = new();

    /// <summary>
    /// Builds the FTS5 <c>MATCH</c> expression for <paramref name="query"/>, or <c>null</c> when
    /// the query yields no usable terms (null/empty/whitespace/punctuation-only). When
    /// <paramref name="column"/> is specified, every term or <c>OR</c> group is restricted to that
    /// FTS5 column.
    /// </summary>
    public static string? BuildMatchExpression(string? query, string? column = null) =>
        Build(query, column, allowPrefix: true);

    /// <summary>
    /// Builds an exact-token FTS5 <c>MATCH</c> expression (never emitting prefix wildcards or
    /// inflectional expansions) for ranking exact matches ahead of stemmed/prefix matches.
    /// </summary>
    public static string? BuildExactExpression(string? query, string? column = null) =>
        Build(query, column, allowPrefix: false);

    private static string? Build(string? query, string? column, bool allowPrefix)
    {
        var terms = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        bool hasGroup = false;
        foreach (var token in TokenizeForFts(query))
        {
            if (!seen.Add(token))
            {
                continue;
            }
            var stem = Stemmer.Stem(token);
            if (string.IsNullOrEmpty(stem))
            {
                continue;
            }

            string term;
            if (!allowPrefix)
            {
                term = Quote(token);
            }
            else if (stem.Length >= MinPrefixStemLength)
            {
                term = Quote(stem) + "*";
            }
            else
            {
                var forms = Stemmer.ExpandInflections(token);
                if (forms.Count == 1)
                {
                    term = Quote(forms[0]);
                }
                else
                {
                    term = "(" + string.Join(" OR ", forms.Select(Quote)) + ")";
                    hasGroup = true;
                }
            }

            if (column is not null)
            {
                term = column + " : " + term;
            }
            terms.Add(term);
            if (terms.Count >= MaxDistinctTerms)
            {
                break;
            }
        }

        if (terms.Count == 0)
        {
            return null;
        }

        // SQLite FTS5 rejects implicit space-AND after a parenthesized OR group; emit explicit AND
        // whenever any term is a group, and keep space-AND otherwise.
        return string.Join(hasGroup ? " AND " : " ", terms);
    }

    // Matches DefaultTokenizer's word splitting and TextNormalization, except Cyrillic '\u0439' is
    // preserved because SQLite FTS5 unicode61 keeps it intact instead of folding it to '\u0438'
    // (NFD decomposes '\u0439' to '\u0438' + U+0306).
    private static IEnumerable<string> TokenizeForFts(string? text)
    {
        if (string.IsNullOrEmpty(text))
        {
            yield break;
        }

        var sb = new System.Text.StringBuilder();
        foreach (char c in text)
        {
            if (char.IsLetterOrDigit(c))
            {
                sb.Append(c is '\u0439' or '\u0419' ? '\u0439' : c);
            }
            else if (sb.Length > 0)
            {
                yield return NormalizePreservingShortI(sb.ToString());
                sb.Clear();
            }
        }

        if (sb.Length > 0)
        {
            yield return NormalizePreservingShortI(sb.ToString());
        }
    }

    private static string NormalizePreservingShortI(string raw)
    {
        // Fast path: no Cyrillic short-i in the token.
        if (raw.IndexOf('\u0439') < 0)
        {
            return TextNormalization.Normalize(raw);
        }

        var sb = new System.Text.StringBuilder(raw.Length);
        int start = 0;
        while (start < raw.Length)
        {
            int idx = raw.IndexOf('\u0439', start);
            if (idx < 0)
            {
                sb.Append(TextNormalization.Normalize(raw[start..]));
                break;
            }
            if (idx > start)
            {
                sb.Append(TextNormalization.Normalize(raw[start..idx]));
            }
            sb.Append('\u0439');
            start = idx + 1;
        }
        return sb.ToString();
    }

    // FTS5 string literal: enclose in double quotes, double any internal double-quote.
    private static string Quote(string value) => "\"" + value.Replace("\"", "\"\"") + "\"";
}
