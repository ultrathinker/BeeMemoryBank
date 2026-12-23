using System.Text.RegularExpressions;

namespace BeeMemoryBank.Integration.Tests;

/// <summary>
/// The pages are server-rendered, so the layout cannot be measured here, but the markup and the rules that keep a
/// merged page from scrolling sideways on a phone can be pinned: no fixed grid of columns, the classes that let a table lose columns, the cell that keeps its icons in one row.
/// </summary>
public sealed class AdminLayoutMarkupTests
{
    private static readonly string Web = Path.Combine(DiSnapshot.RepoRoot(), "server", "BeeMemoryBank.Web");
    private static readonly string AdminDir = Path.Combine(Web, "Pages", "Admin");

    /// <summary>The pages the merge of 2.7.2 touched.</summary>
    private static readonly string[] MergedPages = ["BlindNodes", "_ConnectDeviceDialog", "HardDelete", "StorageProtection", "OsAutoUnlock", "Devices", "Device", "NetworkSettings"];

    private static string Page(string name) => File.ReadAllText(Path.Combine(AdminDir, name + ".cshtml"));

    private static string Css() => File.ReadAllText(Path.Combine(Web, "wwwroot", "css", "site.css"));

    /// <summary>One rule of the stylesheet: from its selector to its closing brace (a nested block, an at-rule, counts to its own end).</summary>
    private static string RuleOf(string css, string selector)
    {
        var at = css.IndexOf(selector, StringComparison.Ordinal);
        at.Should().BeGreaterThanOrEqualTo(0, $"site.css has a rule for {selector}");
        var open = css.IndexOf('{', at);
        var depth = 0;
        for (var i = open; i < css.Length; i++)
        {
            if (css[i] == '{') depth++;
            else if (css[i] == '}' && --depth == 0) return css[at..(i + 1)];
        }
        throw new InvalidOperationException("unbalanced braces after " + selector);
    }

    [Fact]
    public void NoMergedPage_LaysItsFieldsInAFixedGrid_ThatCannotCollapseOnAPhone()
    {
        // grid-template-columns: 1fr 1fr / 2fr 1fr / repeat(2, 1fr) never collapse; repeat(auto-fit, minmax(...)) does.
        var fixedGrid = new Regex(@"grid-template-columns:\s*(?!repeat\(\s*auto-(?:fit|fill))", RegexOptions.IgnoreCase);
        foreach (var name in MergedPages)
            fixedGrid.IsMatch(Page(name)).Should().BeFalse($"{name} has a fixed column grid in its markup: use the class admin-fields, which wraps");
    }

    [Fact]
    public void TheChannelsTableOfADevice_StacksByTheWidthOfItsBox_AndKeepsItsRemoveButtonInTheLastCell()
    {
        var page = Page("Device");
        page.Should().Contain("<table class=\"version-table admin-stack\" id=\"channels-table\">");
        // the box of the table is the container the stacked layout reads its width from
        page.Should().Contain("<div class=\"device-table-wrap\">");
        // every cell that is not the address says what it is when the header is gone (data-label, drawn by the stacked layout)
        foreach (var label in new[] { "Source", "Scope", "Last worked", "Notes" })
            page.Should().Contain($"data-label=\"{label}\"");
        page.Should().Contain("<td class=\"col-name\"><code>@c.Address</code></td>").And.Contain("<td class=\"col-actions\">");
        page.Should().NotContain("col-label", "the label is the data-label of the cell, not a span of its own");

        var css = Css();
        css.Should().Contain(".admin-scope .device-table-wrap { container: admin-table / inline-size;");
        css.Should().Contain(".admin-scope td.col-name { min-width: 9em; overflow-wrap: anywhere; }");
        RuleOf(css, ".admin-scope td.col-actions, .admin-scope th.col-actions {").Should().Contain("white-space: nowrap");
        var stacked = RuleOf(css, "@container admin-table (max-width: 860px)");
        stacked.Should().Contain("table.admin-stack thead { display: none; }").And.Contain("td[data-label]::before { content: attr(data-label);");
        // the list of devices has no table to lose columns from: a row wraps
        Page("Devices").Should().NotContain("<table");
        RuleOf(css, ".admin-scope .device-head {").Should().Contain("flex-wrap: wrap");
    }

    /// <summary>The cells of a stacked table that say what they are: data-label="..." on a td (the header row is hidden below 860px).</summary>
    private static void HasLabels(string page, params string[] labels)
    {
        foreach (var label in labels) page.Should().Contain($"data-label=\"{label}\"", $"the cell '{label}' must say what it is when the header row is gone");
    }

