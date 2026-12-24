using BeeMemoryBank.Core.Models;
using BeeMemoryBank.Core.Services;
using BeeMemoryBank.Storage.Sqlite;
using Dapper;

namespace BeeMemoryBank.Integration.Tests;

/// <summary>
/// A folder of the network with a mirror below it, renamed since: what stands above the mirror at the old path is a row of
/// this node only, which the history says nothing of.
/// </summary>
internal static class RenamedFolderOverAMirror
{
    /// <param name="mirrorGone">The owner of the mirror has taken the folder away since: the row is marked, nothing is computed again.</param>
    /// <returns>The id of the folder of the network.</returns>
    public static async Task<Guid> MakeAsync(DbConnectionFactory factory, bool mirrorGone = false)
    {
        var folders = new FolderRepository(factory, new CallerScopeHolder());
        var (team, by) = (Guid.NewGuid(), Guid.NewGuid());
        Task Apply(FolderChange change) =>
            folders.InWriteTransactionAsync(tx => folders.ApplyFolderChangesAsync([change], DateTime.UtcNow, tx));

        await Apply(new FolderChange(FolderChangeKind.Create, team, "/Team", new RowVersion(1, by)));
        var mirror = Guid.NewGuid();
        await folders.CreateAsync(new Folder
        {
            Id = mirror, Path = "/Team/Mirror", Name = "Mirror", ParentPath = "/Team", Status = "A",
            RemoteSubscriptionId = Guid.NewGuid(), RemoteOriginId = Guid.NewGuid().ToString(),
            CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow,
        });
        await Apply(new FolderChange(FolderChangeKind.Relocate, team, "/Team", new RowVersion(5, by)) { NewPath = "/Squad", Moved = false });
        Paths(factory).Should().Equal("/Squad", "/Team", "/Team/Mirror");
        // As RemoteEventApplier does it for a folder the share no longer has.
        if (mirrorGone) await folders.SoftDeleteAsync(mirror, DateTime.UtcNow);
        return team;
    }

    public static void IsAsItWas(DbConnectionFactory factory, Guid team, bool mirrorGone = false)
    {
        // With the mirror gone nothing needs the stand-in any more.
        Paths(factory).Should().Equal(mirrorGone ? ["/Squad"] : ["/Squad", "/Team", "/Team/Mirror"]);
        using var conn = factory.CreateConnection();
        conn.ExecuteScalar<string>("SELECT upper(id) FROM tbl_folder WHERE path = '/Squad'").Should().Be(team.ToString().ToUpperInvariant());
        conn.ExecuteScalar<long>("SELECT COUNT(*) FROM tbl_name_operation WHERE kind = 'folder_row' AND subject = '/Team'")
            .Should().Be(0, "the stand-in above the mirror is no folder of the history");
    }

    private static List<string> Paths(DbConnectionFactory factory)
    {
        using var conn = factory.CreateConnection();
        return conn.Query<string>("SELECT path FROM tbl_folder WHERE status = 'A' AND (path LIKE '/Squad%' OR path LIKE '/Team%') ORDER BY path").ToList();
    }
}
