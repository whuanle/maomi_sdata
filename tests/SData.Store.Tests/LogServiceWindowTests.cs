using DuckDB.NET.Data;
using Microsoft.Extensions.Logging.Abstractions;
using SData.Infra.Configuration;
using SData.Store.Core;
using SData.Store.QueryDsl;
using Xunit;

namespace SData.Store.Tests;

/// <summary>服务名发现的本地滚动窗口与归档交接.</summary>
[Collection("content-root-serial")]
public class LogServiceWindowTests
{
    [Fact]
    public async Task ListServicesAsync_UsesVisiblePartitionsInTimeWindow()
    {
        var directory = Directory.CreateTempSubdirectory("sdata-log-services-").FullName;
        var options = new SystemOptions { DuckDb = { Path = Path.Combine(directory, "store.duckdb") } };
        try
        {
            await using var manager = new DuckDbConnectionManager(options, NullLogger<DuckDbConnectionManager>.Instance);
            await manager.InitializeAsync(threads: 2);
            var now = DateTimeOffset.UtcNow;
            var current = now.AddMinutes(-2);
            var rangeStart = now.AddHours(-71);
            var inFlight = now.AddHours(-34);
            var published = now.AddHours(-49);
            await WriteServiceAsync(manager, current, "current");
            await WriteServiceAsync(manager, current, "current");
            await WriteServiceAsync(manager, inFlight, "in-flight");
            await manager.FreezeDayAsync(TimeTables.LogsPrefix, inFlight, CancellationToken.None);
            await WriteServiceAsync(manager, published, "published");
            var snapshot = await manager.FreezeDayAsync(TimeTables.LogsPrefix, published, CancellationToken.None);
            Assert.NotNull(snapshot);
            manager.HidePublishedSnapshot(snapshot);
            await WriteServiceAsync(manager, rangeStart, "near-window-start");
            await WriteServiceAsync(manager, now.AddHours(2), "outside-future-tolerance");

            for (var index = 4; index <= 7; index++)
            {
                var outside = now.AddDays(-index);
                await WriteServiceAsync(manager, outside, $"outside-{index}");
                await manager.FreezeDayAsync(TimeTables.LogsPrefix, outside, CancellationToken.None);
            }

            var store = new LogStore(manager, options, new UnusedResolver());
            Assert.Equal(["current", "in-flight", "near-window-start"], await store.ListServicesAsync());
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    private static async Task WriteServiceAsync(DuckDbConnectionManager manager, DateTimeOffset timestamp, string service)
    {
        await manager.EnsureDayTablesAsync(TimeTables.LogsPrefix, [timestamp]);
        var data = TimeTables.DataTableName(TimeTables.LogsPrefix, timestamp);
        await manager.ExecuteWriteAsync($"INSERT INTO {data} (ts, service, severity, body) VALUES ($ts, $service, 'INFO', '')",
            [new DuckDBParameter("ts", timestamp.UtcDateTime), new DuckDBParameter("service", service)]);
    }

    private sealed class UnusedResolver : ITableResolver
    {
        public Task<ResolvedTables> ResolveAsync(DataDomain domain, DateTimeOffset from, DateTimeOffset to, string? searchKeyword = null,
            CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }
}
