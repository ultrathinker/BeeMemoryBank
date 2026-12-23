using BeeMemoryBank.Core.Interfaces;
using BeeMemoryBank.Core.Models;
using BeeMemoryBank.Core.Services;
using BeeMemoryBank.Storage.Sqlite;
using BeeMemoryBank.Sync;
using Dapper;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace BeeMemoryBank.Core.Tests;

/// <summary>Delete Forever of a folder and the folder rules on it, and the choice between two folder rows of one path.</summary>
public class HardDeleteFolderRulesTests : TestFixture
{
    private HardDeleteService _purge = null!;
    private FolderAccessService _access = null!;

    public override async Task InitializeAsync()
    {
        await base.InitializeAsync();
        await InitService.InitializeAsync("admin", "TestNode", "password123");
        await Session.UnlockAsync("password123");

        _purge = new HardDeleteService(Factory, new NullEventLogger(), new LamportClock(), new NodeIdentityRepository(Factory),
            new MediaStorageOptions(Path.Combine(Path.GetTempPath(), "bmb_media_" + Guid.NewGuid().ToString("N"))));
        var services = new ServiceCollection()
            .AddSingleton<IDbConnectionFactory>(_ => Factory)
            .AddScoped<IFolderAclRepository>(_ => new FolderAclRepository(Factory))
            .AddScoped<IRoleRepository>(_ => new RoleRepository(Factory))
            .AddScoped<IRoleAclRepository>(_ => new RoleAclRepository(Factory))
            .AddScoped<IUserRepository>(_ => new UserRepository(Factory))
            .AddScoped(_ => FolderRepo)
            .AddScoped(_ => ScopeHolder)
            .BuildServiceProvider();
        _access = new FolderAccessService(services);
    }

    [Fact]
    public async Task RestrictionsOfAPurgedDeletedFolder_MoveToTheLiveFolderOfThatPath()
    {
        var (dead, live) = await DeadAndLiveAsync("/Secret");
        var user = await AddUserAsync("guest");
        await AddRoleAsync("auditor");
        await RuleAsync(user, dead, "deny");
        await RoleRuleAsync("auditor", dead, "allow", readOnly: true);
        var other = await AddUserAsync("reader");
        await RuleAsync(other, dead, "allow");

        var preview = (await _purge.PreviewFolderAsync(dead, CancellationToken.None))!;
        preview.Status.Should().Be("D");
        preview.LiveFolderAtPath.Should().BeTrue();
        preview.LiveArticlesCount.Should().Be(0);
        preview.Rules.Should().BeEquivalentTo(new[]
        {
            // The auditor has no allow on the live folder: moving the rule there would grant what it only limited.
            new HardDeleteRule("role", "auditor", "/Secret", "read-only", "kept"),
            new HardDeleteRule("user", "guest", "/Secret", "deny", "moved"),
            new HardDeleteRule("user", "reader", "/Secret", "allow", "removed"),
        });

        await PurgeAsync(dead);

        (await CountAsync("SELECT COUNT(*) FROM tbl_folder_acl_entry WHERE folder_id = @live AND effect = 'deny'", new { live })).Should().Be(1);
        (await CountAsync("SELECT COUNT(*) FROM tbl_role_folder_acl_entry WHERE folder_id = @live", new { live })).Should().Be(0, "it is not an allow of the live folder");
        (await CountAsync("SELECT COUNT(*) FROM tbl_role_folder_acl_path WHERE folder_path = '/Secret' AND is_read_only = 1", null)).Should().Be(1);
        (await CountAsync("SELECT COUNT(*) FROM tbl_folder_acl_entry WHERE user_id = @other", new { other })).Should().Be(0);
        (await CountAsync("SELECT COUNT(*) FROM tbl_folder WHERE id = @dead", new { dead })).Should().Be(0);
    }

    [Fact]
    public async Task AReadOnlyRuleThatMoves_StaysReadOnlyWhereTheLiveFolderAlreadyHasAnAllow()
    {
        var (dead, live) = await DeadAndLiveAsync("/Shared");
        var user = await AddUserAsync("guest");
        await RuleAsync(user, dead, "allow", readOnly: true);
        await RuleAsync(user, live, "allow");

        await PurgeAsync(dead);

        (await CountAsync("SELECT COUNT(*) FROM tbl_folder_acl_entry WHERE folder_id = @live AND is_read_only = 1", new { live })).Should().Be(1);
    }

