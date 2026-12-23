using System.Security.Cryptography;
using BeeMemoryBank.Crypto;
using BeeMemoryBank.Sync.DekRotation;
using Dapper;

namespace BeeMemoryBank.Sync.Tests;

/// <summary>Every row that carries a key sealed under the master key follows a rotation, one still under a retired key included.</summary>
public class DekRotationRowsTests : SyncTestFixture
{
    private async Task<Guid> CreateAsync(string title)
    {
        var article = await ArticleService.CreateAsync(title, "/", [], "body of " + title);
        return article.Id;
    }

    private async Task<(byte[] Enc, byte[] Iv)> BodyKeyAsync(Guid id)
    {
        using var conn = Factory.CreateConnection();
        return await conn.QuerySingleAsync<(byte[], byte[])>(
            "SELECT encrypted_dek, dek_iv FROM tbl_article_body WHERE article_id = @id", new { id });
    }

    private async Task<RewrapTally> RotateAsync(int epoch)
    {
        var oldDek = Session.GetMasterDek();
        var newDek = RandomNumberGenerator.GetBytes(32);
        var (_, _, tally) = await DekRewrapper.RewrapAllAsync(
            Factory, Session, oldDek, newDek, epoch, Guid.NewGuid().ToString(), isInitiator: false);
        return tally;
    }

    private static bool Opens(Guid articleId, byte[] enc, byte[] iv, byte[] masterDek)
    {
        try
        {
            Array.Clear(EnvelopeFraming.Article.UnwrapDek(articleId, enc, iv, masterDek));
            return true;
        }
        catch (CryptographicException)
        {
            return false;
        }
    }

    [Fact]
    public async Task ARowStillUnderARetiredKey_IsMovedToTheNewKeyByTheNextRotation()
    {
        await InitService.InitializeAsync("admin", "TestNode", Password);
        await Session.UnlockAsync(Password);
        var id = await CreateAsync("late");
        var firstKeyWrap = await BodyKeyAsync(id);
        await RotateAsync(1);
        // It arrives late from a node that had not rotated: still under the first key.
        using (var conn = Factory.CreateConnection())
            await conn.ExecuteAsync("UPDATE tbl_article_body SET encrypted_dek = @Enc, dek_iv = @Iv WHERE article_id = @id",
                new { firstKeyWrap.Enc, firstKeyWrap.Iv, id });

        var tally = await RotateAsync(2);

        tally.Unreadable.Should().Be(0, "the retired key that opens it is still here");
        var wrap = await BodyKeyAsync(id);
        var current = Session.GetMasterDek();
        Opens(id, wrap.Enc, wrap.Iv, current).Should().BeTrue("the row is on the new key");
    }

    /// <summary>
    /// Bodies, local history, text replaced by another node's edit, conflict copies: after a rotation every one of them is under the new key
    /// and none is gone. The tables are read from the schema, so a table added later is covered or the test says so.
    /// </summary>
    [Fact]
    public async Task EveryKeyedRow_IsUnderTheNewKeyAfterARotation_AndNoneIsLost()
    {
        await InitService.InitializeAsync("admin", "TestNode", Password);
        await Session.UnlockAsync(Password);
        var id = await CreateAsync("history");
        await ArticleService.UpdateAsync(id, "history", "/", [], "second text");
        using (var conn = Factory.CreateConnection())
        {
            await conn.ExecuteAsync("UPDATE tbl_article_version SET replaced_kind = 'replaced' WHERE article_id = @id", new { id });
            await conn.ExecuteAsync(
                @"INSERT INTO tbl_conflict_version (id, article_id, ciphertext, iv, encrypted_dek, dek_iv, source_node_id, lamport_ts, created_at, expires_at)
                  SELECT @copy, b.article_id, x.data, b.iv, b.encrypted_dek, b.dek_iv, @copy, 1, @now, @now
                    FROM tbl_article_body b JOIN tbl_blob x ON x.hash = b.ciphertext_hash WHERE b.article_id = @id",
                new { id, copy = Guid.NewGuid(), now = DateTime.UtcNow.ToString("O") });
        }

        var keyed = await KeyedTablesAsync();
        keyed.Should().Contain(["tbl_article_body", "tbl_article_version", "tbl_conflict_version", "tbl_media"]);
        var before = await CountsAsync(keyed);
        before.Where(c => c.Key != "tbl_media").Should().OnlyContain(c => c.Value > 0);

        var tally = await RotateAsync(1);

        tally.Unreadable.Should().Be(0);
        (await CountsAsync(keyed)).Should().Equal(before);
        var current = Session.GetMasterDek();
        foreach (var table in keyed.Where(t => t != "tbl_media"))
        {
            using var conn = Factory.CreateConnection();
            foreach (var row in await conn.QueryAsync<(Guid Id, byte[] Enc, byte[] Iv)>($"SELECT article_id, encrypted_dek, dek_iv FROM {table}"))
                Opens(row.Id, row.Enc, row.Iv, current).Should().BeTrue($"a row of {table} is under the new key");
        }
    }

    private async Task<List<string>> KeyedTablesAsync()
    {
        using var conn = Factory.CreateConnection();
        return (await conn.QueryAsync<string>(
            @"SELECT m.name FROM sqlite_master m JOIN pragma_table_info(m.name) c
              WHERE m.type = 'table' AND c.name = 'encrypted_dek' AND m.name <> 'tbl_agent' ORDER BY m.name")).ToList();
    }

    private async Task<Dictionary<string, long>> CountsAsync(IEnumerable<string> tables)
    {
        using var conn = Factory.CreateConnection();
        var counts = new Dictionary<string, long>();
        foreach (var table in tables) counts[table] = await conn.ExecuteScalarAsync<long>($"SELECT COUNT(*) FROM {table}");
        return counts;
    }
}
