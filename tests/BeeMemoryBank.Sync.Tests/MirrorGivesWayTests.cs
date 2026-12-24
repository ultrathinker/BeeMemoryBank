using BeeMemoryBank.Core.Models;
using BeeMemoryBank.Core.Services;
using Dapper;

namespace BeeMemoryBank.Sync.Tests;

/// <summary>
/// A mirror of someone else's share moves beside a folder of the network that takes its name. That opens nothing to
/// anybody: the rules kept by path stay where they are, and what forbade the mirror at its old path forbids it at the new
/// one.
/// </summary>
public class MirrorGivesWayTests : IAsyncLifetime
{
    private sealed class Node : SyncTestFixture { }

    private readonly Node _a = new();
    private readonly Node _b = new();
    private const string Password = "syncTestPassword";

    public async Task InitializeAsync()
    {
        await _a.InitializeAsync();
        await _b.InitializeAsync();
        await _a.InitService.InitializeAsync("admin", "A", Password);
        await _b.InitService.InitializeAsync("admin", "B", Password);
        await _a.Session.UnlockAsync(Password);
        await _b.Session.UnlockAsync(Password);
        foreach (var (node, other) in new[] { (_a, _b), (_b, _a) })
        {
            var identity = (await other.NodeRepo.GetAsync())!;
            await node.WhitelistRepo.CreateAsync(new WhitelistEntry
            {
                NodeId = identity.NodeId, DisplayName = identity.DisplayName, Ed25519PublicKey = identity.Ed25519PublicKey,
                Status = "A", IsSuperadmin = true, CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow
            });
        }
    }

    public async Task DisposeAsync()
    {
        await _a.DisposeAsync();
        await _b.DisposeAsync();
    }

    [Theory]
    [InlineData("deny")]
    [InlineData("read-only")]
    public async Task AReaderForbiddenByPath_GetsNeitherTheFolderOfTheNetworkNorTheMirror(string rule)
    {
        var reader = await ReaderAsync();
        await MirrorAsync("/X");
        await KeptRuleAsync(rule, "/X", follows: null);
        await KeptRuleAsync(rule, "/X/Sub/Deep", follows: null);
        await _a.FolderService.CreateAsync("/Other/Sub/Deep");
        await SendAsync();

        await _a.FolderService.RenameAsync((await _a.FolderRepo.GetByPathAsync("/Other"))!.Id, "X");
        await SendAsync();

        Strings("SELECT path FROM tbl_folder WHERE status = 'A' AND remote_subscription_id IS NOT NULL").Should().Equal("/X (2)");
        var (deny, allow, readOnly) = await _b.FolderAccess.GetFullAccessInfoAsync(reader);
        foreach (var path in new[] { "/X", "/X/Sub/Deep", "/X (2)", "/X (2)/Sub/Deep" })
            if (rule == "deny")
                FolderAccessService.IsAccessDenied(deny, allow, path).Should().BeTrue($"{path} stays closed");
            else
                FolderAccessService.IsReadOnlyForCaller(readOnly, path).Should().BeTrue($"{path} stays read-only");
        Strings("SELECT folder_path FROM tbl_role_folder_acl_path WHERE folder_path IN ('/X', '/X/Sub/Deep') ORDER BY folder_path")
            .Distinct().Should().Equal("/X", "/X/Sub/Deep");
    }

    [Fact]
    public async Task WhatFollowsTheFolderOfTheNetwork_DoesNotGoOverToTheMirror()
    {
        var reader = await ReaderAsync();
        await MirrorAsync("/X");
        await _a.FolderService.CreateAsync("/Other/Sub");
        var other = (await _a.FolderRepo.GetByPathAsync("/Other"))!;
        await SendAsync();
        await KeptRuleAsync("read-only", "/Other/Sub", follows: (await _b.FolderRepo.GetByPathAsync("/Other/Sub"))!.Id);

        await _a.FolderService.RenameAsync(other.Id, "X");
        await SendAsync();

        var (_, _, readOnly) = await _b.FolderAccess.GetFullAccessInfoAsync(reader);
        FolderAccessService.IsReadOnlyForCaller(readOnly, "/X/Sub").Should().BeTrue("the mark follows its folder");
        FolderAccessService.IsReadOnlyForCaller(readOnly, "/X (2)/Sub").Should().BeFalse("it was never on the mirror");
    }

