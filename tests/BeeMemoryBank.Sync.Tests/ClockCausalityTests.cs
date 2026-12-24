using BeeMemoryBank.Core.Models;

namespace BeeMemoryBank.Sync.Tests;

/// <summary>
/// What a node writes carries a higher Lamport time than everything it already holds. Folder operations and article
/// writes are put in order by that time.
/// </summary>
public class ClockCausalityTests : IAsyncLifetime
{
    private sealed class Node : SyncTestFixture { }

    private const string Password = "syncTestPassword";
    private readonly Node _node = new();

    public async Task InitializeAsync()
    {
        await _node.InitializeAsync();
        await _node.InitService.InitializeAsync("admin", "A", Password);
        await _node.Session.UnlockAsync(Password);
    }

    public Task DisposeAsync() => _node.DisposeAsync();

    /// <summary>
    /// Another process on the same database (the command line beside a running server) has a clock of its own: what it
    /// wrote is in the log, and this process has to count from there.
    /// </summary>
    private async Task WrittenElsewhereAsync(long lamportTs)
    {
        var identity = (await _node.NodeRepo.GetAsync())!;
        await _node.EventLogRepo.AppendAsync(new SyncEvent
        {
            EventId = Guid.NewGuid(), NodeId = identity.NodeId, LamportTs = lamportTs, EventType = "comment_delete",
            Payload = "{}", Signature = new byte[64], ProtocolVersion = 1, CreatedAt = DateTime.UtcNow
        });
    }

    private async Task<long> NewestOfAsync(string eventType) =>
        (await _node.EventLogRepo.GetAfterSequenceAsync(0, 1000)).Last(e => e.EventType == eventType).LamportTs;

    [Fact]
    public async Task A_folder_operation_is_above_what_another_process_wrote()
    {
        var folder = await _node.FolderService.CreateAsync("/P");
        await WrittenElsewhereAsync(500);

        await _node.FolderService.RenameAsync(folder.Id, "Q");

        (await NewestOfAsync("folder_rename")).Should().BeGreaterThan(500);
    }

    [Fact]
    public async Task An_article_write_is_above_what_another_process_wrote()
    {
        var article = await _node.ArticleService.CreateAsync("one", "/P", [], "text");
        await WrittenElsewhereAsync(500);

        await _node.ArticleService.UpdateAsync(article.Id, title: "two");

        (await NewestOfAsync("article_update")).Should().BeGreaterThan(500);
    }
}