    [Fact]
    public void TheAgentsTable_FollowsItsCard_LikeTheOtherTables_AndNeverHidesItsDeleteButton()
    {
        var page = Page("Agents");
        page.Should().Contain("<table class=\"version-table admin-stack\">");
        page.Should().Contain("<th class=\"col-name\">Name</th>").And.Contain("<td class=\"col-name\">");
        // the key prefix and the date created go first (header and cell each), and are in the title of the name
        Regex.Matches(page, "class=\"hide-lt-1060").Should().HaveCount(4);
        page.Should().Contain("<th class=\"hide-lt-1060\">API Key</th>").And.Contain("<th class=\"hide-lt-1060\">Created</th>").And.Contain("<strong title=\"API key @agent.KeyPrefix, created");
        HasLabels(page, "Description", "Owner", "Auto-unlock", "Last access", "Requests");
        // the button of a row is in the one flex row of the Actions cell, which carries no hiding class
        Regex.Match(page, "<td class=\"col-actions\">.*?</td>", RegexOptions.Singleline).Value.Should().Contain("<div class=\"row-actions\">").And.Contain("label=\"Delete\"");
        page.Should().Contain("<th class=\"col-actions\">Actions</th>");
        Css().Should().Contain(".admin-scope td.col-api, .admin-scope td.col-contact, .admin-scope td.col-desc, .admin-scope td.col-owner { overflow-wrap: anywhere; }");
    }

    [Fact]
    public void TheKeysAndModelsTablesOfEachProvider_StackBelowASmallCard_AndTheirRowsAndEmptyStatesCarryTheLabels()
    {
        // Since the model providers, each provider is a card of its own with its keys table and its models table, drawn by
        // ai-providers.js (the page itself has no table any more); the rules for the two tables are the same as before.
        Page("AiChat").Should().NotContain("<table").And.Contain("id=\"providers-list\"");
        var script = File.ReadAllText(Path.Combine(Web, "wwwroot", "js", "pages", "ai-providers.js"));
        Regex.Matches(script, "<table class=\"version-table admin-stack-sm\">").Should().HaveCount(2, "the keys and the models");
        script.Should().NotContain("<table class=\"version-table\">");
        // the tables are direct children of the provider's card (`.card:has(> table)` is the size container): no element is opened
        // between the card's own div and the tables that is not closed before them
        var card = Regex.Match(script, @"'<div class=""card provider-card"".*?'</div>';", RegexOptions.Singleline).Value;
        card.Should().NotBeEmpty();
        var beforeFirstTable = card[..card.IndexOf("<table", StringComparison.Ordinal)];
        Regex.Matches(beforeFirstTable, "<div").Count.Should().Be(Regex.Matches(beforeFirstTable, "</div>").Count + 1, "only the card's own div is open where a table starts");
        // the sentences in place of the rows are cells of their own class (the padding and the centring are in the stylesheet, so a stacked table can undo them)
        Regex.Matches(script, @"<td colspan=""\d"" class=""col-empty text-muted text-sm"">").Should().HaveCount(2);
        script.Should().Contain("<th class=\"col-center\">Text</th>").And.Contain("<th class=\"col-actions\">Actions</th>");
        foreach (var label in new[] { "Prefix", "Priority", "Enabled", "Status", "Last used", "Model ID", "Text", "Vision", "Image gen" })
            script.Should().Contain($"data-label=\"{label}\"");
        script.Should().Contain("class=\"col-actions\"><div class=\"row-actions\">");
        script.Should().NotContain("style=\"text-align:right;\"").And.NotContain("style=\"text-align:center;padding:16px;\"");

        var css = Css();
        css.Should().Contain("@container admin-table (max-width: 560px) {").And.Contain(".admin-scope table.admin-stack-sm td[data-label]::before { content: attr(data-label);");
        css.Should().Contain(".admin-scope td.col-empty { text-align: center; padding: 16px; }").And.Contain(".admin-scope table.admin-stack-sm td.col-empty { padding: 12px 0; }");
        css.Should().Contain(".admin-scope th.col-center, .admin-scope td.col-center { text-align: center; }").And.Contain(".admin-scope table.admin-stack-sm td.col-center { text-align: left; }");
    }

    [Fact]
    public void AiProvidersScript_GuardsSetCustomValidityUntilShadowInputIsReady()
    {
        var script = File.ReadAllText(Path.Combine(Web, "wwwroot", "js", "pages", "ai-providers.js"));
        script.Should().Contain("el.shadowRoot.querySelector('input')");
        script.Should().Contain("modelIdInput.updateComplete");
    }

