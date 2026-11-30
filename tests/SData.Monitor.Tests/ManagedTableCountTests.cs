using DuckDB.NET.Data;
using Microsoft.Extensions.Logging.Abstractions;
using SData.Infra.Configuration;
using SData.Store;
using SData.Store.Core;
using Xunit;

namespace SData.Monitor.Tests;

public class ManagedTableCountTests
{
    [Fact]
    public async Task PrefixCounts_MatchManagedTablesBeforeAndAfterDroppingAView()
    {
        var root = Directory.CreateTempSubdirectory("sdata-managed-table-counts-");
        try
        {
            var options = new SystemOptions();
            options.DuckDb.Path = Path.Combine(root.FullName, "prefix-counts.duckdb");
            await using (var connection = new DuckDBConnection($"Data Source={options.DuckDb.Path}"))
            {
                await connection.OpenAsync();
                await using var command = connection.CreateCommand();
                command.CommandText = """
                    CREATE TABLE logs_20261129 (id BIGINT);
                    CREATE TABLE LOGS_20261127 (id BIGINT);
                    CREATE VIEW logs_archive_fixture_20261128 AS SELECT id FROM logs_20261129;
                    """;
                await command.ExecuteNonQueryAsync();
            }

            await using var manager = new DuckDbConnectionManager(options, NullLogger<DuckDbConnectionManager>.Instance);
            await manager.InitializeAsync(threads: 2);
            var day = new DateTimeOffset(2026, 11, 30, 12, 0, 0, TimeSpan.Zero);
            await manager.EnsureDayTablesAsync(TimeTables.LogsPrefix, [day]);
            await manager.EnsureDayTablesAsync(TimeTables.MetricsPrefix, [day]);
            IStoreInfo store = manager;
            IReadOnlyList<string> prefixes = new List<string>
            {
                TimeTables.LogsPrefix, "logs_archive_", TimeTables.MetricsPrefix, "LOGS_", TimeTables.LogsPrefix, "missing_", string.Empty,
            };

            var actual = store.CountTablesByPrefix(prefixes);

            Assert.Equal(prefixes.Select(prefix => store.GetTableNames(prefix).Count).ToArray(), actual);
            Assert.Equal([3, 1, 1, 1, 3, 0], actual.Take(6));
            Assert.Empty(store.CountTablesByPrefix([]));

            await manager.DropTableAsync(TimeTables.Name(TimeTables.LogsPrefix, day));

            var remaining = store.CountTablesByPrefix(prefixes);
            Assert.Equal(prefixes.Select(prefix => store.GetTableNames(prefix).Count).ToArray(), remaining);
            Assert.Equal([2, 1, 1, 1, 2, 0], remaining.Take(6));
            Assert.Equal(actual[6] - 3, remaining[6]);
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }
}
