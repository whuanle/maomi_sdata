using DuckDB.NET.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using SData.Database;
using SData.Infra;
using SData.Infra.Configuration;
using SData.Settings.Services;
using SData.Store.Core;

namespace SData.Store.Tests;

[Collection("content-root-serial")]
public sealed class ArchiveSweepIsolationTests
{
    private static readonly DateTimeOffset Day = new DateTimeOffset(DateTime.UtcNow.Date, TimeSpan.Zero).AddDays(-3);

    [Fact]
    public async Task FailedBatchDefersSameDayAndCompletesIndependentCandidates()
    {
        await using var fixture = new ArchiveFixture();
        await fixture.AddMetricAsync(Day, 10);
        var snapshot = await fixture.FreezeMetricsAsync(Day);
        await fixture.AddMetricAsync(Day, 20);
        await fixture.AddMetricAsync(Day.AddDays(1), 30);
        await fixture.AddTelemetryAsync(Day);
        var blocker = await fixture.BlockAsync("metrics", TimeTables.ArchiveId(snapshot));

        await Assert.ThrowsAnyAsync<IOException>(() => fixture.Archive.RunOnceAsync(default));

        var otherDay = Assert.Single(await fixture.Ledger.GetAsync("metrics"));
        var telemetry = Assert.Single(await fixture.Ledger.GetAsync("iot"));
        Assert.Equal(30, await fixture.ReadParquetAsync(otherDay.ObjectKey, "value"));
        Assert.Equal(42, await fixture.ReadParquetAsync(telemetry.ObjectKey, "num_value"));
        Assert.Empty(fixture.Manager.GetManagedTables(TimeTables.IotPrefix));
        Assert.Equal(1, await fixture.Manager.CountAsync(snapshot, default));
        Assert.Equal(1, await fixture.Manager.CountAsync(TimeTables.Name(TimeTables.MetricsPrefix, Day), default));
        Assert.Equal(2, fixture.Manager.GetManagedTables(TimeTables.MetricsPrefix).Count);
        Assert.Equal(2, fixture.Manager.Snapshot.Counters.Single(item => item.Name == "sdata_archive_rows_total").Value);

        File.Delete(blocker);
        Assert.Equal(2, await fixture.Archive.RunOnceAsync(default));
        var metrics = await fixture.Ledger.GetAsync("metrics");
        Assert.Equal(3, metrics.Count);
        Assert.Contains(metrics, row => row.ObjectKey == otherDay.ObjectKey);
        Assert.Equal(telemetry.ObjectKey, Assert.Single(await fixture.Ledger.GetAsync("iot")).ObjectKey);
        Assert.Equal(0, await fixture.Archive.RunOnceAsync(default));
    }

    [Fact]
    public async Task MultipleFailedBatchesAreReportedTogether()
    {
        await using var fixture = new ArchiveFixture();
        await fixture.AddMetricAsync(Day, 10);
        await fixture.AddMetricAsync(Day.AddDays(1), 20);
        await fixture.AddTelemetryAsync(Day);
        var blocker = await fixture.BlockAsync("metrics");

        var error = await Assert.ThrowsAsync<AggregateException>(() => fixture.Archive.RunOnceAsync(default));
        Assert.Equal(2, error.InnerExceptions.Count);
        Assert.All(error.InnerExceptions, failure => Assert.IsAssignableFrom<IOException>(failure));
        Assert.Empty(await fixture.Ledger.GetAsync("metrics"));
        Assert.All(fixture.Manager.GetManagedTables(TimeTables.MetricsPrefix), table => Assert.True(TimeTables.IsArchive(table)));
        Assert.Single(await fixture.Ledger.GetAsync("iot"));

        File.Delete(blocker);
        Assert.Equal(2, await fixture.Archive.RunOnceAsync(default));
    }

    [Fact]
    public async Task CanceledSweepStopsBeforeFreezingAnotherDay()
    {
        await using var fixture = new ArchiveFixture();
        await fixture.AddMetricAsync(Day, 10);
        var snapshot = await fixture.FreezeMetricsAsync(Day);
        await fixture.AddMetricAsync(Day.AddDays(1), 20);

        using var cancel = new CancellationTokenSource();
        using (await fixture.Manager.ReadSourcesAsync(default))
        {
            var sweep = fixture.Archive.RunOnceAsync(cancel.Token);
            Assert.False(sweep.IsCompleted);
            await cancel.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await sweep);
        }