    [Fact]
    public void TheSearchLatencyTable_StacksBelowASmallCard_AndKeepsWhatTheResultCountsGroupSaid()
    {
        var page = Page("SearchDiagnostics");
        page.Should().Contain("<table class=\"version-table admin-stack-sm\">").And.NotContain("<table class=\"version-table\">");
        // the group header and its four columns are still there above 560px, and not inline-styled: the stacked layout hides the header rows whole
        page.Should().Contain("<th colspan=\"4\" class=\"col-center\">Result counts</th>");
        Regex.Matches(page, @"<th class=""col-center"">(0|1–10|11–100|100\+)</th>").Should().HaveCount(4);
        page.Should().NotContain("style=\"text-align:center;\">0").And.NotContain("style=\"text-align:center;\">@BucketVal");
        // a stacked row: the name, then each number with its label, the four counts naming themselves ("0 results" ...) because the group header is gone
        page.Should().Contain("<td class=\"col-name\"><strong>@label</strong></td>");
        HasLabels(page, "Requests", "p50 (ms)", "p95 (ms)", "0 results", "1–10 results", "11–100 results", "100+ results");
        // the table is drawn only once a search was made in the life of the process: before that there is a sentence (which wraps), not a table
        page.Should().Contain("No searches recorded yet in this process's lifetime.");
    }

    [Theory]
    [InlineData("Agents", 1)]
    [InlineData("SearchDiagnostics", 1)]
    public void EveryStackedTable_IsTheDirectChildOfItsCard_SoTheCardIsTheSizeContainer(string name, int tables)
    {
        // `.card:has(> table)` is the container (site.css); a wrapper div between the card and the table would turn it off, and the table would answer to the window, not to its card
        var stacked = Regex.Matches(Page(name), @"<div class=""card""[^>]*>\s*(@\*.*?\*@\s*)?<table class=""version-table admin-stack(-sm)?""", RegexOptions.Singleline);
        stacked.Should().HaveCount(tables);
    }

    [Fact]
    public void TheHardDeleteAuditLog_FitsTheDialogOnAPhone_WithoutChangingWhatItShows()
    {
        var page = Page("HardDelete");
        page.Should().Contain("<table class=\"bmb-table audit-table\"");
        // the same four headers, in the same words
        foreach (var header in new[] { "col-date\">Date<", "col-entity\">Entity<", "col-counts\">Counts (A/F/M)<", "col-actor\">Actor / Node<" }) page.Should().Contain(header);
        var script = File.ReadAllText(Path.Combine(Web, "wwwroot", "js", "pages", "hard-delete.js"));
        script.Should().Contain("<td class=\"col-entity\" style=\"max-width:300px;overflow:hidden;text-overflow:ellipsis;white-space:nowrap;\" title=", "the desktop keeps the one-line entity");

        var css = Css();
        var phone = css.LastIndexOf("@media (max-width: 719px) {", css.IndexOf(".admin-scope #dlg-audit .audit-table { table-layout: fixed; }", StringComparison.Ordinal), StringComparison.Ordinal);
        phone.Should().BeGreaterThan(0, "the audit table has a block of its own for a phone");
        var rule = RuleOf(css[phone..], "@media (max-width: 719px) {");
        rule.Should().Contain("overflow-wrap: anywhere").And.Contain("padding: 6px 4px").And.Contain("letter-spacing: 0");
        rule.Should().Contain("td.col-entity { max-width: none !important; white-space: normal !important;", "the inline one-line style of the entity cell is undone on a phone");
        Regex.Matches(rule, @"\.col-(date|entity|counts|actor) \{ width: (\d+)%; \}").Select(m => int.Parse(m.Groups[2].Value)).Sum().Should().Be(100, "the four columns share the dialog");
    }

    [Fact]
    public void TheHardDeleteList_LosesItsSecondaryColumns_OnANarrowCard_AndNeverItsButtons()
    {
        var page = Page("HardDelete");
        page.Should().NotContain("<style>", "the rules are in site.css, where a container query can answer to the width of the card");
        page.Should().Contain("<th class=\"sortable col-created hide-lt-620\"").And.Contain("<th class=\"sortable col-size hide-lt-620\"");
        page.Should().NotContain("<th class=\"sortable col-status\" data-sort=\"status\" style=\"width", "the widths are in the stylesheet, so that a narrow card can drop them");
        page.Should().Contain("<th class=\"col-actions\">Actions</th>");
        page.Should().MatchRegex(@"<div class=""card"" id=""table-container"">\s*<table", "the table is the direct child of its card: the card is the size container");

        var script = File.ReadAllText(Path.Combine(Web, "wwwroot", "js", "pages", "hard-delete.js"));
        Regex.Matches(script, "<td class=\"hide-lt-620\"").Should().HaveCount(2, "the cells of Created and Size follow their headers");
        script.Should().Contain("btn-delete-row", "the trash button is a cell of the row that is never hidden");

        var css = Css();
        RuleOf(css, "@container admin-table (max-width: 620px) {").Should().Contain(".hide-lt-620").And.Contain("display: none !important");
        css.Should().Contain(".admin-scope .bmb-table th, .admin-scope .bmb-table td { padding: 8px 6px; }");
        css.Should().Contain(".admin-scope .item-path { font-size: 11px;").And.Contain("overflow-wrap: anywhere");
    }

