using BeeMemoryBank.Storage.Sqlite;

namespace BeeMemoryBank.Storage.Tests;

/// <summary>
/// Pure unit tests for <see cref="FtsQueryBuilder"/>: the tokenize → stem → quote → join pipeline
/// that turns a raw user query into an FTS5 <c>MATCH</c> expression. No database involved.
/// </summary>
public class FtsQueryBuilderTests
{
    [Fact]
    public void Null_Or_Empty_Query_Returns_Null()
    {
        FtsQueryBuilder.BuildMatchExpression(null).Should().BeNull();
        FtsQueryBuilder.BuildMatchExpression("").Should().BeNull();
        FtsQueryBuilder.BuildMatchExpression("   ").Should().BeNull();
        FtsQueryBuilder.BuildMatchExpression("!!! ???").Should().BeNull(
            "punctuation-only input has no word tokens and must not produce a MATCH expr");
    }

    [Fact]
    public void Single_Ru_Inflected_Form_Stems_And_Becomes_Prefix_Token()
    {
        // "сервера" stems to "сервер"; the prefix invariant makes "сервер"* match all forms.
        FtsQueryBuilder.BuildMatchExpression("сервера").Should().Be("\"сервер\"*");
    }

    [Fact]
    public void Multiple_Terms_Are_Space_Joined_Implicit_And()
    {
        var expr = FtsQueryBuilder.BuildMatchExpression("postgres runbook");
        // Both stems are >= 5 chars, so both are emitted as quoted prefix literals joined by a
        // single space (FTS5 implicit AND — not OR, not comma).
        expr.Should().NotBeNull();
        var pieces = expr!.Split(' ');
        pieces.Should().HaveCount(2, "two query words yield two terms joined by a single space");
        pieces.Should().AllSatisfy(p =>
        {
            p.Should().StartWith("\"");
            p.Should().EndWith("\"*");
        });
    }

    [Fact]
    public void Long_Stems_Without_Groups_Use_Implicit_Space_And()
    {
        // Terms without parenthesized OR groups use FTS5 implicit space-AND; query tokens are always
        // quoted literals and never emitted as bareword operators.
        var expr = FtsQueryBuilder.BuildMatchExpression("alpha gamma");
        expr.Should().NotContain("AND", "terms without OR groups use implicit space-AND");
        expr.Should().NotContain(" OR ");
        expr.Should().NotContain(" NOT ");
    }

    [Fact]
    public void Punctuation_Acts_As_Token_Boundary_Not_Syntax()
    {
        // Quotes / colons / parens in the raw query are punctuation boundaries for the tokenizer,
        // never FTS5 syntax. Short terms (< 5 chars) are emitted as exact quoted literals.
        FtsQueryBuilder.BuildMatchExpression("a \"b\" c").Should().Be("\"a\" \"b\" \"c\"");
        FtsQueryBuilder.BuildMatchExpression("x:y").Should().Be("\"x\" \"y\"");
    }

    [Fact]
    public void Case_And_Diacritics_Are_Normalized_Away()
    {
        // "Cafe" with acute accent -> NFKC + lowercase + diacritic-strip -> "cafe" (short stem expands
        // to exact inflectional forms, never a prefix wildcard).
        var expr = FtsQueryBuilder.BuildMatchExpression("Caf\u00e9");
        expr.Should().NotBeNull();
        expr.Should().Contain("\"cafe\"").And.NotContain("*");
    }

