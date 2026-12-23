using System.Data;
using Dapper;
using Microsoft.Data.Sqlite;

namespace BeeMemoryBank.Storage.Sqlite;

/// <summary>
/// Checks the external-content FTS5 metadata indexes against their backing tables and rebuilds any
/// index whose rows or rowids drifted.
///
/// <para><c>tbl_article</c> and <c>tbl_folder</c> use <c>TEXT PRIMARY KEY</c> (no explicit
/// <c>INTEGER PRIMARY KEY</c>), so SQLite's <c>VACUUM</c> and <c>VACUUM INTO</c> are not required
/// to preserve their implicit <c>rowid</c> values. Because <c>fts_article</c> and <c>fts_folder</c>
/// join on <c>rowid</c>, any renumbering silently breaks metadata search until the FTS index is
/// rebuilt (<c>fts_tag</c> backs <c>tbl_concept_tag</c>, whose <c>INTEGER PRIMARY KEY AUTOINCREMENT</c>
/// is stable, but verifying it alongside the others is cheap and catches manual drift too).</para>
/// </summary>
public static class Fts5IndexVerifier
{
    private static readonly (string FtsTable, string ContentTable)[] Indexes =
    [
        ("fts_article", "tbl_article"),
        ("fts_folder", "tbl_folder"),
        ("fts_tag", "tbl_concept_tag"),
    ];

    /// <summary>
    /// Verifies each present external-content FTS5 metadata index using FTS5's
    /// <c>integrity-check</c> command and rebuilds any index that fails.
    /// Returns the names of the indexes that were rebuilt (empty when all matched).
    /// </summary>
    public static IReadOnlyList<string> VerifyAndRebuild(IDbConnection conn)
    {
        var rebuilt = new List<string>();
        foreach (var (ftsTable, contentTable) in Indexes)
        {
            if (!TableExists(conn, ftsTable) || !TableExists(conn, contentTable))
                continue;

            try
            {
                conn.Execute($"INSERT INTO [{ftsTable}]([{ftsTable}], rank) VALUES('integrity-check', 1)");
            }
            catch (SqliteException ex) when (IsIntegrityFailure(ex))
            {
                conn.Execute($"INSERT INTO [{ftsTable}]([{ftsTable}]) VALUES('rebuild')");
                rebuilt.Add(ftsTable);
            }
        }
        return rebuilt;
    }

    /// <summary>Async counterpart of <see cref="VerifyAndRebuild"/>.</summary>
    public static async Task<IReadOnlyList<string>> VerifyAndRebuildAsync(IDbConnection conn)
    {
        var rebuilt = new List<string>();
        foreach (var (ftsTable, contentTable) in Indexes)
        {
            if (!await TableExistsAsync(conn, ftsTable) || !await TableExistsAsync(conn, contentTable))
                continue;

            try
            {
                await conn.ExecuteAsync($"INSERT INTO [{ftsTable}]([{ftsTable}], rank) VALUES('integrity-check', 1)");
            }
            catch (SqliteException ex) when (IsIntegrityFailure(ex))
            {
                await conn.ExecuteAsync($"INSERT INTO [{ftsTable}]([{ftsTable}]) VALUES('rebuild')");
                rebuilt.Add(ftsTable);
            }
        }
        return rebuilt;
    }

    private static bool IsIntegrityFailure(SqliteException ex) =>
        ex.SqliteErrorCode == 11 // SQLITE_CORRUPT
        || ex.SqliteExtendedErrorCode == 267 // SQLITE_CORRUPT_VTAB
        || ex.Message.Contains("malformed", StringComparison.OrdinalIgnoreCase)
        || ex.Message.Contains("checksum mismatch", StringComparison.OrdinalIgnoreCase);

    private static bool TableExists(IDbConnection conn, string name) =>
        conn.ExecuteScalar<long>(
            "SELECT COUNT(*) FROM sqlite_master WHERE type = 'table' AND name = @name",
            new { name }) > 0;

    private static async Task<bool> TableExistsAsync(IDbConnection conn, string name) =>
        await conn.ExecuteScalarAsync<long>(
            "SELECT COUNT(*) FROM sqlite_master WHERE type = 'table' AND name = @name",
            new { name }) > 0;
}