        Assert.Empty(await fixture.Ledger.GetAsync("metrics"));
        var tables = fixture.Manager.GetManagedTables(TimeTables.MetricsPrefix);
        Assert.Contains(snapshot, tables);
        Assert.Contains(TimeTables.Name(TimeTables.MetricsPrefix, Day.AddDays(1)), tables);
        Assert.Equal(2, await fixture.Archive.RunOnceAsync(default));
    }

    private sealed class ArchiveFixture : IAsyncDisposable
    {
        private readonly string _previousRoot = AppConst.ContentRoot;
        private readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory("sdata-archive-sweep-");
        private readonly ServiceProvider _services;

        public ArchiveFixture()
        {
            AppConst.ContentRoot = _directory.FullName;
            var options = new SystemOptions();
            options.DuckDb.Path = Path.Combine(_directory.FullName, "archive.duckdb");
            options.Retention.Metrics.HotDays = 1;
            options.Retention.Metrics.ColdDays = 30;
            options.Retention.Iot.HotDays = 1;
            options.Retention.Iot.ColdDays = 30;
            var sqlite = Path.Combine(_directory.FullName, "ledger.db");
            _services = new ServiceCollection()
                .AddDbContext<DatabaseContext>(db => db.UseSqlite($"Data Source={sqlite};Pooling=False"))
                .BuildServiceProvider();
            var scopes = _services.GetRequiredService<IServiceScopeFactory>();
            using (var scope = scopes.CreateScope())
            {
                scope.ServiceProvider.GetRequiredService<DatabaseContext>().Database.EnsureCreated();
            }

            Manager = new DuckDbConnectionManager(options, NullLogger<DuckDbConnectionManager>.Instance);
            Manager.InitializeAsync(threads: 2).GetAwaiter().GetResult();
            Ledger = new ColdLedgerCache(scopes, NullLogger<ColdLedgerCache>.Instance);
            Archive = new ArchiveService(Manager, options, SystemSettingsProvider.FileOnly(options), Ledger, scopes, NullLogger<ArchiveService>.Instance);
        }

        public DuckDbConnectionManager Manager { get; }

        public ColdLedgerCache Ledger { get; }

        public ArchiveService Archive { get; }

        public async Task AddMetricAsync(DateTimeOffset day, double value)
        {
            await Manager.EnsureDayTablesAsync(TimeTables.MetricsPrefix, [day]);
            var table = TimeTables.Name(TimeTables.MetricsPrefix, day);
            await Manager.ExecuteWriteAsync($"INSERT INTO {table} (name, ts, value, kind) VALUES ('cpu', $ts, $value, 'gauge')",
                [new DuckDBParameter("ts", day.UtcDateTime), new DuckDBParameter("value", value)]);
        }

        public async Task AddTelemetryAsync(DateTimeOffset day)
        {
            await Manager.EnsureDayTablesAsync(TimeTables.IotPrefix, [day]);
            var table = TimeTables.Name(TimeTables.IotPrefix, day);
            await Manager.ExecuteWriteAsync($"INSERT INTO {table} (device_key, signal, ts, num_value, quality) VALUES ('fixture', 'temperature', $ts, 42, 0)",
                [new DuckDBParameter("ts", day.UtcDateTime)]);
        }

        public async Task<string> FreezeMetricsAsync(DateTimeOffset day)
        {
            var snapshot = await Manager.FreezeDayAsync(TimeTables.MetricsPrefix, day, default);
            Assert.NotNull(snapshot);
            return snapshot;
        }

        public async Task<string> BlockAsync(params string[] parts)
        {
            var path = Path.Combine([_directory.FullName, "data", "cold", .. parts]);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            await File.WriteAllTextAsync(path, "prevent directory creation");
            return path;
        }

        public async Task<double> ReadParquetAsync(string key, string column)
        {
            var path = Path.Combine(_directory.FullName, key);
            return await Manager.QueryAsync($"SELECT {column} FROM read_parquet($path)", [new DuckDBParameter("path", path)], async reader =>
            {
                Assert.True(await reader.ReadAsync());
                return reader.GetDouble(0);
            });
        }

        public async ValueTask DisposeAsync()
        {
            Archive.Dispose();
            await Manager.DisposeAsync();
            await _services.DisposeAsync();
            AppConst.ContentRoot = _previousRoot;
            _directory.Delete(recursive: true);
        }
    }
}