    [Fact]
    public async Task ALosingEditThatMakesAFolder_LeavesNoCachedRuleOnTheMirrorsOldPath()
    {
        var reader = await ReaderAsync();
        var mirror = await MirrorAsync("/X");
        using (var conn = _b.Factory.CreateConnection())
            await conn.ExecuteAsync(
                "INSERT INTO tbl_folder_acl_entry (user_id, folder_id, effect, created_at, is_read_only) VALUES (@reader, @mirror, 'allow', @at, 0)",
                new { reader, mirror, at = DateTime.UtcNow });
        var article = await _a.ArticleService.CreateAsync("Note", "/Y", [], "body");
        await SendAsync();
        _b.Clock.Update(1_000);
        await _b.ArticleService.UpdateAsync(article.Id, "Newer here", null, null, null);
        // The answer is cached from here on.
        (await _b.FolderAccess.GetFullAccessInfoAsync(reader)).allowPaths.Should().Equal("/X");

        var sent = (await EventsAsync(_a)).Count;
        await _a.ArticleService.UpdateAsync(article.Id, "Older", "/X");
        foreach (var evt in (await EventsAsync(_a)).Skip(sent))
            await _b.ApplyFromAsync(_a, evt);

        Strings("SELECT path FROM tbl_folder WHERE status = 'A' AND remote_subscription_id IS NOT NULL").Should().Equal("/X (2)");
        (await _b.FolderAccess.GetFullAccessInfoAsync(reader)).allowPaths.Should().Equal("/X (2)");
    }

    private int _sent;

    private static async Task<List<SyncEvent>> EventsAsync(Node node) => await node.EventLogRepo.GetAfterSequenceAsync(0, 1000);

    /// <summary>Everything A has written since the last time, to B.</summary>
    private async Task SendAsync()
    {
        var events = await EventsAsync(_a);
        foreach (var evt in events.Skip(_sent))
            await _b.ApplyFromAsync(_a, evt);
        _sent = events.Count;
    }

    private List<string> Strings(string sql)
    {
        using var conn = _b.Factory.CreateConnection();
        return conn.Query<string>(sql).ToList();
    }

    private async Task<Guid> MirrorAsync(string path)
    {
        var mirror = new Folder
        {
            Id = Guid.NewGuid(), Path = path, Name = path[1..], Status = "A", RemoteSubscriptionId = Guid.NewGuid(),
            RemoteOriginId = Guid.NewGuid().ToString(), CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow
        };
        await _b.FolderRepo.CreateAsync(mirror);
        return mirror.Id;
    }

    private async Task<int> ReaderAsync()
    {
        using var conn = _b.Factory.CreateConnection();
        return await conn.ExecuteScalarAsync<int>(
            @"INSERT INTO tbl_user (username, display_name, password_hash, role, is_active, created_at)
              VALUES ('reader', 'Reader', 'x', 'user', 1, @at); SELECT last_insert_rowid();", new { at = DateTime.UtcNow });
    }

    /// <summary>A rule of the role "user" kept by path, as a folder deleted for good leaves one.</summary>
    private async Task KeptRuleAsync(string rule, string path, Guid? follows)
    {
        using var conn = _b.Factory.CreateConnection();
        await conn.ExecuteAsync(
            @"INSERT INTO tbl_role_folder_acl_path (role_name, folder_id, follows_id, folder_path, effect, is_read_only, created_at)
              VALUES ('user', @folder, @follows, @path, @effect, @readOnly, @at)",
            new
            {
                folder = Guid.NewGuid().ToString().ToUpperInvariant(), follows = follows?.ToString().ToUpperInvariant() ?? "", path,
                effect = rule == "deny" ? "deny" : "allow", readOnly = rule == "deny" ? 0 : 1, at = DateTime.UtcNow
            });
    }
}
