using System.Text;
using Microsoft.Extensions.Logging.Abstractions;
using SData.Infra.Configuration;
using SData.Ingest;
using SData.Ingest.Consumers;
using SData.Ingest.Services;
using SData.Store;
using SData.Store.Models;
using Xunit;

namespace SData.Monitor.Tests;

public class MqByteCeilingTests
{
    [Fact]
    public async Task PersistLogs_RejectsOversizedTrailingRecordBeforeAnyAdmission()
    {
        var buffer = new IngestBuffer(new SmallBudget());
        using var deadline = new CancellationTokenSource(TimeSpan.FromMilliseconds(350));
        var failure = await Record.ExceptionAsync(() => buffer.PersistLogsAsync(
            [new LogRecord { Body = "fits" }, new LogRecord { Body = new string('x', 445) }],
            deadline.Token));

        var tooLarge = Assert.IsType<IngestRecordTooLargeException>(failure);
        Assert.Equal(513, tooLarge.EstimatedBytes);
        Assert.Equal(512, tooLarge.CeilingBytes);
        Assert.False(buffer.HasPersistWaiters);
        var stats = buffer.GetStats();
        Assert.Equal(0, stats.TotalBuffered);
        Assert.Equal(0, stats.BufferedBytes);
        Assert.Equal(0, stats.Dropped["log"]);
    }

    [Fact]
    public async Task AtHardCeiling_WaitsForResizeAndKeepsItsReceipt()
    {
        var buffer = new IngestBuffer(new SmallBudget());
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var token = deadline.Token;
        var log = new LogRecord { Body = new string('x', 444) };
        var persist = buffer.PersistLogsAsync([log], token);
        Assert.False(persist.IsCompleted);
        Assert.Equal(0, buffer.GetStats().BufferedBytes);

        buffer.Resize(8, 512);
        var entry = await buffer.Reader.ReadAsync(token);
        Assert.Same(log, entry.Record);
        Assert.Equal(512, buffer.GetStats().BufferedBytes);
        Assert.NotNull(entry.Persisted);
        Assert.False(persist.IsCompleted);
        entry.Persisted.SetResult();
        await persist;
    }

    [Fact]
    public async Task Consumer_ReportsTheHardLimitAndKeepsTheBrokerMessageUnconfirmed()
    {
        const long id = 65_535;
        var topic = new MqTopicOptions { Name = "logs", Format = "raw" };
        var instance = new MqInstanceOptions { Id = id, Name = "test", Topics = [topic] };
        var buffer = new IngestBuffer(new SmallBudget());
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        MqRuntime.Start(id, [("logs", "exact")]);
        MqRuntime.Connected(id);

        var processing = MqConsumerSupport.ProcessMessageAsync(instance, topic, Encoding.UTF8.GetBytes(new string('x', 1024)),
            "test:logs", buffer, new MqLogDecoder(new OtlpProtoParserService()), NullLogger.Instance, stop.Token);
        try
        {
            var snapshot = MqRuntime.Snapshot().Single(item => item.InstanceId == id);
            var state = Assert.Single(snapshot.Topics);
            Assert.False(processing.IsCompleted);
            Assert.Equal("persist", state.Stage);
            Assert.Equal(1, state.BlockedMessages);
            Assert.Equal("record_too_large", Assert.Single(state.Failures).Code);
            Assert.Equal(0, state.PendingPersistence);
            Assert.Equal(0, state.PersistedRecords);
            Assert.Equal(0, state.PendingConfirmation);
            Assert.Equal(0, state.ConfirmedMessages);
            Assert.Equal(0, snapshot.RetryAttempt);
            Assert.Equal(0, buffer.GetStats().TotalBuffered);
        }
        finally
        {
            await stop.CancelAsync();
            try
            {
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => processing);
                Assert.Equal(0, MqRuntime.Snapshot().Single(item => item.InstanceId == id).Topics[0].BlockedMessages);
            }
            finally
            {
                MqRuntime.Remove(id);
                MqRetry.Remove(id);
            }
        }
    }

    private sealed class SmallBudget : ITuningState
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

        public long BufferByteBudgetCeilingBytes => 512;

        public int BufferCapacityCeiling => 8;

        public int BufferCapacity => 8;

        public long BufferByteBudgetBytes => 256;

        public int BatchSize => 8;

        public int FlushIntervalMs => 1;

        public void ApplyBufferAdjustment(BufferAdjustment adjustment) => throw new NotSupportedException();
    }
}
