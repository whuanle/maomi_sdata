using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using SData.Infra.Configuration;
using SData.Settings.Services;
using SData.Store.Core;
using SData.Store.QueryDsl;
using Xunit;

namespace SData.Store.Tests;

/// <summary>活动天表聚合与旧宽表、冻结快照及 Parquet 混查.</summary>
[Collection("content-root-serial")]
public class HotAggregateTests
{
    [Fact]
    public async Task Logs_PreserveJoinMultiplicityAndMixedStorageResults()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"sdata-hot-aggregate-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        var options = new SystemOptions();
        options.DuckDb.Path = Path.Combine(directory, "bench.duckdb");
        var cold = Path.Combine(directory, "cold.parquet").Replace('\\', '/').Replace("'", "''", StringComparison.Ordinal);

        try
        {
            await using var manager = new DuckDbConnectionManager(options, NullLogger<DuckDbConnectionManager>.Instance);
            await manager.InitializeAsync(threads: 2);
            var day = new DateTimeOffset(2025, 3, 10, 0, 0, 0, TimeSpan.Zero);
            var frozenDay = day.AddDays(-1);
            await manager.EnsureDayTablesAsync(TimeTables.LogsPrefix, [frozenDay, day]);

            await manager.ExecuteWriteAsync("""
                INSERT INTO log_data_20250309 (id, ts, service, severity, body)
                VALUES (10, TIMESTAMP '2025-03-09 12:00:00', 'frozen', 'INFO', '');
                CREATE TABLE logs_20250308 AS
                SELECT 20::BIGINT AS id, TIMESTAMP '2025-03-08 12:00:00' AS ts, 'legacy' AS service,
                    'INFO' AS severity, '' AS body, NULL::VARCHAR AS trace_id, NULL::VARCHAR AS span_id,
                    NULL::VARCHAR AS attributes, '{"region":"west"}' AS resource, NULL::VARCHAR AS source;
                INSERT INTO log_res_20250310 VALUES
                    (7, '{"region":"east","rank":4}'), (7, '{"region":"east","rank":2}'),
                    (7, '{"region":"west","rank":3}'), (9, '{"region":"west","rank":10}');
                INSERT INTO log_data_20250310 (id, ts, service, severity, body, resource_id) VALUES
                    (1, TIMESTAMP '2025-03-10 12:00:00', 'hot', 'INFO', '', 7),
                    (2, TIMESTAMP '2025-03-10 12:00:01', 'hot', 'INFO', '', 21),
                    (3, TIMESTAMP '2025-03-10 12:00:02', 'hot', 'INFO', '', NULL),
                    (4, TIMESTAMP '2025-03-10 12:00:03', 'hot', 'INFO', '', 9),
                    (5, TIMESTAMP '2025-03-10 12:00:04', 'hot', 'INFO', '', 7);
                """);
            await manager.ExecuteWriteAsync($"""
                COPY (SELECT * REPLACE (TIMESTAMP '2025-03-07 12:00:00' AS ts, 'cold' AS service)
                      FROM logs_20250308) TO '{cold}' (FORMAT PARQUET)
                """);
            var frozen = await manager.FreezeDayAsync(TimeTables.LogsPrefix, frozenDay, CancellationToken.None);
            Assert.NotNull(frozen);
            var resolved = new ResolvedTables(["logs_20250308", frozen, "logs_20250310"], []) { ColdFiles = [cold] };
            var executor = new QueryDslExecutorService(manager, SystemSettingsProvider.FileOnly(options), new TestResolver(resolved));
            var model = new QueryDslModel
            {
                Range = new QueryRange { From = day.AddDays(-3), To = day.AddHours(12).AddSeconds(4) },
                Aggregations = [new QueryAggregation { Func = "count" }],
                GroupBy = ["service"],
                Sort = [new QuerySort { Field = "count", Desc = true }],
            };

            var sql = QueryDslCompiler.Compile(model, DataDomain.Logs, resolved, manager.FindHotResourceTables).Sql;
            Assert.Contains("FROM log_data_20250310", sql, StringComparison.Ordinal);
            Assert.Contains("FROM logs_20250308", sql, StringComparison.Ordinal);
            Assert.Contains($"FROM {frozen}", sql, StringComparison.Ordinal);
            Assert.Contains("read_parquet", sql, StringComparison.Ordinal);
            var response = await executor.ExecuteAsync(model, DataDomain.Logs);
            Assert.Equal(3, response.TablesScanned);
            var counts = response.Rows.ToDictionary(row => Assert.IsType<string>(row["service"]), row => Assert.IsType<long>(row["count"]));
            Assert.Equal(4, counts.Count);
            Assert.Equal(6, counts["hot"]);
            Assert.Equal(1, counts["legacy"]);
            Assert.Equal(1, counts["frozen"]);
            Assert.Equal(1, counts["cold"]);

            model.GroupBy = [];
            model.Filters = [new QueryFilter { Field = "resource.region", Op = "eq", Value = JsonSerializer.SerializeToElement("east") }];
            Assert.DoesNotContain("duplicate_resource_id",
                QueryDslCompiler.Compile(model, DataDomain.Logs, resolved, manager.FindHotResourceTables).Sql, StringComparison.Ordinal);
            Assert.Equal(2L, Assert.Single((await executor.ExecuteAsync(model, DataDomain.Logs)).Rows)["count"]);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Theory]
    [InlineData("duration_us", true)]
    [InlineData("resource.cpu", false)]
    public void Traces_UsesCompanionsOnlyWhenAggregateCanIgnoreResource(string field, bool usesCompanions)
    {
        var day = new DateTimeOffset(2025, 3, 10, 0, 0, 0, TimeSpan.Zero);
        var model = new QueryDslModel
        {
            Range = new QueryRange { From = day, To = day.AddDays(1) },
            Bucket = new QueryBucket { Step = "1h", Func = "avg", Field = field },
        };
        var resolved = new ResolvedTables(["traces_20250310"], []);
        var compiled = QueryDslCompiler.Compile(model, DataDomain.Traces, resolved,
            (_, _) => ("trace_data_20250310", "trace_res_20250310"));

        Assert.Equal(usesCompanions, compiled.Sql.Contains("duplicate_resource_id", StringComparison.Ordinal));
    }

    private sealed class TestResolver(ResolvedTables tables) : ITableResolver
    {
        public Task<ResolvedTables> ResolveAsync(DataDomain domain, DateTimeOffset from, DateTimeOffset to, string? searchKeyword = null,
            CancellationToken cancellationToken = default) => Task.FromResult(tables);
    }
}
