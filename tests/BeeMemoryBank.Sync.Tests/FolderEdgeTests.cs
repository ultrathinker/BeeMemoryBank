using System.Text.Json;
using BeeMemoryBank.Core.Models;
using Dapper;

namespace BeeMemoryBank.Sync.Tests;

/// <summary>Folders at the edges of the rules: what a purge leaves to arrive, and a folder shown under a numbered name.</summary>
public class FolderEdgeTests : IAsyncLifetime
{
    private sealed class Node : SyncTestFixture { }

    private readonly Node _a = new();
    private readonly Node _writer = new();
    private readonly Node _first = new();
    private readonly Node _second = new();
    private const string Password = "syncTestPassword";

    private Node[] All => [_a, _writer, _first, _second];

    public async Task InitializeAsync()
    {
        foreach (var node in All)
        {
            await node.InitializeAsync();
            await node.InitService.InitializeAsync("admin", "Node", Password);
            await node.Session.UnlockAsync(Password);
        }
        foreach (var node in All)
            foreach (var other in All.Where(o => o != node))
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
        foreach (var node in All) await node.DisposeAsync();
    }

    [Fact]
    public async Task AWriteThatArrivesAfterThePurgeOfItsFolder_LeavesTheSameTagsAsOneThatCameBefore()
    {
        var folder = await _a.FolderService.CreateAsync("/X");
        var made = await EventsAsync(_a);
        await ApplyAsync(_writer, _a, made);
        var written = (await EventsAsync(_writer)).Count;
        await _writer.ArticleService.CreateAsync("Note", "/X", ["only-here"], "body");
        var write = (await EventsAsync(_writer)).Skip(written).ToList();

        // Purged above the write, by a node that has not seen it.
        _a.Clock.Update(1_000);
        var preview = (await _a.HardDeleteService.PreviewFolderAsync(folder.Id, CancellationToken.None))!;
        await _a.HardDeleteService.DeleteFolderAsync(folder.Id, preview.Status, preview.Token, 1, null, CancellationToken.None);
        var purge = (await EventsAsync(_a)).Where(e => e.EventType == EventTypes.HardDelete).ToList();

        await ApplyAsync(_first, _a, made);
        await ApplyAsync(_first, _writer, write);
        await ApplyAsync(_first, _a, purge);
        await ApplyAsync(_second, _a, made);
        await ApplyAsync(_second, _a, purge);
        await ApplyAsync(_second, _writer, write);

        const string tags = "SELECT name FROM tbl_concept_tag ORDER BY name";
        const string used = "SELECT kind || ' ' || subject FROM tbl_name_operation WHERE kind LIKE 'tag%' ORDER BY 1";
        Strings(_second, used).Should().Equal(Strings(_first, used));
        Strings(_second, tags).Should().Equal(Strings(_first, tags));
    }

    [Fact]
    public async Task AFolderShownWithANumber_MovesUnderItsOwnName_AndTheEventSaysWhereItStands()
    {
        await _a.FolderService.CreateAsync("/New");
        await ApplyAsync(_writer, _a, await EventsAsync(_a));
        var other = await _writer.FolderService.CreateAsync("/Old");
        await _writer.FolderService.RenameAsync(other.Id, "Reports");
        _a.Clock.Update(1_000);
        await _a.FolderService.CreateAsync("/Reports");
        await ApplyAsync(_writer, _a, (await EventsAsync(_a)).Skip(1).ToList());
        Guid numbered;
        using (var conn = _writer.Factory.CreateConnection())
            numbered = (await _writer.FolderRepo.GetByPathAsync("/Reports (2)"))!.Id;

        // Under the parent it has: nothing to move.
        var before = (await EventsAsync(_writer)).Count;
        (await _writer.FolderService.MoveAsync(numbered, "/")).Should().Be("/Reports (2)");
        (await EventsAsync(_writer)).Count.Should().Be(before);

        (await _writer.FolderService.MoveAsync(numbered, "/New")).Should().Be("/New/Reports");

        var moved = JsonSerializer.Deserialize<FolderRenamePayload>(
            (await EventsAsync(_writer)).Last(e => e.EventType == EventTypes.FolderRename).Payload)!;
        moved.NewPath.Should().Be("/New/Reports");
        (await _writer.FolderRepo.GetByIdAsync(numbered))!.Path.Should().Be("/New/Reports");
    }

    [Theory]
    [InlineData("/")]
    [InlineData("//")]
    public async Task TheRoot_IsNotAFolderToCreate_AndNothingIsSentAboutIt(string path)
    {
        var sent = (await EventsAsync(_a)).Count;

        var create = async () => await _a.FolderService.CreateAsync(path);

        await create.Should().ThrowAsync<InvalidOperationException>().WithMessage("*root*");
        (await EventsAsync(_a)).Count.Should().Be(sent);
        Strings(_a, "SELECT kind FROM tbl_name_operation WHERE subject = '/'").Should().BeEmpty();
    }

    private static async Task<List<SyncEvent>> EventsAsync(Node node) => await node.EventLogRepo.GetAfterSequenceAsync(0, 1000);

    private static async Task ApplyAsync(Node to, Node from, IReadOnlyCollection<SyncEvent> events)
    {
        foreach (var evt in events)
            await to.ApplyFromAsync(from, evt);
    }

    private static List<string> Strings(Node node, string sql)
    {
        using var conn = node.Factory.CreateConnection();
        return conn.Query<string>(sql).ToList();
    }
}
