using System.Data;
using BeeMemoryBank.Core.Models;
using Dapper;

namespace BeeMemoryBank.Storage.Sqlite;

/// <summary>
/// Tags as the result of what was done to their names, in any order of arrival. A tag is its name (ASCII case ignored, as the
/// unique index does); the numeric id is this node's own.
///
/// <para>Three things decide the state, and each is a set or a "newest wins" value, so the order they arrive in does not
/// matter: the renames, merges and deletions with their versions (<c>tbl_name_operation</c>), the names each article's newest
/// write gave it (<c>tbl_article_tag_origin</c>), and for each spelling of a name the newest write that used it
/// (<c>tag_use</c>). The links of an article are its own names taken through every operation newer than its write. A tag
/// exists while a write or rename newer than the newest operation that took the name away has named it, and is spelled as
/// the newest such rename said, else as the first of the written spellings in ordinal order.</para>
/// </summary>
public partial class ConceptTagRepository
{
    private const string TagUse = "tag_use";
    private const string TagRename = "tag_rename";
    private const string TagMerge = "tag_merge";
    private const string TagDelete = "tag_delete";

    private sealed class TagOperation
    {
        public string Kind { get; set; } = "";
        public string Subject { get; set; } = "";
        public string? Target { get; set; }
        public long LamportTs { get; set; }
        public string SourceNodeId { get; set; } = "";

        public RowVersion Version => ParseVersion(LamportTs, SourceNodeId);
        public bool OnlyChangesCase => Target != null && Key(Target) == Subject;
    }

    private sealed class NameRow
    {
        public string Name { get; set; } = "";
        public long LamportTs { get; set; }
        public string SourceNodeId { get; set; } = "";
    }

    /// <summary>The name as the unique index compares it: ASCII letters in lower case, every other character as it is.</summary>
    private static string Key(string name) =>
        string.Create(name.Length, name, static (chars, source) =>
        {
            for (var i = 0; i < source.Length; i++)
                chars[i] = source[i] is >= 'A' and <= 'Z' ? (char)(source[i] + 32) : source[i];
        });

    private static RowVersion ParseVersion(long lamportTs, string? source) =>
        new(lamportTs, Guid.TryParse(source, out var id) ? id : Guid.Empty);

    private static async Task<List<TagOperation>> OperationsAsync(IDbConnection conn, IDbTransaction tx)
    {
        var rows = await conn.QueryAsync<TagOperation>(
            @"SELECT kind AS Kind, subject AS Subject, target AS Target, lamport_ts AS LamportTs, source_node_id AS SourceNodeId
              FROM tbl_name_operation WHERE kind IN (@rename, @merge, @delete)",
            new { rename = TagRename, merge = TagMerge, delete = TagDelete }, tx);
        var list = rows.ToList();
        list.Sort((a, b) => a.Version == b.Version ? 0 : a.Version.IsNewerThan(b.Version) ? 1 : -1);
        return list;
    }

    /// <summary>What a name written at <paramref name="written"/> stands for now, or null when it was deleted since.</summary>
    private static string? Translate(string name, RowVersion written, List<TagOperation> operations)
    {
        foreach (var operation in operations)
        {
            if (operation.Subject != Key(name) || !operation.Version.IsNewerThan(written)) continue;
            if (operation.Target == null) return null;
            name = operation.Target;
        }
        return name;
    }

    public async Task NoteTagsUsedAsync(IReadOnlyCollection<string> conceptNames, RowVersion written)
    {
        if (conceptNames.Count == 0) return;
        using var conn = OpenConnection();
        using var tx = conn.BeginWriteTransaction();
        var operations = await OperationsAsync(conn, tx);
        foreach (var name in DistinctNames(conceptNames))
        {
            await NoteUseAsync(conn, tx, name, written);
            await ReconcileTagAsync(conn, tx, Key(name), operations);
        }
        tx.Commit();
    }

    public Task ApplyTagRenameAsync(string name, string newName, RowVersion version, IDbTransaction? transaction = null) =>
        ApplyTagOperationAsync(TagRename, name, newName, version, transaction);

    public Task ApplyTagMergeAsync(string source, string target, RowVersion version, IDbTransaction? transaction = null) =>
        ApplyTagOperationAsync(TagMerge, source, target, version, transaction);

    public Task ApplyTagDeleteAsync(string name, RowVersion version, IDbTransaction? transaction = null) =>
        ApplyTagOperationAsync(TagDelete, name, null, version, transaction);