    [Fact]
    public async Task ADenyOfAPurgedLiveFolder_IsKeptByItsPath_AndStillApplies()
    {
        var article = await ArticleService.CreateAsync("Inside", "/Secret", [], "body");
        var folder = (await FolderRepo.GetByPathAsync("/Secret"))!.Id;
        var user = await AddUserAsync("guest");
        await RuleAsync(user, folder, "deny");
        var reader = await AddUserAsync("reader");
        await RuleAsync(reader, folder, "allow");

        var preview = (await _purge.PreviewFolderAsync(folder, CancellationToken.None))!;
        preview.Status.Should().Be("A");
        preview.LiveArticlesCount.Should().Be(1);
        preview.SubfoldersCount.Should().Be(1, "the row goes: the deny is kept by the path");
        preview.KeptFoldersCount.Should().Be(0);
        preview.Rules.Should().BeEquivalentTo(new[]
        {
            new HardDeleteRule("user", "guest", "/Secret", "deny", "kept"),
            new HardDeleteRule("user", "reader", "/Secret", "allow", "removed"),
        });

        await PurgeAsync(folder);

        (await ArticleRepo.GetByIdAsync(article.Id, includeDeleted: true)).Should().BeNull();
        (await CountAsync("SELECT COUNT(*) FROM tbl_folder WHERE id = @folder", new { folder })).Should().Be(0, "the rule keeps the path itself");
        (await CountAsync("SELECT COUNT(*) FROM tbl_folder_acl_entry WHERE folder_id = @folder", new { folder })).Should().Be(0);
        (await CountAsync("SELECT COUNT(*) FROM tbl_folder_acl_path WHERE folder_path = '/Secret' AND effect = 'deny'", null)).Should().Be(1);
        var (deny, allow) = await _access.GetAccessInfoAsync(user);
        FolderAccessService.IsAccessDenied(deny, allow, "/Secret/Anything").Should().BeTrue();
    }

    [Fact]
    public async Task TheCachedRules_AreReadAgainAfterAPurge()
    {
        await ArticleService.CreateAsync("Inside", "/Work", [], "body");
        var folder = (await FolderRepo.GetByPathAsync("/Work"))!.Id;
        var user = await AddUserAsync("guest");
        await RuleAsync(user, folder, "allow");
        (await _access.GetAccessInfoAsync(user)).allowPaths.Should().Contain("/Work");

        await PurgeAsync(folder);

        (await _access.GetAccessInfoAsync(user)).allowPaths.Should().BeEmpty();
    }

    [Fact]
    public async Task TwoDeletedFoldersOfOnePath_AreToldApart()
    {
        var first = await FolderService.CreateAsync("/Twin");
        var firstSub = await FolderService.CreateAsync("/Twin/First");
        await FolderService.DeleteAsync(first.Id);
        await DeletedEarlierAsync(first.Id, firstSub.Id);
        var second = await FolderService.CreateAsync("/Twin");
        var secondSub = await FolderService.CreateAsync("/Twin/Second");
        await FolderService.DeleteAsync(second.Id);

        var preview = (await _purge.PreviewFolderAsync(second.Id, CancellationToken.None))!;
        preview.SubfoldersCount.Should().Be(2);
        await PurgeAsync(second.Id);

        (await CountAsync("SELECT COUNT(*) FROM tbl_folder WHERE id IN @ids", new { ids = new[] { first.Id, firstSub.Id } })).Should().Be(2);
        (await CountAsync("SELECT COUNT(*) FROM tbl_folder WHERE id IN @ids", new { ids = new[] { second.Id, secondSub.Id } })).Should().Be(0);
    }

