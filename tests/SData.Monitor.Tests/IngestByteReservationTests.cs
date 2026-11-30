using DuckDB.NET.Data;
using Microsoft.Extensions.Logging.Abstractions;
using SData.Infra.Configuration;
using SData.Infra.Services;
using SData.Store;
using SData.Store.Core;
using SData.Store.Models;
using Xunit;

namespace SData.Monitor.Tests;

public class IngestByteReservationTests
{
    [Fact]
    public async Task WaitingRecords_ResumeOnlyWhenTheirBytesFitAfterResize()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var token = deadline.Token;
        var buffer = new IngestBuffer(new TuningState());
        buffer.Resize(8, 68);
        var longLog = NewLog(new string('x', 32));
        var shortLog = NewLog("x");
        var longReceipt = buffer.PersistLogsAsync([longLog], token);
        var shortReceipt = buffer.PersistLogsAsync([shortLog], token);
        Assert.Equal(0, buffer.GetStats().BufferedBytes);
        Assert.False(buffer.Reader.TryRead(out _));

        buffer.Resize(8, 69);
        var shortItem = await buffer.Reader.ReadAsync(token);
        Assert.Same(shortLog, shortItem.Record);
        Assert.Equal(69, buffer.GetStats().BufferedBytes);
        Assert.False(buffer.Reader.TryRead(out _));
        Assert.False(longReceipt.IsCompleted);
        Assert.NotNull(shortItem.Persisted);
        shortItem.Persisted.SetResult();
        await shortReceipt;