    private async Task ApplyTagOperationAsync(string kind, string name, string? target, RowVersion version, IDbTransaction? transaction)
    {
        if (transaction != null)
        {
            await ApplyTagOperationCoreAsync(transaction.Connection!, transaction, kind, name, target, version);
            return;
        }
        using var conn = OpenConnection();
        using var tx = conn.BeginWriteTransaction();
        await ApplyTagOperationCoreAsync(conn, tx, kind, name, target, version);
        tx.Commit();
    }

    private static async Task ApplyTagOperationCoreAsync(IDbConnection conn, IDbTransaction tx, string kind, string name, string? target,
        RowVersion version)
    {
        // No event log gave the operation a number (a host that records none): it is newer than everything here.
        if (version.LamportTs <= 0)
            version = new RowVersion(await conn.ExecuteScalarAsync<long>(
                @"SELECT max(ifnull((SELECT max(lamport_ts) FROM tbl_article), 0),
                             ifnull((SELECT max(lamport_ts) FROM tbl_name_operation), 0)) + 1", transaction: tx), version.SourceNodeId);
        var key = Key(name);
        await conn.ExecuteAsync(
            @"INSERT OR IGNORE INTO tbl_name_operation (kind, subject, target, lamport_ts, source_node_id)
              VALUES (@kind, @key, @target, @lamportTs, @source)",
            new { kind, key, target, lamportTs = version.LamportTs, source = version.SourceNodeId.ToString("D") }, tx);
        var operations = await OperationsAsync(conn, tx);

        // Every name that leads to this one through renames and merges: the articles that wrote any of them may be affected.
        var names = new HashSet<string>(StringComparer.Ordinal) { key };
        for (var added = true; added;)
        {
            added = false;
            foreach (var operation in operations)
                if (operation.Target != null && names.Contains(Key(operation.Target)))
                    added |= names.Add(operation.Subject);
        }

        // Articles that wrote any of these names, or carry one without saying what was written.
        const string affected = @"SELECT article_id FROM tbl_article_tag_origin WHERE lower(name) IN @names
              UNION
              SELECT act.article_id FROM tbl_article_concept_tag act
              JOIN tbl_concept_tag t ON t.id = act.concept_tag_id
              WHERE lower(t.name) IN @names";
        // Before anything is renamed: the links of an article without origins are the names its writer gave it.
        await KeepOriginsAsync(conn, tx, affected, new { names });

        // A rename keeps the row (its id, vector and graph edges) when nothing else is in the way.
        if (target != null && kind == TagRename)
            await RenameRowAsync(conn, tx, key, target, version, operations);

        await RelinkAsync(conn, tx, affected, new { names }, operations);

        if (target != null) names.Add(Key(target));
        foreach (var name_ in names)
            await ReconcileTagAsync(conn, tx, name_, operations);
    }

    private static async Task RenameRowAsync(IDbConnection conn, IDbTransaction tx, string key, string target, RowVersion version,
        List<TagOperation> operations)
    {
        if (Key(target) == key)
        {
            // Only the letter case: the newest such rename decides it.
            if (!operations.Any(o => o.Subject == key && o.OnlyChangesCase && o.Version.IsNewerThan(version)))
                await conn.ExecuteAsync("UPDATE tbl_concept_tag SET name = @target WHERE name = @key COLLATE NOCASE", new { target, key }, tx);
            return;
        }
        if (Translate(target, version, operations) != target) return;
        if (await TagIdAsync(conn, tx, target) != null) return;
        if ((await UsesAsync(conn, tx, key)).Any(use => use.Version.IsNewerThan(version))) return;
        await conn.ExecuteAsync("UPDATE tbl_concept_tag SET name = @target WHERE name = @key COLLATE NOCASE", new { target, key }, tx);
    }

    private static Task<int?> TagIdAsync(IDbConnection conn, IDbTransaction tx, string name) =>
        conn.QueryFirstOrDefaultAsync<int?>("SELECT id FROM tbl_concept_tag WHERE name = @name COLLATE NOCASE", new { name }, tx);

    /// <summary>The newest write of each spelling of the name.</summary>
    private static async Task<List<(string Name, RowVersion Version)>> UsesAsync(IDbConnection conn, IDbTransaction tx, string key) =>
        (await conn.QueryAsync<NameRow>(
            @"SELECT target AS Name, lamport_ts AS LamportTs, source_node_id AS SourceNodeId
              FROM tbl_name_operation WHERE kind = @kind AND subject = @key",
            new { kind = TagUse, key }, tx))
        .Select(row => (row.Name, ParseVersion(row.LamportTs, row.SourceNodeId))).ToList();

    private static async Task NoteUseAsync(IDbConnection conn, IDbTransaction tx, string name, RowVersion written)
    {
        var key = Key(name);
        var uses = await UsesAsync(conn, tx, key);
        // A tag from before uses were recorded keeps its spelling among those that are written from now on.
        if (uses.Count == 0
            && await conn.QueryFirstOrDefaultAsync<string?>("SELECT name FROM tbl_concept_tag WHERE name = @key COLLATE NOCASE", new { key }, tx)
                is { } standing && standing != name)
            await RecordUseAsync(conn, tx, key, standing, new RowVersion(0, Guid.Empty));
        if (uses.Any(use => use.Name == name && !written.IsNewerThan(use.Version))) return;
        await conn.ExecuteAsync("DELETE FROM tbl_name_operation WHERE kind = @kind AND subject = @key AND target = @name",
            new { kind = TagUse, key, name }, tx);
        await RecordUseAsync(conn, tx, key, name, written);
    }

    private static Task RecordUseAsync(IDbConnection conn, IDbTransaction tx, string key, string name, RowVersion written) =>
        conn.ExecuteAsync(
            @"INSERT OR IGNORE INTO tbl_name_operation (kind, subject, target, lamport_ts, source_node_id)
              VALUES (@kind, @key, @name, @lamportTs, @source)",
            new { kind = TagUse, key, name, lamportTs = written.LamportTs, source = written.SourceNodeId.ToString("D") }, tx);

    /// <summary>Makes the tag row of <paramref name="key"/> be there or not, and spelled, as the history of the name says.</summary>
    private static async Task ReconcileTagAsync(IDbConnection conn, IDbTransaction tx, string key, List<TagOperation> operations)
    {
        var gone = operations.LastOrDefault(o => o.Subject == key && !o.OnlyChangesCase);
        bool Stands(RowVersion version) => gone == null || version.IsNewerThan(gone.Version);
        var renamed = operations.LastOrDefault(o => o.Target != null && Key(o.Target) == key && Stands(o.Version))?.Target;
        var written = (await UsesAsync(conn, tx, key)).Where(use => Stands(use.Version)).Select(use => use.Name)
            .Order(StringComparer.Ordinal).FirstOrDefault();
        var name = renamed ?? written;

        var id = await TagIdAsync(conn, tx, key);
        if (name != null && id == null)
        {
            await conn.ExecuteAsync("INSERT OR IGNORE INTO tbl_concept_tag (name) VALUES (@name)", new { name }, tx);
        }
        else if (name != null)
        {
            await conn.ExecuteAsync("UPDATE tbl_concept_tag SET name = @name WHERE id = @id AND name <> @name", new { name, id }, tx);
        }
        else if (gone != null && id != null)
        {
            // A tag an article still carries stays, whatever the history says about its name.
            await conn.ExecuteAsync(
                @"DELETE FROM tbl_concept_tag WHERE id = @id
                  AND NOT EXISTS (SELECT 1 FROM tbl_article_concept_tag WHERE concept_tag_id = @id)",
                new { id }, tx);
        }
    }

    /// <summary>For the articles among <paramref name="affected"/> written before origins were kept: their links are what was written.</summary>
    private static Task KeepOriginsAsync(IDbConnection conn, IDbTransaction tx, string affected, object parameters) =>
        conn.ExecuteAsync(
            $@"INSERT INTO tbl_article_tag_origin (article_id, name, lamport_ts, source_node_id)
              SELECT a.id, t.name, ifnull(a.text_lamport_ts, CASE WHEN a.status = 'D' THEN 0 ELSE a.lamport_ts END),
                     ifnull(lower(CASE WHEN a.text_lamport_ts IS NOT NULL THEN a.text_source_node_id
                                       WHEN a.status <> 'D' THEN a.source_node_id END), '')
              FROM tbl_article_concept_tag act
              JOIN tbl_concept_tag t ON t.id = act.concept_tag_id
              JOIN tbl_article a ON a.id = act.article_id
              WHERE act.article_id IN ({affected})
                AND NOT EXISTS (SELECT 1 FROM tbl_article_tag_origin o WHERE o.article_id = act.article_id)", parameters, tx);

    private sealed class ArticleName
    {
        public string ArticleId { get; set; } = "";
        public string Name { get; set; } = "";
        public long LamportTs { get; set; }
        public string SourceNodeId { get; set; } = "";
    }

    /// <summary>
    /// Makes the links of the affected articles their origins taken through the operations. Two reads and then only the
    /// differences: a rename of a tag that thousands of articles carry has already renamed their links with the row.
    /// </summary>
    private static async Task RelinkAsync(IDbConnection conn, IDbTransaction tx, string affected, object parameters,
        List<TagOperation> operations)
    {
        var wanted = (await conn.QueryAsync<ArticleName>(
                $@"SELECT article_id AS ArticleId, name AS Name, lamport_ts AS LamportTs, source_node_id AS SourceNodeId
                   FROM tbl_article_tag_origin WHERE article_id IN ({affected})", parameters, tx))
            .GroupBy(o => o.ArticleId)
            .ToDictionary(
                article => article.Key,
                article => article
                    .Select(o => Translate(o.Name, ParseVersion(o.LamportTs, o.SourceNodeId), operations))
                    .OfType<string>().DistinctBy(Key, StringComparer.Ordinal).ToDictionary(Key, StringComparer.Ordinal));
        var linked = (await conn.QueryAsync<ArticleName>(
                $@"SELECT act.article_id AS ArticleId, t.name AS Name FROM tbl_article_concept_tag act
                   JOIN tbl_concept_tag t ON t.id = act.concept_tag_id
                   WHERE act.article_id IN ({affected})", parameters, tx))
            .ToLookup(l => l.ArticleId, l => l.Name);

        foreach (var (articleId, names) in wanted)
        {
            foreach (var name in linked[articleId])
                if (!names.Remove(Key(name)))
                    await conn.ExecuteAsync(
                        @"DELETE FROM tbl_article_concept_tag WHERE article_id = @articleId
                          AND concept_tag_id = (SELECT id FROM tbl_concept_tag WHERE name = @name COLLATE NOCASE)",
                        new { articleId, name }, tx);
            foreach (var name in names.Values)
                await LinkAsync(conn, tx, articleId, name);
        }
    }

    private static async Task LinkAsync(IDbConnection conn, IDbTransaction tx, object articleId, string name)
    {
        // The unique index tells the cases apart, so a tag is looked for before it is made.
        if (await TagIdAsync(conn, tx, name) == null)
            await conn.ExecuteAsync("INSERT OR IGNORE INTO tbl_concept_tag (name) VALUES (@name)", new { name }, tx);
        var id = await TagIdAsync(conn, tx, name);
        await conn.ExecuteAsync(
            "INSERT OR IGNORE INTO tbl_article_concept_tag (article_id, concept_tag_id) VALUES (@articleId, @id)",
            new { articleId, id }, tx);
    }

    private static IEnumerable<string> DistinctNames(IEnumerable<string> names) => names.DistinctBy(Key, StringComparer.Ordinal);

    /// <summary>An article write gives the article these names, at the version the article row has now.</summary>
    private static async Task SetForArticleCoreAsync(IDbConnection conn, IDbTransaction tx, Guid articleId, List<string> conceptNames)
    {
        var row = await conn.QueryFirstOrDefaultAsync<NameRow?>(
            // The version of the write these tags come from: for a trashed row that is not the version of its deletion.
            @"SELECT '' AS Name, ifnull(text_lamport_ts, CASE WHEN status = 'D' THEN 0 ELSE lamport_ts END) AS LamportTs,
                     ifnull(CASE WHEN text_lamport_ts IS NOT NULL THEN text_source_node_id
                                 WHEN status <> 'D' THEN source_node_id END, '') AS SourceNodeId
              FROM tbl_article WHERE id = @articleId",
            new { articleId }, tx);
        var written = row == null ? new RowVersion(0, Guid.Empty) : ParseVersion(row.LamportTs, row.SourceNodeId);
        var operations = await OperationsAsync(conn, tx);

        await conn.ExecuteAsync("DELETE FROM tbl_article_concept_tag WHERE article_id = @articleId", new { articleId }, tx);
        await conn.ExecuteAsync("DELETE FROM tbl_article_tag_origin WHERE article_id = @articleId", new { articleId }, tx);

        foreach (var name in DistinctNames(conceptNames))
        {
            await NoteUseAsync(conn, tx, name, written);
            await conn.ExecuteAsync(
                @"INSERT OR IGNORE INTO tbl_article_tag_origin (article_id, name, lamport_ts, source_node_id)
                  VALUES (@articleId, @name, @lamportTs, @source)",
                new { articleId, name, lamportTs = written.LamportTs, source = written.SourceNodeId.ToString("D") }, tx);
            var now = Translate(name, written, operations);
            if (now != null)
            {
                await LinkAsync(conn, tx, articleId, now);
                await ReconcileTagAsync(conn, tx, Key(now), operations);
            }
        }
    }
}
