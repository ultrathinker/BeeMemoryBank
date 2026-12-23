using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using BeeMemoryBank.Core.Interfaces;
using BeeMemoryBank.Core.Services;
using BeeMemoryBank.Search.Indexing;
using BeeMemoryBank.Sync;
using Microsoft.Extensions.DependencyInjection;

namespace BeeMemoryBank.Integration.Tests;

/// <summary>
/// After the database was replaced, the search answers for the content that is there now - not for the one that was, neither from the index in
/// memory, nor from its segments on disk, nor from a result it had ready - before and after a restart.
/// </summary>
[Collection(HeavyOperationCollection.Name)]
public sealed class RestoreSearchTests
{
    private const string Password = "AdminPass123";

    // Every article is sealed into a segment of its own at once, so the index is also on disk, as it is on a node with much content.
    private static void SealAtOnce(IServiceCollection services) => services.AddSingleton(_ => new IndexBuilder(hotBufferSealThreshold: 1));

    [Theory]
    [InlineData("standalone")]
    [InlineData("network")]
    public async Task A_word_of_the_replaced_content_is_not_found_and_one_of_the_restored_content_is(string mode)
    {
        using var node = SealedApiNode.PlainOver(Path.Combine(Path.GetTempPath(), "bmb_restore_search_" + Guid.NewGuid().ToString("N")), SealAtOnce);
        Directory.CreateDirectory(node.Dir);
        var client = node.Client();
        (await client.PostAsJsonAsync("/api/init/standalone", new { adminUsername = "admin", displayName = "SearchNode", password = Password, passwordHint = "A test hint" })).EnsureSuccessStatusCode();
        (await client.PostAsJsonAsync("/api/session/unlock", new { password = Password })).EnsureSuccessStatusCode();
        var created = await client.PostAsJsonAsync("/api/articles", new { title = "Notes", treePath = "/Work", content = "the alphaword was written first" });
        created.EnsureSuccessStatusCode();
        var id = (await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();
        await IndexAsync(node);
        var snapshot = await client.PostAsync("/api/snapshots", null);
        snapshot.EnsureSuccessStatusCode();
        var fileName = (await snapshot.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("fileName").GetString();
        (await client.PutAsJsonAsync($"/api/articles/{id}", new { content = "the bravoword replaced it" })).EnsureSuccessStatusCode();
        await IndexAsync(node);
        (await FoundAsync(client, "bravoword")).Should().ContainSingle();

        await RestoreAsync(client, fileName!, mode);
        (await client.PostAsJsonAsync("/api/session/unlock", new { password = Password })).EnsureSuccessStatusCode();
        await IndexAsync(node);

        (await FoundAsync(client, "bravoword")).Should().BeEmpty("that content is not there any more");
        (await FoundAsync(client, "alphaword")).Should().Equal(id);

        node.Restart();
        var again = node.Client();
        (await again.PostAsJsonAsync("/api/session/unlock", new { password = Password })).EnsureSuccessStatusCode();
        await IndexAsync(node);

        (await FoundAsync(again, "bravoword")).Should().BeEmpty("nothing on disk says it either");
        (await FoundAsync(again, "alphaword")).Should().Equal(id);
    }

    // The rebuild of the index fails after the database was replaced (here: its list of segments cannot be emptied). Nothing of the replaced
    // content may be answered with, in this process or after a restart, until the rebuild succeeds.
    [Theory]
    [InlineData("standalone")]
    [InlineData("network")]
    public async Task While_the_index_cannot_be_rebuilt_the_replaced_content_is_not_found(string mode)
    {
        using var node = SealedApiNode.PlainOver(Path.Combine(Path.GetTempPath(), "bmb_restore_search_" + Guid.NewGuid().ToString("N")), SealAtOnce);
        Directory.CreateDirectory(node.Dir);
        var client = node.Client();
        (await client.PostAsJsonAsync("/api/init/standalone", new { adminUsername = "admin", displayName = "SearchNode", password = Password, passwordHint = "A test hint" })).EnsureSuccessStatusCode();
        (await client.PostAsJsonAsync("/api/session/unlock", new { password = Password })).EnsureSuccessStatusCode();
        var created = await client.PostAsJsonAsync("/api/articles", new { title = "Notes", treePath = "/Work", content = "the alphaword was written first" });
        created.EnsureSuccessStatusCode();
        var id = (await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();
        await IndexAsync(node);
        const string Block = "CREATE TRIGGER block_index BEFORE DELETE ON tbl_search_index_manifest BEGIN SELECT RAISE(ABORT, 'blocked'); END";
        // A restore of this node brings the database of the snapshot, a network restore keeps this table: the trigger goes where it will be then.
        if (mode == "standalone") Execute(node, Block);
        var snapshot = await client.PostAsync("/api/snapshots", null);
        snapshot.EnsureSuccessStatusCode();
        var fileName = (await snapshot.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("fileName").GetString();
        (await client.PutAsJsonAsync($"/api/articles/{id}", new { content = "the bravoword replaced it" })).EnsureSuccessStatusCode();
        await IndexAsync(node);
        if (mode == "network") Execute(node, Block);
        (await FoundAsync(client, "bravoword")).Should().ContainSingle();

        await RestoreAsync(client, fileName!, mode);
        (await client.PostAsJsonAsync("/api/session/unlock", new { password = Password })).EnsureSuccessStatusCode();

        (await FoundAsync(client, "bravoword")).Should().BeEmpty("the memory forgot it, whatever the database could write");
        await IndexAsync(node);
        (await FoundAsync(client, "bravoword")).Should().BeEmpty();
        (await FoundAsync(client, "alphaword")).Should().Equal(id);

        node.Restart();
        // With nothing indexing behind the test's back, what the start itself took up is visible.
        await node.Services.GetRequiredService<PendingIndexProcessor>().StopAsync(CancellationToken.None);
        var again = node.Client();
        (await again.PostAsJsonAsync("/api/session/unlock", new { password = Password })).EnsureSuccessStatusCode();
        using (var scope = node.Services.CreateScope())
        {
            scope.ServiceProvider.GetRequiredService<CallerScopeHolder>().Scope = SystemCallerScope.Instance;
            var answer = await scope.ServiceProvider.GetRequiredService<SearchService>().SearchWebContentAsync("alphaword");
            answer.IndexBuilding.Should().BeTrue("the answer says that the index is behind");
            answer.Articles.Select(a => a.Id).Should().Equal([id], "and is read from the content that is there");
        }

        await IndexAsync(node);
        (await FoundAsync(again, "bravoword")).Should().BeEmpty("the segments of before are not taken up again");
        (await FoundAsync(again, "alphaword")).Should().Equal(id);

        // The cause is gone: the next start finishes the rebuild.
        Execute(node, "DROP TRIGGER block_index");
        node.Restart();
        var last = node.Client();
        (await last.PostAsJsonAsync("/api/session/unlock", new { password = Password })).EnsureSuccessStatusCode();
        await IndexAsync(node);
        DatabaseReplaced.IsPending(node.Dir).Should().BeFalse();
        (await FoundAsync(last, "bravoword")).Should().BeEmpty();
        (await FoundAsync(last, "alphaword")).Should().Equal(id);
    }

    private static void Execute(SealedApiNode node, string sql)
    {
        using var scope = node.Services.CreateScope();
        using var c = scope.ServiceProvider.GetRequiredService<IDbConnectionFactory>().CreateConnection();
        using var command = c.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }

    private static async Task RestoreAsync(HttpClient client, string fileName, string mode)
    {
        if (mode == "standalone")
        {
            var restored = await client.PostAsJsonAsync("/api/snapshots/restore", new { fileName, masterPassword = Password, createBackupFirst = false, mode });
            restored.StatusCode.Should().Be(HttpStatusCode.OK, await restored.Content.ReadAsStringAsync());
            return;
        }

        var started = await client.PostAsJsonAsync("/api/snapshots/restore-network", new { fileName, masterPassword = Password });
        started.StatusCode.Should().Be(HttpStatusCode.Accepted, await started.Content.ReadAsStringAsync());
        await WaitForRestoreAsync(client);
    }

    private static Task<int> IndexAsync(SealedApiNode node) =>
        node.Services.GetRequiredService<PendingIndexProcessor>().DrainAllPendingAsync(CancellationToken.None);

    private static async Task<List<Guid>> FoundAsync(HttpClient client, string word)
    {
        var result = await SealedApiNode.GetJsonAsync(client, $"/api/search?content=true&q={word}");
        return result.GetProperty("articles").EnumerateArray().Select(a => a.GetProperty("id").GetGuid()).ToList();
    }

    private static async Task WaitForRestoreAsync(HttpClient client)
    {
        var last = "";
        for (var i = 0; i < 300; i++)
        {
            var progress = await SealedApiNode.GetJsonAsync(client, "/api/snapshots/restore/progress");
            last = progress.GetProperty("currentStep").ToString();
            if (last is "Completed" or "Failed") break;
            await Task.Delay(100);
        }
        last.Should().Be("Completed");
    }
}
