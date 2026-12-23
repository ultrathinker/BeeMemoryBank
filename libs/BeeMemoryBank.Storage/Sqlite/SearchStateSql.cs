namespace BeeMemoryBank.Storage.Sqlite;

/// <summary>
/// The one definition of "up to date" for <c>tbl_search_state</c>. The arguments are the aliases of <c>tbl_article</c> and of the
/// state row; a missing state row (a left join) is never current.
/// </summary>
public static class SearchStateSql
{
    /// <summary>The keyword index of generation <c>@generation</c> holds this version.</summary>
    public static string IndexCurrent(string a, string s) =>
        $"({s}.indexed_generation IS @generation AND {SameVersion(a, s, "indexed")})";

    /// <summary>The vectors were computed for this version with the projection matrix there is now. The model is not looked at.</summary>
    public static string VectorsOfThisVersion(string a, string s) =>
        $"({SameVersion(a, s, "embedded")} AND {s}.embedded_matrix IS (SELECT created_at FROM tbl_projection_matrix ORDER BY id DESC LIMIT 1))";

    // "Not equal" and never "less than": a network restore takes version numbers back. The node id is stored in whatever case its
    // writer bound it in. A mirror of a shared folder changes the text without moving the pair: remote_version moves then.
    internal static string SameVersion(string a, string s, string prefix) =>
        $"{s}.{prefix}_lamport IS {a}.lamport_ts " +
        $"AND COALESCE({s}.{prefix}_source, '') = COALESCE({a}.source_node_id, '') COLLATE NOCASE " +
        $"AND {s}.{prefix}_remote_version IS {a}.remote_version";
}
