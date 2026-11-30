using DuckDB.NET.Data;
using Microsoft.Extensions.Logging.Abstractions;
using SData.Infra.Configuration;
using SData.Store.Core;

namespace SData.Store.Tests;

public sealed class RollupBucketBoundaryTests
{
    [Theory]
    [InlineData(0)]
    [InlineData(12)]
    public async Task HourlyBackfillRepairsClosedBucketAndKeepsOpenHourOutAcrossRestart(int hour)
    {
        var directory = Directory.CreateTempSubdirectory("sdata-hourly-rollup-");
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            var token = timeout.Token;
            var options = new SystemOptions();
            options.DuckDb.Path = Path.Combine(directory.FullName, "rollup.duckdb");
            var cutoff = new DateTimeOffset(2026, 11, 29, hour, 0, 0, TimeSpan.Zero);
            var asOf = cutoff.AddMinutes(3);
            var closed = cutoff.AddHours(-1);
            var earlier = closed.AddHours(-1);
            await using (var manager = await OpenAsync(options, token))
            {
                await manager.EnsureDayTablesAsync(TimeTables.MetricsPrefix, [closed, cutoff], token);
                await AppendAsync(manager, closed.AddMinutes(5), 2, token);
                await AppendAsync(manager, closed.AddMinutes(55), 3, token);
                await AppendAsync(manager, cutoff.AddMinutes(1), 1000, token);
                await manager.ExecuteWriteAsync(
                    "INSERT INTO sdata_rollup_watermarks (table_name, watermark_ts) VALUES ($table, $watermark)",
                    [new DuckDBParameter("table", TimeTables.Rollup1hTable), new DuckDBParameter("watermark", cutoff.UtcDateTime)], token);
                await manager.ExecuteWriteAsync(
                    $"""
                    INSERT INTO {TimeTables.Rollup1hTable}
                    VALUES ('fixture', md5(''), NULL, $earlier, 50, 50, 50, 1),
                           ('fixture', md5(''), NULL, $closed, 2, 3, 5, 2),
                           ('fixture', md5(''), NULL, $closed, 3, 3, 3, 1),
                           ('fixture', md5(''), NULL, $open, 1000, 1000, 1000, 1)
                    """,
                    [new DuckDBParameter("earlier", earlier.UtcDateTime), new DuckDBParameter("closed", closed.UtcDateTime),
                        new DuckDBParameter("open", cutoff.UtcDateTime)], token);

                using var service = new RollupService(manager, NullLogger<RollupService>.Instance);
                await service.BackfillAsync(token, asOf);
                Assert.Equal([(earlier.UtcDateTime, 50d, 1L), (closed.UtcDateTime, 5d, 2L)], await ReadBucketsAsync(manager, token));
                await AppendAsync(manager, closed.AddMinutes(58), 7, token);
            }

            await using var restarted = await OpenAsync(options, token);
            using var rollup = new RollupService(restarted, NullLogger<RollupService>.Instance);
            await rollup.BackfillAsync(token, asOf);
            await rollup.BackfillAsync(token, asOf);
            Assert.Equal([(earlier.UtcDateTime, 50d, 1L), (closed.UtcDateTime, 12d, 3L)], await ReadBucketsAsync(restarted, token));
            await rollup.BackfillAsync(token, asOf.AddHours(1));
            Assert.Equal([(earlier.UtcDateTime, 50d, 1L), (closed.UtcDateTime, 12d, 3L), (cutoff.UtcDateTime, 1000d, 1L)],
                await ReadBucketsAsync(restarted, token));
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    private static async Task<DuckDbConnectionManager> OpenAsync(SystemOptions options, CancellationToken token)
    {
        var manager = new DuckDbConnectionManager(options, NullLogger<DuckDbConnectionManager>.Instance);
        try
        {
            await manager.InitializeAsync(token, threads: 2);
            await new DuckDbSchemaBootstrapper(manager, NullLogger<DuckDbSchemaBootstrapper>.Instance).ApplyAsync(token);
            return manager;
        }
        catch
        {
            await manager.DisposeAsync();
            throw;
        }
    }

    private static Task<int> AppendAsync(DuckDbConnectionManager manager, DateTimeOffset timestamp, double value, CancellationToken token)
    {
        var table = TimeTables.Name(TimeTables.MetricsPrefix, timestamp);
        return manager.ExecuteWriteAsync($"INSERT INTO {table} (name, ts, value, kind) VALUES ('fixture', $ts, $value, 'gauge')",
            [new DuckDBParameter("ts", timestamp.UtcDateTime), new DuckDBParameter("value", value)], token);
    }

    private static Task<List<(DateTime Bucket, double Sum, long Count)>> ReadBucketsAsync(DuckDbConnectionManager manager, CancellationToken token)
    {
        return manager.QueryAsync(
            $"""SELECT bucket_ts, "sum", "count" FROM {TimeTables.Rollup1hTable} ORDER BY bucket_ts, "sum" """, null,
            async reader =>
            {
                var buckets = new List<(DateTime Bucket, double Sum, long Count)>();
                while (await reader.ReadAsync(token))
                {
                    buckets.Add((reader.GetDateTime(0), reader.GetDouble(1), reader.GetInt64(2)));
                }

                return buckets;
            }, token);
    }
}
