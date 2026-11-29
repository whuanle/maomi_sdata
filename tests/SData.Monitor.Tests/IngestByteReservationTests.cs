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