    [Fact]
    public void TheConnectDialog_GivesItsNotesParagraphSpacing_ItsStopButtonAMargin_AndItsJoinCodeABreak()
    {
        var page = Page("_ConnectDeviceDialog");
        page.Should().Contain("<div class=\"admin-notes text-muted text-sm\"");
        page.Should().Contain("asp-page-handler=\"Disable\" style=\"margin-top:12px;\"", "the Stop listening button does not touch the text above it");
        Regex.Match(page, "<code style=\"[^\"]*\">@ep.Code</code>").Value.Should().Contain("overflow-wrap:anywhere").And.NotContain("word-break");
        Css().Should().Contain(".admin-scope .admin-notes p, .admin-scope .admin-note { margin: 0 0 10px; }");
    }

    [Fact]
    public void TheInvitationForm_UsesTheWrappingFields_AndTheRuleWraps()
    {
        var page = Page("BlindNodes");
        Regex.Matches(page, "class=\"admin-fields\"").Should().HaveCount(2, "both rows of the invitation form");
        page.Should().Contain("admin-field-wide");

        var rule = RuleOf(Css(), ".admin-scope .admin-fields {");
        rule.Should().Contain("display: flex").And.Contain("flex-wrap: wrap");
        Css().Should().Contain(".admin-scope .admin-fields > * { flex: 1 1 14rem; min-width: 0; }");
    }

    [Fact]
    public void ANativeSelectOrTextarea_OfTheAdminArea_ReadsTheTokensOfTheShoelaceInput()
    {
        // 2.7.4: a select and a textarea looked unlike the inputs around them. They take height, border, radius, colours and the focus ring from the tokens sl-input reads.
        var rule = RuleOf(Css(), ".admin-scope select, .admin-scope textarea {");
        rule.Should().Contain("var(--sl-input-border-color)").And.Contain("var(--sl-input-border-radius-medium)").And.Contain("var(--sl-input-background-color)").And.Contain("width: 100%");
        Css().Should().Contain(".admin-scope select { height: var(--sl-input-height-medium);");
        RuleOf(Css(), ".admin-scope select:focus, .admin-scope textarea:focus {").Should().Contain("var(--sl-input-border-color-focus)").And.Contain("var(--sl-input-focus-ring-color)");
        // no field carries a padding of its own that the stylesheet would lose to
        Page("BlindNodes").Should().NotContain("<select id=\"invite-lifetime\" name=\"lifetime\" style=");
    }

    [Fact]
    public void TheHardDeletePage_HasOneRightEdge_ForItsFilterItsTableAndItsButtons()
    {
        // The filter card was capped at the reading width, the table card was not, and the audit button sat at the edge of the page: three edges.
        Css().Should().Contain(".admin-scope[data-admin-page=\"/Admin/HardDelete\"] .admin-body .card { max-width: none; }");
        var page = Page("HardDelete");
        page.Should().Contain("id=\"hard-delete-filter\"").And.Contain("id=\"table-container\"").And.Contain("id=\"btn-open-audit\"");
        page.Should().NotContain("max-width", "no block of the page sets a width of its own");
    }

    [Fact]
    public void TheBlindNodesPage_IsAShortIntro_AndTheLongExplanationsAreFoldedUnderDetails_WithoutScript()
    {
        var page = Page("BlindNodes");
        var about = page[page.IndexOf("@section About", StringComparison.Ordinal)..page.IndexOf("@if (Model.WarningMessage", StringComparison.Ordinal)];
        about.Should().Contain("<details id=\"blind-node-details\">").And.Contain("<summary><strong>Details</strong></summary>");
        about.Should().NotContain("<script").And.NotContain("onclick");
        // the paragraphs outside the fold are the intro only
        var outside = about.Replace(about[about.IndexOf("<details", StringComparison.Ordinal)..], "");
        Regex.Matches(outside, "<p[ >]").Count.Should().BeLessThanOrEqualTo(2);
    }
}
