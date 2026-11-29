using SData.Store;
using SData.Store.Models;
using Xunit;

namespace SData.Monitor.Tests;

public class IngestBufferTelemetryTests
{
    [Fact]
    public async Task BufferedKinds_FollowAcceptedWritesAndReads()
    {
        var buffer = new IngestBuffer(new TuningState());
        buffer.Resize(5, 1_000_000);
        Assert.True(buffer.TryEnqueueLog(new LogRecord()));
        Assert.Equal(2, buffer.TryEnqueueSpans([new SpanRecord(), new SpanRecord()]).Accepted);
        Assert.True(buffer.TryEnqueueMetric(new MetricPointRecord()));
        Assert.Equal(2, buffer.TryEnqueueLogs([new LogRecord(), new LogRecord()]).Dropped);
        Assert.True(buffer.Reader.TryPeek(out var next));
        Assert.Equal(IngestKind.Log, next.Kind);

        var queued = buffer.GetStats();
        Assert.Equal(4, queued.TotalBuffered);
        Assert.Equal(1, queued.Buffered["log"]);
        Assert.Equal(2, queued.Buffered["trace"]);
        Assert.Equal(1, queued.Buffered["metric"]);
        Assert.Equal(0, queued.Buffered["telemetry"]);
        Assert.Equal(2, queued.Dropped["log"]);
        Assert.Equal(0, queued.Processed["log"]);

        Assert.Equal(IngestKind.Log, (await buffer.Reader.ReadAsync()).Kind);
        Assert.True(buffer.Reader.TryRead(out var span));
        Assert.Equal(IngestKind.Trace, span.Kind);
        var remaining = buffer.GetStats();
        Assert.Equal(2, remaining.TotalBuffered);
        Assert.Equal(0, remaining.Buffered["log"]);
        Assert.Equal(1, remaining.Buffered["trace"]);
        Assert.Equal(1, remaining.Buffered["metric"]);
        Assert.Equal(0, remaining.Processed["log"]);
        Assert.Equal(2, remaining.Dropped["log"]);
    }

    [Fact]
    public async Task BufferedKinds_IncludeMqRowsUntilReadWithoutCompletingTheReceipt()
    {
        var buffer = new IngestBuffer(new TuningState());
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var persisted = buffer.PersistLogsAsync([new LogRecord(), new LogRecord()], timeout.Token);

        Assert.Equal(0, buffer.ApproximateBufferedCount);
        Assert.Equal(2, buffer.GetStats().TotalBuffered);
        Assert.Equal(2, buffer.GetStats().Buffered["log"]);
        Assert.Equal(0, buffer.GetStats().Buffered["metric"]);
        var first = await buffer.Reader.ReadAsync(timeout.Token);
        var last = await buffer.Reader.ReadAsync(timeout.Token);
        Assert.Null(first.Persisted);
        Assert.NotNull(last.Persisted);
        Assert.False(persisted.IsCompleted);
        Assert.Equal(0, buffer.GetStats().Buffered["log"]);
        Assert.Equal(0, buffer.GetStats().TotalBuffered);

        last.Persisted.SetResult();
        await persisted;
    }

    [Fact]
    public async Task BufferedKinds_ExcludeWaitingMqWritersAndRecoverAfterCancellation()
    {
        const int channelCapacity = 1024;
        var buffer = new IngestBuffer(new SmallTuning());
        using var canceled = new CancellationTokenSource();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var pending = Enumerable.Repeat(new LogRecord(), channelCapacity + 1).ToArray();
        var canceledWrite = buffer.PersistLogsAsync(pending, canceled.Token);

        Assert.False(canceledWrite.IsCompleted);
        Assert.Equal(channelCapacity, buffer.GetStats().TotalBuffered);
        Assert.Equal(channelCapacity, buffer.GetStats().Buffered["log"]);
        await canceled.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => canceledWrite);
        Assert.Equal(channelCapacity, buffer.GetStats().Buffered["log"]);

        var finalRecord = new LogRecord { Body = "last" };
        var finalWrite = buffer.PersistLogsAsync([finalRecord], timeout.Token);
        var records = new List<object>(channelCapacity + 1);
        for (var i = 0; i < channelCapacity; i++)
        {
            var item = await buffer.Reader.ReadAsync(timeout.Token);
            Assert.Null(item.Persisted);
            records.Add(item.Record);
        }

        var last = await buffer.Reader.ReadAsync(timeout.Token);
        Assert.Same(finalRecord, last.Record);
        Assert.NotNull(last.Persisted);
        Assert.False(finalWrite.IsCompleted);
        records.Add(last.Record);
        buffer.MarkProcessed(IngestKind.Log, records);
        last.Persisted.SetResult();
        await finalWrite;

        var drained = buffer.GetStats();
        Assert.Equal(0, drained.TotalBuffered);
        Assert.Equal(0, drained.Buffered["log"]);
        Assert.Equal(0, drained.BufferedBytes);
        Assert.Equal(channelCapacity + 1, drained.Processed["log"]);
    }

    private sealed class SmallTuning : ITuningState
    {
        public TuningSnapshot Snapshot => new();
        public int EffectiveCores => 1;
        public long MemoryLimitBytes => 1_000_000;
        public string DuckDbMemoryLimit => "1MB";
        public long DuckDbMemoryLimitBytes => 1_000_000;
        public int DuckDbThreads => 1;
        public int DuckDbMaxConcurrentQueries => 1;
        public int AgentsGlobalConcurrency => 1;
        public int AgentsPerKeyConcurrency => 1;
        public long ColdCacheMaxBytes => 1_000_000;
        public long AlertMaxPendingDeliveries => 1;
        public long BufferByteBudgetCeilingBytes => BufferByteBudgetBytes;
        public int BufferCapacityCeiling => BufferCapacity;
        public int BufferCapacity => 8;
        public long BufferByteBudgetBytes => 1_000_000;
        public int BatchSize => 8;
        public int FlushIntervalMs => 1;
        public void ApplyBufferAdjustment(BufferAdjustment adjustment) => throw new NotSupportedException();
    }
}
