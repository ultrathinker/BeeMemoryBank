using System.Text.Json.Serialization;

namespace BeeMemoryBank.Core.Models;

public record HardDeleteListItem(
    string Type,
    Guid? Id,
    string Path,
    string Title,
    string Status,
    DateTime CreatedAt,
    DateTime UpdatedAt,
    long Size
)
{
    /// <summary>For a deleted article: the folder it comes back into. Null when that folder is gone and one has to be chosen.</summary>
    public string? RestoreFolder { get; init; }
}

public enum HardDeleteStatusFilter
{
    All,
    ActiveOnly,
    DeletedOnly
}

public record HardDeleteResult(
    int DeletedArticles,
    int DeletedFolders,
    int DeletedMedia
);

/// <summary>What "Delete Forever" of one folder row would take, as of the moment it was looked at.</summary>
/// <param name="Status">"A": the folder is live. "D": it is a deleted folder.</param>
/// <param name="LiveArticlesCount">How many of <paramref name="ArticlesCount"/> are not in the trash.</param>
/// <param name="SubfoldersCount">The folder rows that go, the chosen one included.</param>
/// <param name="KeptFoldersCount">The folder rows that stay in the deleted list because articles outside the purge still name them.</param>
/// <param name="LiveFolderAtPath">A deleted folder whose path a live folder has now; that one is not touched.</param>
/// <param name="Token">Names exactly what was looked at; the deletion refuses when it no longer matches.</param>
public record HardDeletePreview(
    Guid FolderId,
    string Path,
    string Status,
    int ArticlesCount,
    int LiveArticlesCount,
    int SubfoldersCount,
    int KeptFoldersCount,
    int MediaCount,
    bool LiveFolderAtPath,
    IReadOnlyList<HardDeleteRule> Rules,
    string Token
);

/// <summary>A folder rule of a user or a role on a folder that is about to be purged.</summary>
/// <param name="SubjectKind">"user" or "role".</param>
/// <param name="Rule">"allow", "read-only" or "deny".</param>
/// <param name="Outcome">"removed", "moved" (to the live folder of the same path) or "kept" (the rule stays, by the path).</param>
public record HardDeleteRule(string SubjectKind, string SubjectName, string Path, string Rule, string Outcome);

/// <summary>What a folder purge took, as its sync event carries it.</summary>
public record HardDeleteScope(
    string FolderPath,
    string FolderStatus,
    IReadOnlyList<Guid> FolderIds,
    IReadOnlyList<Guid> ArticleIds,
    IReadOnlyList<HardDeletedFolderVersion> DeadFolders
);

/// <summary>A deleted folder row a purge names, with the version of its deletion.</summary>
public record HardDeletedFolderVersion(
    [property: JsonPropertyName("id")] Guid Id,
    [property: JsonPropertyName("path")] string Path,
    [property: JsonPropertyName("lamport_ts")] long LamportTs,
    [property: JsonPropertyName("node_id")] Guid? SourceNodeId
);

public class PagedList<T>(List<T> items, int totalCount, int page, int pageSize)
{
    public List<T> Items { get; } = items;
    public int TotalCount { get; } = totalCount;
    public int Page { get; } = page;
    public int PageSize { get; } = pageSize;
    public int TotalPages => (int)Math.Ceiling(totalCount / (double)pageSize);
}

public class HardDeleteAuditEntry
{
    public int Id { get; set; }
    public DateTime OccurredAt { get; set; }
    public int? UserId { get; set; }
    public int? AgentId { get; set; }
    public Guid? SourceNodeId { get; set; }
    public string EntityType { get; set; } = "";
    public string EntityIdentifier { get; set; } = "";
    public string? EntityTitle { get; set; }
    public int DeletedArticles { get; set; }
    public int DeletedFolders { get; set; }
    public int DeletedMedia { get; set; }
}