    [Fact]
    public void Short_Stem_Expands_Inflections_Without_Wildcard_Or_Short_Derivational_Roots()
    {
        var stringExpr = FtsQueryBuilder.BuildMatchExpression("string");
        stringExpr.Should().NotBeNull();
        stringExpr.Should().Contain("\"string\"").And.NotContain("\"str\"").And.NotContain("*");

        var forestExpr = FtsQueryBuilder.BuildMatchExpression("forest");
        forestExpr.Should().NotBeNull();
        forestExpr.Should().Contain("\"forest\"").And.NotContain("\"for\"").And.NotContain("*");

        var commentExpr = FtsQueryBuilder.BuildMatchExpression("comment");
        commentExpr.Should().NotBeNull();
        commentExpr.Should().Contain("\"comment\"").And.NotContain("\"com\"").And.NotContain("*");

        var interestExpr = FtsQueryBuilder.BuildMatchExpression("interest");
        interestExpr.Should().NotBeNull();
        interestExpr.Should().Contain("\"interest\"").And.NotContain("\"int\"").And.NotContain("*");

        var visionExpr = FtsQueryBuilder.BuildMatchExpression("vision");
        visionExpr.Should().NotBeNull();
        visionExpr.Should().Contain("\"vision\"").And.NotContain("\"vis\"").And.NotContain("*");

        var noteExpr = FtsQueryBuilder.BuildMatchExpression("note");
        noteExpr.Should().NotBeNull();
        noteExpr.Should().Contain("\"note\"").And.Contain("\"notes\"").And.NotContain("*");

        var serverExpr = FtsQueryBuilder.BuildMatchExpression("server");
        serverExpr.Should().NotBeNull();
        serverExpr.Should().Contain("\"server\"").And.Contain("\"servers\"").And.NotContain("\"serv\"").And.NotContain("*");

        var ruHouseExpr = FtsQueryBuilder.BuildMatchExpression("\u0434\u043e\u043c");
        ruHouseExpr.Should().NotBeNull();
        ruHouseExpr.Should().Contain("\"\u0434\u043e\u043c\"").And.Contain("\"\u0434\u043e\u043c\u0430\"").And.NotContain("*");

        // Stems of length >= 5 keep prefix matching.
        FtsQueryBuilder.BuildMatchExpression("creating").Should().Be("\"creat\"*");
        FtsQueryBuilder.BuildMatchExpression("\u0441\u0435\u0440\u0432\u0435\u0440\u0430").Should().Be("\"\u0441\u0435\u0440\u0432\u0435\u0440\"*");
        FtsQueryBuilder.BuildMatchExpression("runbook").Should().Be("\"runbook\"*");
    }

    [Fact]
    public void Column_Filter_Applies_To_Every_Term()
    {
        FtsQueryBuilder.BuildMatchExpression("creating runbook", "title")
            .Should().Be("title : \"creat\"* title : \"runbook\"*");
        FtsQueryBuilder.BuildExactExpression("creating docs", "title")
            .Should().Be("title : \"creating\" title : \"docs\"");

        var shortWithCol = FtsQueryBuilder.BuildMatchExpression("note \u0434\u043e\u043c", "title");
        shortWithCol.Should().StartWith("title : (").And.Contain(" title : (");
    }

    [Fact]
    public void Each_Emitted_Token_Is_A_Quoted_Literal_Or_Prefix_Literal()
    {
        var expr = FtsQueryBuilder.BuildMatchExpression("one two three four postgres");
        expr.Should().NotBeNull();
        foreach (var piece in expr!.Split(' ', StringSplitOptions.RemoveEmptyEntries))
        {
            if (piece is "OR" or "AND") continue;
            var trimmed = piece.TrimStart('(').TrimEnd(')');
            trimmed.Should().StartWith("\"",
                "every term must be an FTS5 string literal, not a bareword that could be parsed as AND/OR/NOT");
            (trimmed.EndsWith('"') || trimmed.EndsWith("\"*")).Should().BeTrue();
        }
    }

    [Fact]
    public void Duplicate_Short_Tokens_Are_Deduplicated_And_Distinct_Terms_Are_Bounded()
    {
        var repeated = string.Join(' ', Enumerable.Repeat("\u0434\u043e\u043c", 250));
        var expr = FtsQueryBuilder.BuildMatchExpression(repeated);

        expr.Should().NotBeNull();
        expr!.Split(" AND ", StringSplitOptions.None).Should().HaveCount(1,
            "repeating the same short word must emit one OR group instead of repeating the expansion");
        expr.Length.Should().BeLessThan(1000);

        var many = string.Join(' ', Enumerable.Range(0, 60).Select(i => $"term{i}"));
        var bounded = FtsQueryBuilder.BuildMatchExpression(many)!;
        bounded.Split(' ', StringSplitOptions.RemoveEmptyEntries).Count(p => p is not ("AND" or "OR"))
            .Should().BeLessThanOrEqualTo(32);
    }
}
