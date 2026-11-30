using System.Data.Common;
using DuckDB.NET.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using SData.Database;
using SData.Database.Entities;
using SData.Database.Sqlite;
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

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ArchiveSaveDoesNotBlockFrozenSourceOrExposeStagedRows(bool afterCommit)
    {
        var pause = new PauseArchiveSave(afterCommit);
        await using var fixture = new ArchiveFixture(pause);
        await fixture.Ledger.RefreshAsync();
        await fixture.AddMetricAsync(Day, 42);
        var frozen = await fixture.FreezeMetricsAsync(Day);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var sweep = Task.Run(() => fixture.Archive.RunOnceAsync(deadline.Token));
        Task<IDisposable>? reader = null;
        try
        {
            await pause.Reached.Task.WaitAsync(deadline.Token);
            Assert.Equal(afterCommit ? 1 : 0, (await fixture.ReadPersistedKeysAsync()).Count);
            await fixture.Ledger.RefreshAsync(deadline.Token);
            Assert.Empty(await fixture.Ledger.GetAsync("metrics", deadline.Token));
            reader = fixture.Manager.ReadSourcesAsync(deadline.Token);
            Assert.True(reader.IsCompletedSuccessfully);
            Assert.Equal(frozen, Assert.Single(fixture.Manager.GetDayTables(TimeTables.MetricsPrefix, Day, Day.AddDays(1))));
            Assert.Equal(1, await fixture.Manager.CountAsync(frozen, deadline.Token));
        }
        finally
        {
            pause.Resume.TrySetResult();
            if (reader is not null)
            {
                (await reader).Dispose();
            }

            await sweep;
        }

        Assert.Equal(1, await sweep);
        var entry = Assert.Single(await fixture.Ledger.GetAsync("metrics"));
        Assert.Single(await fixture.ReadPersistedKeysAsync());
        Assert.Equal(42, await fixture.ReadParquetAsync(entry.ObjectKey, "value"));
        Assert.Empty(fixture.Manager.GetDayTables(TimeTables.MetricsPrefix, Day, Day.AddDays(1)));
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

        await fixture.Ledger.RefreshAsync();
        Assert.Empty(await fixture.Ledger.GetAsync("metrics"));
        Assert.Equal(1, await fixture.Manager.CountAsync(frozen, default));
        Assert.Equal(1, await fixture.Archive.RunOnceAsync(default));
        Assert.Equal(2, reads.FullReadCount);
        var entry = Assert.Single(await fixture.Ledger.GetAsync("metrics"));
        Assert.Equal(42, await fixture.ReadParquetAsync(entry.ObjectKey, "value"));
        Assert.Empty(fixture.Manager.GetManagedTables(TimeTables.MetricsPrefix));
        Assert.Equal(0, await fixture.Archive.RunOnceAsync(default));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task StandardBatchLookupRecoversHistoricalRowAcrossDates(bool ambiguous)
    {
        await using var fixture = new ArchiveFixture();
        await fixture.AddMetricAsync(Day, 42);
        var frozen = await fixture.FreezeMetricsAsync(Day);
        var batch = TimeTables.ArchiveId(frozen);
        var otherDay = Day.AddDays(-1);
        var prefix = ambiguous ? $"data/cold/metrics/{Guid.NewGuid():N}" : "data/cold/metrics";
        var olderKey = await fixture.AddLedgerRowAsync(otherDay, $"{prefix}/{batch}/imported/{otherDay:yyyyMMdd}.parquet");
        var logsKey = await fixture.AddLedgerRowAsync(Day, $"data/cold/logs/{batch}/{Day:yyyyMMdd}.parquet", "logs");
        await fixture.ReconcileHistoricalLedgerAsync();

        Assert.Equal(1, await fixture.Archive.RunOnceAsync(default));

        Assert.Equal(olderKey, Assert.Single(await fixture.Ledger.GetAsync("metrics")).ObjectKey);
        Assert.Equal(logsKey, Assert.Single(await fixture.Ledger.GetAsync("logs")).ObjectKey);
        Assert.Empty(fixture.Manager.GetManagedTables(TimeTables.MetricsPrefix));
        Assert.Equal(0, await fixture.Archive.RunOnceAsync(default));
    }

    [Fact]
    public async Task ManuallyRestoredNonstandardBatchKeepsHistoricalLedgerLookup()
    {
        await using var fixture = new ArchiveFixture();
        var restored = $"metrics_archive_recovered_{Day:yyyyMMdd}";
        var otherDay = Day.AddDays(-1);
        var key = await fixture.AddLedgerRowAsync(otherDay, $"data/cold/metrics/recovered/{otherDay:yyyyMMdd}.parquet");
        await fixture.Manager.ExecuteWriteAsync($"CREATE TABLE {restored} AS SELECT 42 AS value");
        await fixture.Manager.DisposeAsync();
        await using var restarted = new DuckDbConnectionManager(fixture.Options, NullLogger<DuckDbConnectionManager>.Instance);
        await restarted.InitializeAsync(threads: 2);
        using var archive = fixture.CreateArchive(restarted);
        Assert.Contains(restored, restarted.GetManagedTables(TimeTables.MetricsPrefix));

        Assert.Equal(1, await archive.RunOnceAsync(default));

        Assert.Empty(restarted.GetManagedTables(TimeTables.MetricsPrefix));
        Assert.Equal(key, Assert.Single(await fixture.Ledger.GetAsync("metrics")).ObjectKey);
        Assert.Equal(0, await archive.RunOnceAsync(default));
    }

    [Fact]
    public async Task RetentionWithoutExpiredObjectsSkipsFullLedgerReload()
    {
        var reads = new LedgerReads();
        await using var fixture = new ArchiveFixture(reads);
        var key = await fixture.AddLedgerRowAsync(Day);
        await fixture.Ledger.RefreshAsync();
        var snapshot = await fixture.Ledger.GetSnapshotAsync("metrics", default);

        await fixture.RunRetentionAsync();

        Assert.Equal(1, reads.FullReadCount);
        Assert.Equal(1, reads.ExpiryReadCount);
        Assert.Same(snapshot, await fixture.Ledger.GetSnapshotAsync("metrics", default));
        Assert.Equal(key, Assert.Single(await fixture.Ledger.GetAsync("metrics")).ObjectKey);
    }

    [Fact]
    public async Task RetentionWithoutSourceChangesFinishesWhileQueriesHoldSourceLeases()
    {
        await using var fixture = new ArchiveFixture();
        await fixture.AddMetricAsync(Day, 10);
        var table = TimeTables.Name(TimeTables.MetricsPrefix, Day);
        var switchCount = SourceSwitchCount(fixture.Manager);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(4));

        using (await fixture.Manager.ReadSourcesAsync(deadline.Token))
        {
            await fixture.RunRetentionAsync(cancellationToken: deadline.Token);
            using (await fixture.Manager.ReadSourcesAsync(deadline.Token))
            {
                Assert.Equal(1, await fixture.Manager.CountAsync(table, deadline.Token));
            }
        }

        Assert.Equal(switchCount, SourceSwitchCount(fixture.Manager));
    }

    [Fact]
    public async Task RetentionDropsExpiredHotAndMqTablesWithOneSourceSwitch()
    {
        await using var fixture = new ArchiveFixture();
        fixture.Options.Retention.Logs.HotDays = 1;
        fixture.Options.Retention.Metrics.ColdDays = 0;
        var boundary = new DateTimeOffset(DateTime.UtcNow.Date, TimeSpan.Zero).AddDays(-1);
        await fixture.AddMetricAsync(Day.AddDays(-1), 5);
        var frozen = await fixture.FreezeMetricsAsync(Day.AddDays(-1));
        await fixture.AddMetricAsync(Day, 10);
        await fixture.AddMetricAsync(boundary, 20);
        await fixture.Manager.EnsureDayTablesAsync(TimeTables.MqConsumptionPrefix, [Day, boundary]);
        var switchCount = SourceSwitchCount(fixture.Manager);

        await fixture.RunRetentionAsync();

        Assert.Equal(switchCount + 1, SourceSwitchCount(fixture.Manager));
        Assert.Contains(frozen, fixture.Manager.GetManagedTables(TimeTables.MetricsPrefix));
        Assert.Contains(TimeTables.Name(TimeTables.MetricsPrefix, boundary), fixture.Manager.GetManagedTables(TimeTables.MetricsPrefix));
        Assert.DoesNotContain(TimeTables.Name(TimeTables.MetricsPrefix, Day), fixture.Manager.GetManagedTables(TimeTables.MetricsPrefix));
        Assert.Equal(TimeTables.Name(TimeTables.MqConsumptionPrefix, boundary),
            Assert.Single(fixture.Manager.GetManagedTables(TimeTables.MqConsumptionPrefix)));
    }

    [Fact]
    public async Task RetentionExpiryRangePreservesBoundaryMalformedAndDisabledRows()
    {
        await using var fixture = new ArchiveFixture();
        var today = new DateTimeOffset(DateTime.UtcNow.Date, TimeSpan.Zero);
        var boundary = today.AddDays(-31);
        var expired = boundary.AddDays(-1);
        fixture.Options.Retention.Iot.ColdDays = 0;
        var expiredKey = await fixture.AddLedgerRowAsync(expired);
        var boundaryKey = await fixture.AddLedgerRowAsync(boundary);
        var malformedKey = await fixture.AddLedgerRowAsync(expired, ledgerDay: "00000199");
        var disabledKey = await fixture.AddLedgerRowAsync(expired, domain: "iot");
        await fixture.Ledger.RefreshAsync();

        await fixture.RunRetentionAsync();

        var metrics = await fixture.Ledger.GetAsync("metrics");
        Assert.Equal(boundaryKey, Assert.Single(metrics).ObjectKey);
        Assert.Equal(disabledKey, Assert.Single(await fixture.Ledger.GetAsync("iot")).ObjectKey);
        var persistedKeys = await fixture.ReadPersistedKeysAsync();
        Assert.DoesNotContain(expiredKey, persistedKeys);
        Assert.Contains(boundaryKey, persistedKeys);
        Assert.Contains(malformedKey, persistedKeys);
        Assert.Contains(disabledKey, persistedKeys);
    }

    [Fact]
    public async Task RetentionWithoutCandidatesReconcilesPreviouslyHiddenObjects()
    {
        var reads = new LedgerReads();
        await using var fixture = new ArchiveFixture(reads);
        var key = await fixture.AddLedgerRowAsync(Day);
        await fixture.Ledger.RefreshAsync();
        fixture.Ledger.Suppress([key]);
        await fixture.DeleteLedgerRowAsync(key);

        await fixture.RunRetentionAsync();

        Assert.Equal(1, SourceSwitchCount(fixture.Manager));
        Assert.Equal(1, reads.FullReadCount);
        Assert.Equal(1, reads.ExpiryReadCount);
        Assert.Equal(1, reads.ObjectKeyReadCount);
        await fixture.AddLedgerRowAsync(Day, key);
        await fixture.Ledger.RefreshAsync();
        Assert.Equal(key, Assert.Single(await fixture.Ledger.GetAsync("metrics")).ObjectKey);
    }

    [Fact]
    public async Task RetentionRechecksReferencesWhenLedgerReloadsDuringReconciliation()
    {
        var reads = new LedgerReads();
        await using var fixture = new ArchiveFixture(reads);
        var key = await fixture.AddLedgerRowAsync(Day);
        var otherKey = await fixture.AddLedgerRowAsync(Day, domain: "iot");
        await fixture.Ledger.RefreshAsync();
        fixture.Ledger.Suppress([key]);
        await fixture.DeleteLedgerRowAsync(key);
        reads.BeforeObjectKeyRead = async token =>
        {
            if (reads.ObjectKeyReadCount == 1)
            {
                await fixture.AddLedgerRowAsync(Day, key);
                await fixture.Ledger.RefreshAsync(token);
            }
        };

        await fixture.RunRetentionAsync();

        Assert.Equal(2, reads.ObjectKeyReadCount);
        Assert.Equal(2, reads.FullReadCount);
        var updated = await fixture.Ledger.GetSnapshotAsync("metrics", default);
        Assert.NotNull(updated);
        Assert.Equal(key, Assert.Single(updated.Entries).ObjectKey);
        Assert.Empty(await fixture.Ledger.GetAsync("metrics"));
        Assert.Equal(otherKey, Assert.Single(await fixture.Ledger.GetAsync("iot")).ObjectKey);
    }

    [Fact]
    public async Task RetentionRemovesOnlyCommittedRowsAndTheirArchiveKeys()
    {
        var reads = new LedgerReads();
        await using var fixture = new ArchiveFixture(reads);
        var expired = Day.AddDays(-40);
        var removedBatch = Guid.NewGuid().ToString("N");
        var sharedBatch = Guid.NewGuid().ToString("N");
        var removed = await fixture.AddLedgerRowAsync(expired, $"data/cold/metrics/{removedBatch}/{sharedBatch}/{expired:yyyyMMdd}.parquet");
        var surviving = await fixture.AddLedgerRowAsync(Day, $"data/cold/metrics/{sharedBatch}/{Day:yyyyMMdd}.parquet");
        await fixture.AddLedgerRowAsync(Day, domain: "iot");
        await fixture.WriteColdObjectAsync(removed);
        await fixture.Ledger.RefreshAsync();
        var previous = await fixture.Ledger.GetSnapshotAsync("metrics", default);
        var unrelated = await fixture.Ledger.GetSnapshotAsync("iot", default);

        await fixture.RunRetentionAsync();

        Assert.Equal(1, reads.FullReadCount);
        Assert.Equal(2, reads.ObjectKeyReadCount);
        Assert.Same(unrelated, await fixture.Ledger.GetSnapshotAsync("iot", default));
        Assert.NotNull(previous);
        Assert.Equal(2, previous.Entries.Length);
        var latest = await fixture.Ledger.GetSnapshotAsync("metrics", default);
        Assert.NotNull(latest);
        Assert.Equal(surviving, Assert.Single(latest.Entries).ObjectKey);
        Assert.False(fixture.Ledger.HasVisibleArchive(latest, removedBatch));
        Assert.True(fixture.Ledger.HasVisibleArchive(latest, sharedBatch));
        Assert.DoesNotContain(removed, await fixture.ReadPersistedKeysAsync());
        Assert.False(await new LocalObjectStore().ExistsAsync(removed));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RetentionPreservesSharedObjectWhileAnotherDomainReferencesIt(bool cached)
    {
        var reads = new LedgerReads();
        await using var fixture = new ArchiveFixture(reads);
        var key = await fixture.AddLedgerRowAsync(Day.AddDays(-40));
        await fixture.WriteColdObjectAsync(key);
        if (cached)
        {
            await fixture.AddLedgerRowAsync(Day, key, "iot");
        }

        await fixture.Ledger.RefreshAsync();
        if (!cached)
        {
            await fixture.AddLedgerRowAsync(Day, key, "iot");
        }

        await fixture.RunRetentionAsync();

        Assert.Equal(1, reads.FullReadCount);
        Assert.Equal(key, Assert.Single(await fixture.ReadPersistedKeysAsync()));
        Assert.Null(await fixture.Ledger.GetSnapshotAsync("metrics", default));
        Assert.NotNull(await fixture.Ledger.GetSnapshotAsync("iot", default));
        Assert.True(await new LocalObjectStore().ExistsAsync(key));
        if (cached)
        {
            Assert.Equal(key, Assert.Single(await fixture.Ledger.GetAsync("iot")).ObjectKey);
        }

        Assert.Equal(key, Assert.Single(await fixture.CreateLedger().GetAsync("iot")).ObjectKey);
        await fixture.DeleteLedgerRowAsync(key);
        await fixture.Ledger.RefreshAsync();
        await fixture.RunRetentionAsync();
        Assert.Null(await fixture.Ledger.GetSnapshotAsync("iot", default));
    }

    [Fact]
    public async Task RetentionDatabaseFailureKeepsDeletedObjectHiddenAcrossCacheRestart()
    {
        var reads = new LedgerReads();
        await using var fixture = new ArchiveFixture(reads);
        var key = await fixture.AddLedgerRowAsync(Day.AddDays(-40));
        await fixture.WriteColdObjectAsync(key);
        await fixture.Ledger.RefreshAsync();
        await fixture.SetLedgerDeleteFailureAsync(true);

        await fixture.RunRetentionAsync(new ObserveDelete(async deleting =>
        {
            Assert.Equal(key, deleting);
            Assert.True(await fixture.IsDeletePendingAsync(key));
        }));

        Assert.Equal(key, Assert.Single(await fixture.ReadPersistedKeysAsync()));
        Assert.NotNull(await fixture.Ledger.GetSnapshotAsync("metrics", default));
        Assert.Empty(await fixture.Ledger.GetAsync("metrics"));
        Assert.False(await new LocalObjectStore().ExistsAsync(key));
        var restarted = fixture.CreateLedger();
        Assert.NotNull(await restarted.GetSnapshotAsync("metrics", default));
        Assert.Empty(await restarted.GetAsync("metrics"));
        await fixture.SetLedgerDeleteFailureAsync(false);
        fixture.Options.Retention.Metrics.ColdDays = 0;
        await fixture.RunRetentionAsync(ledger: restarted);
        Assert.Empty(await fixture.ReadPersistedKeysAsync());
        Assert.Null(await restarted.GetSnapshotAsync("metrics", default));
    }

    [Fact]
    public async Task RetentionLeavesPrimaryObjectIntactWhenPendingRecordCannotBeWritten()
    {
        await using var fixture = new ArchiveFixture();
        var key = await fixture.AddLedgerRowAsync(Day.AddDays(-40));
        await fixture.WriteColdObjectAsync(key);
        await fixture.BlockPendingWriteAsync();

        await fixture.RunRetentionAsync();

        Assert.True(await new LocalObjectStore().ExistsAsync(key));
        Assert.False(await fixture.IsDeletePendingAsync(key));
        Assert.Equal(key, Assert.Single(await fixture.CreateLedger().GetAsync("metrics")).ObjectKey);
    }

    [Fact]
    public async Task RetentionCancellationKeepsCommittedRowsHiddenUntilNextSweep()
    {
        var reads = new LedgerReads();
        await using var fixture = new ArchiveFixture(reads);
        var keys = new[] { await fixture.AddLedgerRowAsync(Day.AddDays(-41)), await fixture.AddLedgerRowAsync(Day.AddDays(-40)) };
        foreach (var key in keys)
        {
            await fixture.WriteColdObjectAsync(key);
        }

        await fixture.Ledger.RefreshAsync();
        using var cancellation = new CancellationTokenSource();
        var objects = new CancelSecondDelete(cancellation);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => fixture.RunRetentionAsync(objects, cancellation.Token));

        var surviving = Assert.Single(await fixture.ReadPersistedKeysAsync());
        Assert.True(await new LocalObjectStore().ExistsAsync(surviving));
        Assert.Equal(surviving, Assert.Single(await fixture.Ledger.GetAsync("metrics")).ObjectKey);
        fixture.Options.Retention.Metrics.ColdDays = 0;
        await fixture.RunRetentionAsync();
        var latest = await fixture.Ledger.GetSnapshotAsync("metrics", default);
        Assert.NotNull(latest);
        Assert.Equal(surviving, Assert.Single(latest.Entries).ObjectKey);
        Assert.Equal(1, reads.FullReadCount);
    }

    [Fact]
    public async Task RetentionCommitsBoundedDeleteBatchesBeforeTouchingObjects()
    {
        await using var fixture = new ArchiveFixture();
        for (var i = 0; i < 33; i++)
        {
            var key = await fixture.AddLedgerRowAsync(Day.AddDays(-40));
            await fixture.WriteColdObjectAsync(key);
        }

        var attempted = 0;
        var persistedBeforeDelete = new List<int>();
        await fixture.RunRetentionAsync(new ObserveDelete(async _ =>
        {
            if (++attempted is 1 or 33)
            {
                persistedBeforeDelete.Add(await fixture.CountPendingDeletesAsync());
            }
        }));

        Assert.Equal(33, attempted);
        Assert.Equal([32, 1], persistedBeforeDelete);
        Assert.Empty(await fixture.ReadPersistedKeysAsync());
    }

    [Fact]
    public async Task RetentionRegistrationBatchFailureDoesNotDeleteUnregisteredObject()
    {
        await using var fixture = new ArchiveFixture();
        var day = Day.AddDays(-40);
        var blocked = await fixture.AddLedgerRowAsync(day, $"data/cold/metrics/blocked_{day:yyyyMMdd}.parquet");
        var healthy = await fixture.AddLedgerRowAsync(day);
        await fixture.WriteColdObjectAsync(blocked);
        await fixture.WriteColdObjectAsync(healthy);
        await fixture.BlockBatchLedgerWriteAsync(finalization: false);

        var attempted = new List<string>();
        await fixture.RunRetentionAsync(new ObserveDelete(key =>
        {
            attempted.Add(key);
            return Task.CompletedTask;
        }));

        Assert.Equal(healthy, Assert.Single(attempted));
        Assert.Equal(blocked, Assert.Single(await fixture.ReadPersistedKeysAsync()));
        Assert.True(await new LocalObjectStore().ExistsAsync(blocked));
        Assert.False(await fixture.IsDeletePendingAsync(blocked));
    }

    [Fact]
    public async Task RetentionBatchCommitFailureFinalizesHealthyRowsAndPreservesFailedIntent()
    {
        await using var fixture = new ArchiveFixture();
        var day = Day.AddDays(-40);
        var blocked = await fixture.AddLedgerRowAsync(day, $"data/cold/metrics/blocked_{day:yyyyMMdd}.parquet");
        var healthy = await fixture.AddLedgerRowAsync(day);
        await fixture.WriteColdObjectAsync(blocked);
        await fixture.WriteColdObjectAsync(healthy);
        await fixture.BlockBatchLedgerWriteAsync(finalization: true);

        await fixture.RunRetentionAsync();

        Assert.False(await new LocalObjectStore().ExistsAsync(blocked));
        Assert.False(await new LocalObjectStore().ExistsAsync(healthy));
        Assert.Equal(blocked, Assert.Single(await fixture.ReadPersistedKeysAsync()));
        Assert.True(await fixture.IsDeletePendingAsync(blocked));
        var restarted = fixture.CreateLedger();
        Assert.Empty(await restarted.GetAsync("metrics"));
        await fixture.UnblockBatchLedgerWriteAsync();
        fixture.Options.Retention.Metrics.ColdDays = 0;
        await fixture.RunRetentionAsync(ledger: restarted);
        Assert.Empty(await fixture.ReadPersistedKeysAsync());
    }

    [Fact]
    public async Task RetentionCancellationFinalizesCompletedDeletesAndRestartsRegisteredBatchRemainder()
    {
        await using var fixture = new ArchiveFixture();
        var keys = new List<string>();
        for (var i = 0; i < 3; i++)
        {
            var key = await fixture.AddLedgerRowAsync(Day.AddDays(-43 + i));
            keys.Add(key);
            await fixture.WriteColdObjectAsync(key);
        }

        using var cancellation = new CancellationTokenSource();
        var objects = new CancelSecondDelete(cancellation);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => fixture.RunRetentionAsync(objects, cancellation.Token));
        Assert.Equal(2, objects.Attempted.Count);
        var completed = objects.Attempted[0];
        var restored = objects.Attempted[1];
        var queued = Assert.Single(keys.Except(objects.Attempted));
        Assert.DoesNotContain(completed, await fixture.ReadPersistedKeysAsync());
        Assert.True(await fixture.IsDeletePendingAsync(queued));
        Assert.False(await fixture.IsDeletePendingAsync(restored));
        Assert.True(await new LocalObjectStore().ExistsAsync(queued));

        var restarted = fixture.CreateLedger();
        Assert.Equal(restored, Assert.Single(await restarted.GetAsync("metrics")).ObjectKey);
        fixture.Options.Retention.Metrics.ColdDays = 0;
        await fixture.RunRetentionAsync(ledger: restarted);
        Assert.Equal(restored, Assert.Single(await fixture.ReadPersistedKeysAsync()));
        Assert.False(await new LocalObjectStore().ExistsAsync(queued));
    }

    private static long SourceSwitchCount(DuckDbConnectionManager manager) =>
        manager.Snapshot.Histograms.Single(item => item.Name == "sdata_store_source_switch_lock_hold_seconds").Count;

    private sealed class LedgerReads : DbCommandInterceptor
    {
        private int _fullReadCount;
        private int _expiryReadCount;
        private int _objectKeyReadCount;
        public int FullReadCount => Volatile.Read(ref _fullReadCount);
        public int ExpiryReadCount => Volatile.Read(ref _expiryReadCount);
        public int ObjectKeyReadCount => Volatile.Read(ref _objectKeyReadCount);
        public bool PauseFullRead { get; init; }
        public Func<CancellationToken, Task>? BeforeObjectKeyRead { get; set; }
        public TaskCompletionSource FullReadStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource ResumeFullRead { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override async ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            var readsLedger = command.CommandText.StartsWith("SELECT", StringComparison.OrdinalIgnoreCase)
                && command.CommandText.Contains("\"ColdArchives\"", StringComparison.Ordinal);
            if (readsLedger && (command.CommandText.Contains("\"ObjectKey\" IN", StringComparison.Ordinal)
                || command.CommandText.Contains("\"ObjectKey\" = @", StringComparison.Ordinal)))
            {
                Interlocked.Increment(ref _objectKeyReadCount);
                if (BeforeObjectKeyRead is { } beforeRead)
                {
                    await beforeRead(cancellationToken);
                }
            }
            else if (readsLedger && command.CommandText.Contains("\"s3_endpoint_key\"", StringComparison.Ordinal)
                && !command.CommandText.Contains("instr(", StringComparison.OrdinalIgnoreCase))
            {
                if (command.CommandText.Contains("\"Day\" <", StringComparison.Ordinal))
                {
                    Interlocked.Increment(ref _expiryReadCount);
                    return result;
                }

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

    private sealed class CancelSecondDelete(CancellationTokenSource cancellation) : IObjectStore
    {
        private readonly LocalObjectStore _inner = new();
        public List<string> Attempted { get; } = [];

        public Task<bool> ExistsAsync(string key, CancellationToken token = default) => _inner.ExistsAsync(key, token);

        public Task DownloadAsync(string key, string path, CancellationToken token = default) => _inner.DownloadAsync(key, path, token);

        public async Task DeleteAsync(string key, CancellationToken token = default)
        {
            Attempted.Add(key);
            if (Attempted.Count == 2)
            {
                await cancellation.CancelAsync();
                token.ThrowIfCancellationRequested();
            }

            await _inner.DeleteAsync(key, token);
        }
    }

    private sealed class ObserveDelete(Func<string, Task> beforeDelete) : IObjectStore
    {
        private readonly LocalObjectStore _inner = new();

        public Task<bool> ExistsAsync(string key, CancellationToken token = default) => _inner.ExistsAsync(key, token);

        public Task DownloadAsync(string key, string path, CancellationToken token = default) => _inner.DownloadAsync(key, path, token);

        public async Task DeleteAsync(string key, CancellationToken token = default)
        {
            await beforeDelete(key);
            await _inner.DeleteAsync(key, token);
        }
    }

    private sealed class PauseArchiveSave(bool afterCommit) : SaveChangesInterceptor
    {
        public TaskCompletionSource Reached { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Resume { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData eventData,
            InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (!afterCommit)
            {
                await PauseAsync(cancellationToken);
            }

            return result;
        }

        public override async ValueTask<int> SavedChangesAsync(SaveChangesCompletedEventData eventData,
            int result, CancellationToken cancellationToken = default)
        {
            if (afterCommit)
            {
                await PauseAsync(cancellationToken);
            }

            return result;
        }

        private async Task PauseAsync(CancellationToken cancellationToken)
        {
            Reached.TrySetResult();
            await Resume.Task.WaitAsync(cancellationToken);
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
            Options = new SystemOptions();
            Options.DuckDb.Path = Path.Combine(_directory.FullName, "archive.duckdb");
            Options.Retention.Metrics.HotDays = 1;
            Options.Retention.Metrics.ColdDays = 30;
            Options.Retention.Iot.HotDays = 1;
            Options.Retention.Iot.ColdDays = 30;
            var sqlite = Path.Combine(_directory.FullName, "ledger.db");
            _services = new ServiceCollection()
                .AddDbContext<DatabaseContext>(db => db.UseSqlite($"Data Source={sqlite};Pooling=False").AddInterceptors(interceptors))
                .BuildServiceProvider();
            var scopes = _services.GetRequiredService<IServiceScopeFactory>();
            using (var scope = scopes.CreateScope())
            {
                scope.ServiceProvider.GetRequiredService<DatabaseContext>().Database.EnsureCreated();
            }

            Manager = new DuckDbConnectionManager(Options, NullLogger<DuckDbConnectionManager>.Instance);
            Manager.InitializeAsync(threads: 2).GetAwaiter().GetResult();
            Ledger = new ColdLedgerCache(scopes, NullLogger<ColdLedgerCache>.Instance);
            Archive = CreateArchive(Manager);
        }

        public SystemOptions Options { get; }

        public DuckDbConnectionManager Manager { get; }

        public ColdLedgerCache Ledger { get; }

        public ArchiveService Archive { get; }

        public ArchiveService CreateArchive(DuckDbConnectionManager manager) => new(manager, Options, SystemSettingsProvider.FileOnly(Options),
            Ledger, _services.GetRequiredService<IServiceScopeFactory>(), NullLogger<ArchiveService>.Instance);

        public async Task ReconcileHistoricalLedgerAsync()
        {
            await using var scope = _services.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<DatabaseContext>();
            await db.Database.ExecuteSqlRawAsync("""DROP INDEX IF EXISTS "IX_ColdArchives_Domain_lookup_batch_id" """);
            SchemaReconciler.Apply(db, NullLogger.Instance);
        }

        public async Task<string> AddLedgerRowAsync(DateTimeOffset day, string? key = null, string domain = "metrics", string? ledgerDay = null)
        {
            await using var scope = _services.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<DatabaseContext>();
            key ??= $"data/cold/{domain}/{Guid.NewGuid():N}/{day:yyyyMMdd}.parquet";
            db.ColdArchives.Add(new ColdArchiveEntity
            {
                Domain = domain, Day = ledgerDay ?? day.ToString("yyyyMMdd"), ObjectKey = key, RowCount = 1, ArchivedTime = day,
            });
            await db.SaveChangesAsync();
            return key;
        }

        public ColdLedgerCache CreateLedger() => new(_services.GetRequiredService<IServiceScopeFactory>(), NullLogger<ColdLedgerCache>.Instance);

        public async Task RunRetentionAsync(IObjectStore? objects = null, CancellationToken cancellationToken = default, ColdLedgerCache? ledger = null)
        {
            await new DuckDbSchemaBootstrapper(Manager, NullLogger<DuckDbSchemaBootstrapper>.Instance).ApplyAsync(cancellationToken);
            var settings = SystemSettingsProvider.FileOnly(Options);
            objects ??= new LocalObjectStore();
            using var cache = new ColdCacheService(settings, new TuningState(), objects, NullLogger<ColdCacheService>.Instance);
            using var retention = new RetentionService(Manager, Options, settings, objects, cache, ledger ?? Ledger,
                _services.GetRequiredService<IServiceScopeFactory>(), NullLogger<RetentionService>.Instance);
            await retention.RunOnceAsync(cancellationToken);
        }

        public Task WriteColdObjectAsync(string key)
        {
            var path = Path.Combine(_directory.FullName, key);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            return File.WriteAllTextAsync(path, "cold object fixture");
        }

        public async Task SetLedgerDeleteFailureAsync(bool enabled)
        {
            await using var scope = _services.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<DatabaseContext>();
            if (enabled)
            {
                await db.Database.ExecuteSqlRawAsync("""
                    CREATE TRIGGER "fixture_block_archive_delete" BEFORE DELETE ON "ColdArchives"
                    BEGIN SELECT RAISE(ABORT, 'fixture'); END
                    """);
            }
            else
            {
                await db.Database.ExecuteSqlRawAsync("""DROP TRIGGER "fixture_block_archive_delete" """);
            }
        }

        public async Task<bool> IsDeletePendingAsync(string key)
        {
            await using var scope = _services.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<DatabaseContext>();
            return await db.Database.SqlQuery<int>(
                $"""SELECT "delete_pending" AS "Value" FROM "ColdArchives" WHERE "ObjectKey" = {key}""")
                .SingleAsync() != 0;
        }

        public async Task<int> CountPendingDeletesAsync()
        {
            await using var scope = _services.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<DatabaseContext>();
            return await db.Database.SqlQueryRaw<int>(
                """SELECT COUNT(*) AS "Value" FROM "ColdArchives" WHERE "delete_pending" = 1""").SingleAsync();
        }

        public async Task BlockBatchLedgerWriteAsync(bool finalization)
        {
            await using var scope = _services.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<DatabaseContext>();
            await db.Database.ExecuteSqlRawAsync(finalization
                ? """
                    CREATE TRIGGER "fixture_block_batch" BEFORE DELETE ON "ColdArchives"
                    WHEN OLD."ObjectKey" LIKE '%/blocked_%'
                    BEGIN SELECT RAISE(ABORT, 'fixture'); END
                    """
                : """
                    CREATE TRIGGER "fixture_block_batch" BEFORE UPDATE OF "delete_pending" ON "ColdArchives"
                    WHEN NEW."ObjectKey" LIKE '%/blocked_%'
                    BEGIN SELECT RAISE(ABORT, 'fixture'); END
                    """);
        }

        public async Task UnblockBatchLedgerWriteAsync()
        {
            await using var scope = _services.CreateAsyncScope();
            await scope.ServiceProvider.GetRequiredService<DatabaseContext>().Database.ExecuteSqlRawAsync(
                """DROP TRIGGER "fixture_block_batch" """);
        }

        public async Task BlockPendingWriteAsync()
        {
            await using var scope = _services.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<DatabaseContext>();
            await db.Database.ExecuteSqlRawAsync("""
                CREATE TRIGGER "fixture_block_pending" BEFORE UPDATE OF "delete_pending" ON "ColdArchives"
                BEGIN SELECT RAISE(ABORT, 'fixture'); END
                """);
        }

        public async Task<List<string>> ReadPersistedKeysAsync()
        {
            await using var scope = _services.CreateAsyncScope();
            return await scope.ServiceProvider.GetRequiredService<DatabaseContext>().ColdArchives.Select(x => x.ObjectKey).ToListAsync();
        }

        public async Task DeleteLedgerRowAsync(string key)
        {
            await using var scope = _services.CreateAsyncScope();
            await scope.ServiceProvider.GetRequiredService<DatabaseContext>().ColdArchives.Where(x => x.ObjectKey == key).ExecuteDeleteAsync();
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
