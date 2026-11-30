using Microsoft.Extensions.Logging.Abstractions;
using SData.Infra.Configuration;
using SData.Infra.Services;
using SData.Store.Core;
using SData.Store.Models;
using Xunit;

namespace SData.Store.Tests;

[Collection("content-root-serial")]
public class IngestBufferBudgetTests
{
    [Fact]
    public async Task Flush_ReleasesExactlyTheBytesReservedByEachQueuedItem()
    {
        var directory = Directory.CreateTempSubdirectory("sdata-ingest-budget-").FullName;
        try
        {
            var options = new SystemOptions { DuckDb = { Path = Path.Combine(directory, "budget.duckdb") } };
            var tuning = new TuningState();
            var buffer = new IngestBuffer(tuning);
            var ids = new DefaultIdProvider(1);
            await using var manager = new DuckDbConnectionManager(options, NullLogger<DuckDbConnectionManager>.Instance);
            await manager.InitializeAsync(threads: 2);
            using var writer = new IngestWriterService(buffer, manager, tuning, new ResourceInterner(ids), ids, NullLogger<IngestWriterService>.Instance);
            var log = new LogRecord { Timestamp = DateTimeOffset.UtcNow, Body = "small" };

            Assert.True(buffer.TryEnqueueLog(log));
            var firstReservation = buffer.GetStats().BufferedBytes;
            log.Body = "已扩展的测试正文";
            Assert.Equal(1, buffer.TryEnqueueLogs([log]).Accepted);
            Assert.True(buffer.GetStats().BufferedBytes > 2 * firstReservation);

            Assert.True(buffer.Reader.TryRead(out var first));
            Assert.True(buffer.Reader.TryRead(out var second));
            buffer.ReleaseSlots(2);
            await writer.FlushAsync([first, second], default);

            Assert.Equal(0, buffer.GetStats().BufferedBytes);
            Assert.Equal(2, buffer.GetStats().Processed["log"]);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public void FullRowGateRejectsTheBatchWithoutChangingTheByteBudget()
    {
        var buffer = new IngestBuffer(new TuningState());
        buffer.Resize(3, 1024);
        Assert.True(buffer.TryEnqueueLog(new LogRecord { Body = "one" }));
        Assert.True(buffer.TryEnqueueLog(new LogRecord { Body = "two" }));
        var reserved = buffer.GetStats().BufferedBytes;

        var records = new[] { new LogRecord { Body = "three" }, new LogRecord { Body = "four" } };
        var result = buffer.TryEnqueueLogs(records);

        Assert.Equal(0, result.Accepted);
        Assert.Equal(2, result.Dropped);
        Assert.Equal(records, result.Rejected);
        Assert.Equal(2, buffer.Reader.Count);
        Assert.Equal(reserved, buffer.GetStats().BufferedBytes);
    }
}
