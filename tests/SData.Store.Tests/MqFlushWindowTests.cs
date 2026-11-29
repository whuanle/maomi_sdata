using Microsoft.Extensions.Logging.Abstractions;
using SData.Infra.Configuration;
using SData.Infra.Services;
using SData.Store.Core;
using SData.Store.Models;
using Xunit;

namespace SData.Store.Tests;

/// <summary>低水位凑批期间新到落库回执的真实 DuckDB 验证.</summary>
[Collection("content-root-serial")]
public class MqFlushWindowTests
{
    [Fact]
    public async Task PersistLogsAsync_DuringLowWaterWait_FlushesWithoutWaitingForWindow()
    {
        var directory = Path.Combine(Path.GetTempPath(), "sdata-mq-window-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        var options = new SystemOptions();
        options.DuckDb.Path = Path.Combine(directory, "receipt.duckdb");
        var tuning = new TuningState();
        tuning.ApplyBufferAdjustment(new BufferAdjustment(tuning.BufferCapacity, tuning.BufferByteBudgetBytes, tuning.BatchSize, 4000, "test"));
        var buffer = new IngestBuffer(tuning);
        var ids = new DefaultIdProvider(1);
        var now = DateTimeOffset.UtcNow;
        var table = TimeTables.Name(TimeTables.LogsPrefix, now);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));

        try
        {
            await using var manager = new DuckDbConnectionManager(options, NullLogger<DuckDbConnectionManager>.Instance);
            await manager.InitializeAsync(threads: 2, cancellationToken: timeout.Token);
            await manager.EnsureDayTablesAsync(TimeTables.LogsPrefix, [now], timeout.Token);
            using var writer = new IngestWriterService(buffer, manager, tuning, new ResourceInterner(ids), ids, NullLogger<IngestWriterService>.Instance);
            Assert.True(buffer.TryEnqueueLog(new LogRecord { Timestamp = now, Body = "ordinary" }));
            await writer.StartAsync(timeout.Token);
            try
            {
                // 先让只有普通日志的后台写入进入低水位窗口。
                await Task.Delay(100, timeout.Token);
                Assert.Equal(1, buffer.Reader.Count);
                Assert.Equal(0, await manager.CountAsync(table, timeout.Token));

                var receipt = buffer.PersistLogsAsync([new LogRecord { Timestamp = now, Body = "receipt" }], timeout.Token);
                await receipt.WaitAsync(TimeSpan.FromSeconds(2), timeout.Token);

                Assert.Equal(2, await manager.CountAsync(table, timeout.Token));
            }
            finally
            {
                await writer.StopAsync(CancellationToken.None);
            }
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }
}
