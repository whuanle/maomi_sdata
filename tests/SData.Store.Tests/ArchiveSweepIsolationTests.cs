using System.Data.Common;
using DuckDB.NET.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using SData.Database;
using SData.Database.Entities;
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

    [Fact]
    public async Task ArchiveWarmsColdLedgerBeforeTakingSourceWriteLease()
    {
        var reads = new LedgerReads { PauseFullRead = true };
        await using var fixture = new ArchiveFixture(reads);
        await fixture.AddMetricAsync(Day, 10);
        await fixture.FreezeMetricsAsync(Day);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var sweep = Task.Run(() => fixture.Archive.RunOnceAsync(deadline.Token));
        bool readWasAdmitted;
        try
        {
            await reads.FullReadStarted.Task.WaitAsync(deadline.Token);
            var reader = fixture.Manager.ReadSourcesAsync(deadline.Token);
            readWasAdmitted = reader.IsCompletedSuccessfully;
            reads.ResumeFullRead.TrySetResult();
            using (await reader)
            {
            }
        }
        finally
        {
            reads.ResumeFullRead.TrySetResult();
            await sweep;
        }

        Assert.True(readWasAdmitted);
        Assert.Equal(1, reads.FullReadCount);
        Assert.Single(await fixture.Ledger.GetAsync("metrics"));
    }

    [Fact]
    public async Task ArchivePublishesOnlyItsBatchAndPreservesPreviousSnapshotAndSuppression()
    {
        var reads = new LedgerReads();
        await using var fixture = new ArchiveFixture(reads);
        var older = Day.AddDays(-2);
        var later = Day.AddDays(2);
        var hiddenKey = await fixture.AddLedgerRowAsync(later);
        var oldKey = await fixture.AddLedgerRowAsync(older);
        await fixture.Ledger.RefreshAsync();
        var previous = await fixture.Ledger.GetSnapshotAsync("metrics", default);
        var external = await fixture.AddLedgerRowAsync(Day.AddDays(-1));
        fixture.Ledger.Suppress([hiddenKey]);
        await fixture.AddMetricAsync(Day, 42);
        var frozen = await fixture.FreezeMetricsAsync(Day);

        Assert.Equal(1, await fixture.Archive.RunOnceAsync(default));

        Assert.Equal(1, reads.FullReadCount);
        var current = await fixture.Ledger.GetSnapshotAsync("metrics", default);
        Assert.NotNull(previous);
        Assert.NotNull(current);
        Assert.Equal([older, later], previous.Entries.Select(row => row.Day));
        Assert.Equal([older, Day, later], current.Entries.Select(row => row.Day));
        Assert.True(fixture.Ledger.HasVisibleArchive(current, TimeTables.ArchiveId(frozen)));
        var visible = await fixture.Ledger.GetAsync("metrics");
        Assert.Equal([older, Day], visible.Select(row => row.Day));
        Assert.Equal(oldKey, visible[0].ObjectKey);
        Assert.Equal(42, await fixture.ReadParquetAsync(visible[1].ObjectKey, "value"));

        await fixture.Ledger.RefreshAsync();
        visible = await fixture.Ledger.GetAsync("metrics");
        Assert.Contains(visible, entry => entry.ObjectKey == external);
        Assert.DoesNotContain(visible, entry => entry.ObjectKey == hiddenKey);
    }

    [Fact]
    public async Task ArchiveRecoversPersistedBatchAfterCancellationBeforePublication()
    {
        var reads = new LedgerReads();
        using var cancel = new CancellationTokenSource();
        await using var fixture = new ArchiveFixture(reads, new CancelAfterSave(cancel));
        await fixture.Ledger.RefreshAsync();
        await fixture.AddMetricAsync(Day, 42);
        var frozen = await fixture.FreezeMetricsAsync(Day);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => fixture.Archive.RunOnceAsync(cancel.Token));

        Assert.Empty(await fixture.Ledger.GetAsync("metrics"));
        Assert.Equal(1, await fixture.Manager.CountAsync(frozen, default));
        Assert.Equal(1, await fixture.Archive.RunOnceAsync(default));
        Assert.Equal(1, reads.FullReadCount);
        var entry = Assert.Single(await fixture.Ledger.GetAsync("metrics"));
        Assert.Equal(42, await fixture.ReadParquetAsync(entry.ObjectKey, "value"));
        Assert.Empty(fixture.Manager.GetManagedTables(TimeTables.MetricsPrefix));
        Assert.Equal(0, await fixture.Archive.RunOnceAsync(default));
    }

    private sealed class LedgerReads : DbCommandInterceptor
    {
        private int _fullReadCount;
        public int FullReadCount => Volatile.Read(ref _fullReadCount);
        public bool PauseFullRead { get; init; }
        public TaskCompletionSource FullReadStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource ResumeFullRead { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override async ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            if (command.CommandText.StartsWith("SELECT", StringComparison.OrdinalIgnoreCase)
                && command.CommandText.Contains("\"ColdArchives\"", StringComparison.Ordinal)
                && command.CommandText.Contains("\"s3_endpoint_key\"", StringComparison.Ordinal)
                && !command.CommandText.Contains("instr(", StringComparison.OrdinalIgnoreCase))
            {
                Interlocked.Increment(ref _fullReadCount);
                FullReadStarted.TrySetResult();
                if (PauseFullRead)
                {
                    await ResumeFullRead.Task.WaitAsync(cancellationToken);
                }
            }

            return result;
        }
    }

    private sealed class CancelAfterSave(CancellationTokenSource cancellation) : SaveChangesInterceptor
    {
        public override async ValueTask<int> SavedChangesAsync(SaveChangesCompletedEventData eventData, int result, CancellationToken cancellationToken = default)
        {
            await cancellation.CancelAsync();
            return result;
        }
    }

    private sealed class ArchiveFixture : IAsyncDisposable
    {
        private readonly string _previousRoot = AppConst.ContentRoot;
        private readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory("sdata-archive-sweep-");
        private readonly ServiceProvider _services;

        public ArchiveFixture(params IInterceptor[] interceptors)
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
                .AddDbContext<DatabaseContext>(db => db.UseSqlite($"Data Source={sqlite};Pooling=False").AddInterceptors(interceptors))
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

        public async Task<string> AddLedgerRowAsync(DateTimeOffset day)
        {
            await using var scope = _services.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<DatabaseContext>();
            var key = $"data/cold/metrics/{Guid.NewGuid():N}/{day:yyyyMMdd}.parquet";
            db.ColdArchives.Add(new ColdArchiveEntity
            {
                Domain = "metrics", Day = day.ToString("yyyyMMdd"), ObjectKey = key, RowCount = 1, ArchivedTime = day,
            });
            await db.SaveChangesAsync();
            return key;
        }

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
