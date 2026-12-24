using BeeMemoryBank.Api.Services.Recovery;
using BeeMemoryBank.Storage.Sqlite;
using Dapper;
using Microsoft.Data.Sqlite;

namespace BeeMemoryBank.Integration.Tests;

/// <summary>Where the clock of a node restored from recovery material starts: above everything the baseline holds.</summary>
public sealed class RecoveryRestoreClockTests
{
    [Fact]
    public async Task The_trace_of_a_permanent_deletion_counts_for_the_clock()
    {
        using var factory = DbConnectionFactory.CreateInMemory($"restore_clock_{Guid.NewGuid():N}");
        await new MigrationRunner(factory).RunMigrationsAsync();
        using var conn = (SqliteConnection)factory.CreateConnection();
        await conn.ExecuteAsync(
            "INSERT INTO tbl_hard_delete_audit (occurred_at, entity_type, entity_identifier, lamport_ts) VALUES ('2026-01-01', 'folder', '/Old', 5000)");

        (await RecoveryRestoreService.MaxLamportAsync(conn)).Should().Be(5000);
    }
}
