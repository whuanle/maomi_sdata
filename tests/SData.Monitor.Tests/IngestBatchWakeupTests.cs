using Microsoft.Extensions.Logging.Abstractions;
using SData.Infra.Configuration;
using SData.Infra.Services;
using SData.Store;
using SData.Store.Core;
using SData.Store.Models;
using Xunit;

namespace SData.Monitor.Tests;

public class IngestBatchWakeupTests
{
    [Theory]
    [InlineData("mq", 5_000, 2)]
    [InlineData("mq-budget", 5_000, 2)]
    [InlineData("watermark", 5_000, 4)]
    [InlineData("deadline", 250, 1)]
    [InlineData("stop", 5_000, 0)]
    public async Task LowWaterWait_FlushesOrCancelsWhenItsConditionChanges(string trigger, int flushInterval, int expectedRows)
    {
        var root = Directory.CreateTempSubdirectory("sdata-batch-wakeup-");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(6));
        var token = timeout.Token;
        try
        {
            var options = new SystemOptions();
            options.DuckDb.Path = Path.Combine(root.FullName, "writer.duckdb");
            await using var manager = new DuckDbConnectionManager(options, NullLogger<DuckDbConnectionManager>.Instance);
            await manager.InitializeAsync(token, threads: 2);
            var today = DateTimeOffset.UtcNow;
            await manager.EnsureDayTablesAsync(TimeTables.LogsPrefix, [today], token);
            var tuning = new ProbeTuning(flushInterval);
            var buffer = new IngestBuffer(tuning);
            if (trigger == "mq-budget")
            {
                buffer.Resize(16, 72); // seed 本身占满预算，MQ 需要先提交 seed。
            }

            Assert.True(buffer.TryEnqueueLog(Log("seed")));
            var ids = new DefaultIdProvider(1);
            using var writer = new IngestWriterService(buffer, manager, tuning, new ResourceInterner(ids), ids,
                NullLogger<IngestWriterService>.Instance);
            await writer.StartAsync(token);
            try
            {
                await tuning.BatchWaitEntered.Task.WaitAsync(token);
                switch (trigger)
                {
                    case "mq":
                    case "mq-budget":
                        Assert.Equal(0, buffer.GetStats().Processed["log"]);
                        await buffer.PersistLogsAsync([Log("mq")], token).WaitAsync(TimeSpan.FromSeconds(2), token);
                        break;
                    case "watermark":
                        Assert.Equal(0, buffer.GetStats().Processed["log"]);
                        Assert.Equal(3, buffer.TryEnqueueLogs([Log("a"), Log("b"), Log("c")]).Accepted);
                        await WaitForRowsAsync().WaitAsync(TimeSpan.FromSeconds(2), token);
                        break;
                    case "deadline":
                        await WaitForRowsAsync().WaitAsync(TimeSpan.FromSeconds(2), token);
                        Assert.True(System.Diagnostics.Stopwatch.GetElapsedTime(tuning.EnteredAt) >= TimeSpan.FromMilliseconds(150));
                        break;
                    case "stop":
                        await writer.StopAsync(token).WaitAsync(TimeSpan.FromSeconds(2), token);
                        Assert.Equal(1, buffer.GetStats().TotalBuffered);
                        break;
                }

                Assert.Equal(expectedRows, await manager.CountAsync(TimeTables.Name(TimeTables.LogsPrefix, today), token));
                Assert.Equal(expectedRows, buffer.GetStats().Processed["log"]);
            }
            finally
            {
                await writer.StopAsync(CancellationToken.None);
            }

            LogRecord Log(string body) => new() { Timestamp = today, Body = body };

            async Task WaitForRowsAsync()
            {
                while (buffer.GetStats().Processed["log"] != expectedRows)
                {
                    await Task.Delay(10, token);
                }
            }
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    private sealed class ProbeTuning(int flushInterval) : ITuningState
    {
        private int _intervalReads;

        public TaskCompletionSource BatchWaitEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public long EnteredAt { get; private set; }
        public TuningSnapshot Snapshot => new();
        public int EffectiveCores => 1;
        public long MemoryLimitBytes => 100_000_000;
        public string DuckDbMemoryLimit => "50MB";
        public long DuckDbMemoryLimitBytes => 50_000_000;
        public int DuckDbThreads => 1;
        public int DuckDbMaxConcurrentQueries => 1;
        public int AgentsGlobalConcurrency => 1;
        public int AgentsPerKeyConcurrency => 1;
        public long ColdCacheMaxBytes => 1_000_000;
        public long AlertMaxPendingDeliveries => 1;
        public long BufferByteBudgetCeilingBytes => BufferByteBudgetBytes;
        public int BufferCapacityCeiling => BufferCapacity;
        public int BufferCapacity => 16;
        public long BufferByteBudgetBytes => 1_000_000;
        public int BatchSize => 8;

        public int FlushIntervalMs
        {
            get
            {
                // 首次读取来自写入器启动日志，第二次来自低水位等待。
                if (Interlocked.Increment(ref _intervalReads) == 2)
                {
                    EnteredAt = System.Diagnostics.Stopwatch.GetTimestamp();
                    BatchWaitEntered.TrySetResult();
                }

                return flushInterval;
            }
        }

        public void ApplyBufferAdjustment(BufferAdjustment adjustment) => throw new NotSupportedException();
    }
}