    [Fact]
    public async Task PurgingALiveFolder_LeavesTheEarlierDeletedFolderOfThatPath()
    {
        var first = await FolderService.CreateAsync("/Twin");
        var firstSub = await FolderService.CreateAsync("/Twin/First");
        await FolderService.DeleteAsync(first.Id);
        await DeletedEarlierAsync(first.Id, firstSub.Id);
        var live = await FolderService.CreateAsync("/Twin");
        await ArticleService.CreateAsync("Inside", "/Twin/Now", [], "body");

        await PurgeAsync(live.Id);

        (await CountAsync("SELECT COUNT(*) FROM tbl_folder WHERE id IN @ids", new { ids = new[] { first.Id, firstSub.Id } })).Should().Be(2);
        (await CountAsync("SELECT COUNT(*) FROM tbl_folder WHERE path IN ('/Twin', '/Twin/Now') AND status = 'A'", null)).Should().Be(0);
        (await CountAsync("SELECT COUNT(*) FROM tbl_article", null)).Should().Be(0);
    }

    [Fact]
    public async Task PreviewOfAnUnknownFolder_AnswersNothing_AndItsDeletionIsRefused()
    {
        (await _purge.PreviewFolderAsync(Guid.NewGuid(), CancellationToken.None)).Should().BeNull();
        var delete = async () => await _purge.DeleteFolderAsync(Guid.NewGuid(), "A", "x", 1, null, CancellationToken.None);
        await delete.Should().ThrowAsync<KeyNotFoundException>();
    }

    private async Task PurgeAsync(Guid folderId)
    {
        var preview = (await _purge.PreviewFolderAsync(folderId, CancellationToken.None))!;
        await _purge.DeleteFolderAsync(folderId, preview.Status, preview.Token, 1, null, CancellationToken.None);
    }

    /// <summary>Puts the deletion of these rows well before whatever is deleted next, whatever the clock's resolution.</summary>
    private async Task DeletedEarlierAsync(params Guid[] ids)
    {
        using var conn = Factory.CreateConnection();
        await conn.ExecuteAsync("UPDATE tbl_folder SET deleted_at = @at WHERE id IN @ids",
            new { at = DateTime.UtcNow.AddDays(-1), ids });
    }

    private async Task<(Guid Dead, Guid Live)> DeadAndLiveAsync(string path)
    {
        var dead = await FolderService.CreateAsync(path);
        await FolderService.DeleteAsync(dead.Id);
        var live = await FolderService.CreateAsync(path);
        return (dead.Id, live.Id);
    }

    private async Task<int> CountAsync(string sql, object? args)
    {
        using var conn = Factory.CreateConnection();
        return await conn.ExecuteScalarAsync<int>(sql, args);
    }

    private async Task<int> AddUserAsync(string username)
    {
        using var conn = Factory.CreateConnection();
        return await conn.ExecuteScalarAsync<int>(
            @"INSERT INTO tbl_user (username, display_name, password_hash, created_at) VALUES (@username, @username, 'x', @now);
              SELECT last_insert_rowid();", new { username, now = DateTime.UtcNow });
    }

    private async Task AddRoleAsync(string name)
    {
        using var conn = Factory.CreateConnection();
        await conn.ExecuteAsync(
            "INSERT INTO tbl_role (name, display_name, created_at, updated_at) VALUES (@name, @name, @now, @now)",
            new { name, now = DateTime.UtcNow });
    }

    private async Task RuleAsync(int userId, Guid folderId, string effect, bool readOnly = false)
    {
        using var conn = Factory.CreateConnection();
        await conn.ExecuteAsync(
            "INSERT INTO tbl_folder_acl_entry (user_id, folder_id, effect, created_at, is_read_only) VALUES (@userId, @folderId, @effect, @now, @readOnly)",
            new { userId, folderId, effect, now = DateTime.UtcNow, readOnly });
    }

    private async Task RoleRuleAsync(string role, Guid folderId, string effect, bool readOnly = false)
    {
        using var conn = Factory.CreateConnection();
        await conn.ExecuteAsync(
            "INSERT INTO tbl_role_folder_acl_entry (role_name, folder_id, effect, is_read_only, created_at) VALUES (@role, @folderId, @effect, @readOnly, @now)",
            new { role, folderId, effect, now = DateTime.UtcNow, readOnly });
    }
}
