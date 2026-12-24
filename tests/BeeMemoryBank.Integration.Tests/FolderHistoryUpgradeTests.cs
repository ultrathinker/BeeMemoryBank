using BeeMemoryBank.Core.Services;
using BeeMemoryBank.Storage.Sealed;
using BeeMemoryBank.Storage.Sqlite;
using BeeMemoryBank.Vault.Sealed;
using Dapper;
using Microsoft.Data.Sqlite;

namespace BeeMemoryBank.Integration.Tests;

/// <summary>
/// The first start after the update on a database of release 2.13.0: folders nobody created by name, deleted folders and a
/// trash. The folder history is taken from what is there, and nothing a person sees changes.
/// </summary>
public sealed class FolderHistoryUpgradeTests
{
    [Fact]
    public async Task A_database_of_release_2_13_is_taken_into_the_folder_history_as_it_stands()
    {
        var dir = await PreUpdateCopyTests.ANodeOfTheVersionBeforeAsync();
        try
        {
            var database = Path.Combine(dir, VaultStoreFiles.Database);
            List<string> folders, articles;
            using (var factory = new DbConnectionFactory(database))
            {
                using var conn = factory.CreateConnection();
                await conn.ExecuteAsync(PreHistoryBank.WithoutTheHistory + PreHistoryBank.TheLedgerToo);
                await PreHistoryBank.FillAsync(conn);
                folders = (await conn.QueryAsync<string>(PreHistoryBank.Folders)).ToList();
                articles = (await conn.QueryAsync<string>(PreHistoryBank.ArticlesBefore)).ToList();
            }
            SqliteConnection.ClearAllPools();

            PreUpdateCopyTests.Start(dir);

            var copy = Path.Combine(PreUpdateCopyTests.Copies(dir).Should().ContainSingle().Which, VaultStoreFiles.Database);
            using (var before = new SqliteConnection($"Data Source={copy};Mode=ReadOnly;Pooling=False"))
            {
                before.Open();
                before.ExecuteScalar<long>("SELECT COUNT(*) FROM sqlite_master WHERE name = 'tbl_folder_use'").Should().Be(0);
                (await before.QueryAsync<string>(PreHistoryBank.Folders)).Should().Equal(folders, "the copy is of the database before the update");
            }

            using (var factory = new DbConnectionFactory(database))
            {
                async Task<(List<string> Folders, List<string> Articles)> Read()
                {
                    using var conn = factory.CreateConnection();
                    return ((await conn.QueryAsync<string>(PreHistoryBank.Folders)).ToList(),
                        (await conn.QueryAsync<string>(PreHistoryBank.ArticlesAfter)).ToList());
                }

                async Task<List<string>> Inputs()
                {
                    using var conn = factory.CreateConnection();
                    return (await conn.QueryAsync<string>(
                        @"SELECT kind || ' ' || subject || ' ' || lamport_ts FROM tbl_name_operation
                          UNION ALL SELECT kind || ' ' || path || ' ' || lamport_ts FROM tbl_folder_use ORDER BY 1")).ToList();
                }

                var updated = await Read();
                updated.Folders.Should().Equal(folders);
                updated.Articles.Should().Equal(articles);

                var taken = await Inputs();
                SqliteConnection.ClearAllPools();
                PreUpdateCopyTests.Start(dir);
                (await Inputs()).Should().Equal(taken, "the next start takes nothing over again");
                var again = await Read();
                again.Folders.Should().Equal(folders);
                again.Articles.Should().Equal(articles);

                await new FolderRepository(factory, new CallerScopeHolder()).RebuildFoldersAsync();
                var computed = await Read();
                computed.Folders.Should().Equal(folders, "computing from the history taken over changes nothing");
                computed.Articles.Should().Equal(articles);
            }
        }
        finally { PreUpdateCopyTests.CleanUp(dir); }
    }
}