        // 读出的小记录仍占 69 B，第二个记录需要额外 100 B。
        buffer.Resize(8, 169);
        var longItem = await buffer.Reader.ReadAsync(token);
        Assert.Same(longLog, longItem.Record);
        Assert.Equal(169, buffer.GetStats().BufferedBytes);
        Assert.NotNull(longItem.Persisted);
        longItem.Persisted.SetResult();
        await longReceipt;
    }

    [Fact]
    public async Task CanceledWaiter_DoesNotBlockAnotherFromUsingNewBudget()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var canceled = new CancellationTokenSource();
        var token = deadline.Token;
        var buffer = new IngestBuffer(new TuningState());
        buffer.Resize(8, 1);
        var canceledLog = NewLog(string.Empty);
        var liveLog = NewLog("keep");
        var canceledWrite = buffer.PersistLogsAsync([canceledLog], canceled.Token);
        var liveWrite = buffer.PersistLogsAsync([liveLog], token);

        await canceled.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => canceledWrite);
        buffer.Resize(8, 72);

        var item = await buffer.Reader.ReadAsync(token);
        Assert.Same(liveLog, item.Record);
        Assert.Equal(72, buffer.GetStats().BufferedBytes);
        Assert.False(buffer.Reader.TryRead(out _));
        Assert.NotNull(item.Persisted);
        item.Persisted.SetResult();
        await liveWrite;
        Assert.False(buffer.HasPersistWaiters);
    }

    [Fact]
    public async Task Commit_ReleasesBudgetForWaitingMqRecordBeforeItsOwnReceipt()
    {
        var root = Directory.CreateTempSubdirectory("sdata-wait-for-ingest-budget-");
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        var token = deadline.Token;
        try
        {
            var options = new SystemOptions();
            options.DuckDb.Path = Path.Combine(root.FullName, "budget.duckdb");
            await using var manager = new DuckDbConnectionManager(options, NullLogger<DuckDbConnectionManager>.Instance);
            await manager.InitializeAsync(token, threads: 2);
            var tuning = new TuningState();
            var buffer = new IngestBuffer(tuning);
            buffer.Resize(8, 68);
            var first = NewLog(string.Empty);
            var second = NewLog(string.Empty);
            second.Timestamp = first.Timestamp;
            await manager.EnsureDayTablesAsync(TimeTables.LogsPrefix, [first.Timestamp], token);
            Assert.True(buffer.TryEnqueueLog(first));
            var receipt = buffer.PersistLogsAsync([second], token);
            Assert.Equal(1, buffer.GetStats().TotalBuffered);
            Assert.Equal(68, buffer.GetStats().BufferedBytes);
            Assert.False(receipt.IsCompleted);

            using var writer = CreateWriter(buffer, manager, tuning);
            await writer.StartAsync(token);
            try
            {
                await receipt;
                Assert.Equal(0, buffer.GetStats().BufferedBytes);
                Assert.Equal(2, buffer.GetStats().Processed["log"]);
                Assert.Equal(2, await manager.CountAsync(TimeTables.Name(TimeTables.LogsPrefix, first.Timestamp), token));
            }
            finally
            {
                await writer.StopAsync(CancellationToken.None);
            }
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    [Theory]
    [InlineData("single", 4096, 0, 1)]
    [InlineData("batch", 1, 8192, 2)]
    [InlineData("mq", 4096, 0, 1)]
    [InlineData("reuse", 1, 8192, 2)]
    public async Task Commit_ReleasesTheAdmissionReservation(string input, int admittedLength, int writtenLength, int expectedRows)
    {
        var root = Directory.CreateTempSubdirectory("sdata-ingest-reservations-");
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        var token = deadline.Token;
        try
        {
            var options = new SystemOptions();
            options.DuckDb.Path = Path.Combine(root.FullName, "reservations.duckdb");
            await using var manager = new DuckDbConnectionManager(options, NullLogger<DuckDbConnectionManager>.Instance);
            await manager.InitializeAsync(token, threads: 2);
            var tuning = new TuningState();
            var buffer = new IngestBuffer(tuning);
            buffer.Resize(10, 50_000);
            var log = NewLog(new string('x', admittedLength));
            Task? mq = null;
            switch (input)
            {
                case "single":
                    Assert.True(buffer.TryEnqueueLog(log));
                    break;
                case "batch":
                    Assert.Equal(2, buffer.TryEnqueueLogs([log, NewLog("unchanged")]).Accepted);
                    break;
                case "mq":
                    mq = buffer.PersistLogsAsync([log], token);
                    Assert.False(mq.IsCompleted);
                    break;
                case "reuse":
                    Assert.True(buffer.TryEnqueueLog(log));
                    log.Body = new string('x', writtenLength);
                    Assert.True(buffer.TryEnqueueLog(log));
                    break;
            }

            var before = buffer.GetStats();
            Assert.Equal(expectedRows, before.TotalBuffered);
            Assert.True(before.BufferedBytes > admittedLength);
            log.Body = new string('x', writtenLength);

            using var writer = CreateWriter(buffer, manager, tuning);
            await writer.StartAsync(token);
            try
            {
                if (mq != null)
                {
                    await mq;
                }

                await WaitUntilAsync(() => buffer.GetStats().Processed["log"] == expectedRows, token);
                var committed = buffer.GetStats();
                Assert.Equal(0, committed.BufferedBytes);
                Assert.Equal(0, committed.TotalBuffered);
                Assert.False(buffer.CanAcceptBytes(50_001));
                Assert.True(buffer.CanAcceptBytes(50_000));
                Assert.Equal(expectedRows, await manager.CountAsync(TimeTables.Name(TimeTables.LogsPrefix, log.Timestamp), token));
            }
            finally
            {
                await writer.StopAsync(CancellationToken.None);
            }
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task FailedFlush_HoldsTheReservationUntilTheRetriedCommit()
    {
        var root = Directory.CreateTempSubdirectory("sdata-ingest-reservation-retry-");
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        var token = deadline.Token;
        try
        {
            var options = new SystemOptions();
            options.DuckDb.Path = Path.Combine(root.FullName, "reservations.duckdb");
            var log = NewLog(new string('x', 4096));
            var logTable = TimeTables.Name(TimeTables.LogsPrefix, log.Timestamp);
            var metricTable = TimeTables.Name(TimeTables.MetricsPrefix, log.Timestamp);
            await using (var connection = new DuckDBConnection($"Data Source={options.DuckDb.Path}"))
            {
                await connection.OpenAsync(token);
                await using var command = connection.CreateCommand();
                command.CommandText = $"CREATE TABLE {logTable} (legacy_only INTEGER)";
                await command.ExecuteNonQueryAsync(token);
            }

            await using var manager = new DuckDbConnectionManager(options, NullLogger<DuckDbConnectionManager>.Instance);
            await manager.InitializeAsync(token, threads: 2);
            var tuning = new TuningState();
            var buffer = new IngestBuffer(tuning);
            Assert.True(buffer.TryEnqueueMetric(new MetricPointRecord { Timestamp = log.Timestamp, Name = "rollback", Kind = "gauge" }));
            var receipt = buffer.PersistLogsAsync([log], token);
            var reserved = buffer.GetStats().BufferedBytes;

            using var writer = CreateWriter(buffer, manager, tuning);
            await writer.StartAsync(token);
            try
            {
                await WaitUntilAsync(() => buffer.GetStats().WriterFailure is not null, token);
                var failed = buffer.GetStats();
                Assert.Equal(reserved, failed.BufferedBytes);
                Assert.Equal(0, failed.TotalBuffered);
                Assert.Equal(0, failed.Processed["log"]);
                Assert.Equal(0, failed.Processed["metric"]);
                Assert.False(receipt.IsCompleted);
                Assert.Equal(0, await manager.CountAsync(metricTable, token));

                log.Body = string.Empty;
                await manager.DropTableAsync(logTable, token);
                await receipt;

                var retried = buffer.GetStats();
                Assert.Equal(0, retried.BufferedBytes);
                Assert.Equal(1, retried.Processed["log"]);
                Assert.Equal(1, retried.Processed["metric"]);
                Assert.Equal(1, await manager.CountAsync(logTable, token));
                Assert.Equal(1, await manager.CountAsync(metricTable, token));
            }
            finally
            {
                await writer.StopAsync(CancellationToken.None);
            }
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    private static LogRecord NewLog(string body) => new() { Timestamp = DateTimeOffset.UtcNow, Body = body };

    private static IngestWriterService CreateWriter(IngestBuffer buffer, DuckDbConnectionManager manager, ITuningState tuning)
    {
        var ids = new DefaultIdProvider(1);
        return new IngestWriterService(buffer, manager, tuning, new ResourceInterner(ids), ids, NullLogger<IngestWriterService>.Instance);
    }

    private static async Task WaitUntilAsync(Func<bool> condition, CancellationToken cancellationToken)
    {
        while (!condition())
        {
            await Task.Delay(10, cancellationToken);
        }
    }
}
