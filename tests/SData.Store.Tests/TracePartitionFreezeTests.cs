using DuckDB.NET.Data;
using Microsoft.Extensions.Logging.Abstractions;
using SData.Infra.Configuration;
using SData.Infra.Services;
using SData.Store.Core;
using SData.Store.Models;
using Xunit;

namespace SData.Store.Tests;

[Collection("content-root-serial")]
public class TracePartitionFreezeTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Freeze_TracesRetainResourcesAndRecreatedHotPartitionGetsItsOwnIndex(bool traceIndex)
    {
        var directory = Directory.CreateTempSubdirectory("sdata-trace-freeze-").FullName;
        try
        {
            var day = DateTimeOffset.UtcNow.AddDays(-2);
            var options = new SystemOptions
            {
                DuckDb = { Path = Path.Combine(directory, "freeze.duckdb") },
                Ingest = { TraceIndexEnabled = traceIndex },
            };
            var tuning = new TuningState();
            var ids = new DefaultIdProvider(1);
            await using var manager = new DuckDbConnectionManager(options, NullLogger<DuckDbConnectionManager>.Instance);
            await manager.InitializeAsync(threads: 2);
            using var writer = new IngestWriterService(new IngestBuffer(tuning), manager, tuning, new ResourceInterner(ids), ids, NullLogger<IngestWriterService>.Instance);
            var dataTable = TimeTables.DataTableName(TimeTables.TracesPrefix, day);
            var hotView = TimeTables.Name(TimeTables.TracesPrefix, day);
            const string resource = """{"deployment.environment":"test"}""";

            Task WriteAsync(string traceId) => writer.FlushAsync(
                [new IngestItem(IngestKind.Trace, new SpanRecord { Timestamp = day, TraceId = traceId, SpanId = "abc", ResourceJson = resource })], default);

            Task<long> CountIndexesAsync(string table) => manager.QueryAsync(
                "SELECT count(*) FROM duckdb_indexes() WHERE table_name = $table",
                [new DuckDBParameter("table", table)],
                async reader => { await reader.ReadAsync(); return reader.GetInt64(0); });

            Task<string> ReadAsync(string view) => manager.QueryAsync($"SELECT trace_id || ':' || resource FROM {view}", null, async reader =>
            {
                Assert.True(await reader.ReadAsync());
                var value = reader.GetString(0);
                Assert.False(await reader.ReadAsync());
                return value;
            });

            await WriteAsync("before");
            Assert.Equal(traceIndex ? 1 : 0, await CountIndexesAsync(dataTable));

            if (traceIndex)
            {
                var extraIndex = dataTable + "_test_span_idx";
                await manager.ExecuteWriteAsync($"CREATE INDEX {extraIndex} ON {dataTable} (span_id)");
                await Assert.ThrowsAsync<DuckDBException>(() => manager.FreezeDayAsync(TimeTables.TracesPrefix, day, default));
                Assert.Equal(2, await CountIndexesAsync(dataTable));
                Assert.Equal($"before:{resource}", await ReadAsync(hotView));
                await manager.ExecuteWriteAsync($"DROP INDEX {extraIndex}");
            }

            var snapshot = await manager.FreezeDayAsync(TimeTables.TracesPrefix, day, default);
            Assert.NotNull(snapshot);
            var (frozenData, _) = TimeTables.ArchiveCompanions(TimeTables.TracesPrefix, snapshot);
            Assert.Equal(0, await CountIndexesAsync(frozenData));
            Assert.Equal($"before:{resource}", await ReadAsync(snapshot));

            await WriteAsync("late");
            Assert.Equal(traceIndex ? 1 : 0, await CountIndexesAsync(dataTable));
            Assert.Equal($"late:{resource}", await ReadAsync(hotView));
            Assert.Equal($"before:{resource}", await ReadAsync(snapshot));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }
}
