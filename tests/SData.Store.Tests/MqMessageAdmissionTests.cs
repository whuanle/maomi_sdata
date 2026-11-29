using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using SData.Infra.Configuration;
using SData.Infra.Services;
using SData.Ingest;
using SData.Ingest.Consumers;
using SData.Ingest.Services;
using SData.Store.Core;
using SData.Store.Models;
using Xunit;

namespace SData.Store.Tests;

/// <summary>真实写入器下的 MQ 消息准入和动态预算回归.</summary>
[Collection("content-root-serial")]
public class MqMessageAdmissionTests
{
    [Fact]
    public async Task OversizedRecordLeavesNoPrefixOnRetry()
    {
        await using var harness = await Harness.CreateAsync(1024);
        await harness.Writer.StartAsync(CancellationToken.None);
        var topic = new MqTopicOptions { Name = "admission-test" };
        var instance = new MqInstanceOptions { Id = Random.Shared.NextInt64(1, long.MaxValue), Name = "admission-test", Topics = [topic] };
        MqRuntime.Start(instance.Id, [(topic.Name, topic.MatchMode)]);
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            var records = new List<LogRecord> { harness.Log(10), harness.Log(2048) };
            for (var attempt = 0; attempt < 2; attempt++)
            {
                await Assert.ThrowsAnyAsync<InvalidOperationException>(() =>
                    MqConsumerSupport.PersistAsync(instance, topic, records, harness.Buffer, timeout.Token));
                Assert.Equal(0, await harness.Manager.CountAsync(harness.Table, timeout.Token));
                Assert.False(harness.Buffer.HasPersistWaiters);
                Assert.Equal(0, harness.Buffer.GetStats().BufferedBytes);
            }

            var rejected = Assert.Single(MqRuntime.Snapshot().Single(item => item.InstanceId == instance.Id).Topics);
            Assert.Equal(0, rejected.PendingConfirmation);
            Assert.Contains(rejected.Failures, failure => failure.Code == "record_over_buffer_budget");

            harness.Buffer.Resize(64, 4096);
            await MqConsumerSupport.PersistAsync(instance, topic, records, harness.Buffer, timeout.Token);
            Assert.Equal(2, await harness.Manager.CountAsync(harness.Table, timeout.Token));
            var accepted = Assert.Single(MqRuntime.Snapshot().Single(item => item.InstanceId == instance.Id).Topics);
            Assert.Equal(1, accepted.PendingConfirmation);
            Assert.Equal(2, accepted.PersistedRecords);
        }
        finally
        {
            MqRuntime.Remove(instance.Id);
        }
    }

    [Fact]
    public async Task ShrinkLetsPreviouslyAdmittedMessageFinishAfterExistingBytesDrain()
    {
        await using var harness = await Harness.CreateAsync(4096);
        Assert.True(harness.Buffer.TryEnqueueLog(harness.Log(3000)));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        var receipt = harness.Buffer.PersistLogsAsync([harness.Log(10), harness.Log(2048)], timeout.Token);
        Assert.Equal(2, harness.Buffer.Reader.Count);
        Assert.False(receipt.IsCompleted);

        harness.Buffer.Resize(64, 1024);
        await harness.Writer.StartAsync(CancellationToken.None);
        await receipt;

        Assert.Equal(3, await harness.Manager.CountAsync(harness.Table, timeout.Token));
        Assert.Equal(0, harness.Buffer.GetStats().BufferedBytes);
        Assert.Equal(1024, harness.Buffer.GetStats().ByteBudgetBytes);
    }

    [Fact]
    public async Task IndividuallyFittingRecordsStillStreamBeyondTotalByteBudget()
    {
        await using var harness = await Harness.CreateAsync(1024);
        await harness.Writer.StartAsync(CancellationToken.None);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        var records = Enumerable.Range(0, 20).Select(_ => harness.Log(128)).ToArray();

        await harness.Buffer.PersistLogsAsync(records, timeout.Token);

        Assert.Equal(records.Length, await harness.Manager.CountAsync(harness.Table, timeout.Token));
        Assert.Equal(0, harness.Buffer.GetStats().BufferedBytes);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task BudgetOnlyRetriesDoNotDecodeAgainUntilTheLargestRecordFits(bool cancel)
    {
        await using var harness = await Harness.CreateAsync(1024);
        await harness.Writer.StartAsync(CancellationToken.None);
        var topic = new MqTopicOptions { Name = "budget-retry-test", Format = "json" };
        var instance = new MqInstanceOptions
        {
            Id = Random.Shared.NextInt64(1, long.MaxValue), Name = "budget-retry-test",
            RetryInitialSeconds = 1, RetryMaxSeconds = 1, Topics = [topic],
        };
        MqRuntime.Start(instance.Id, [(topic.Name, topic.MatchMode)]);
        var decoder = new CountingDecoder();
        var timestampMs = harness.Log(0).Timestamp.ToUnixTimeMilliseconds();
        var payload = JsonSerializer.SerializeToUtf8Bytes(new[]
        {
            new { timestampMs, body = new string('a', 1600) },
            new { timestampMs, body = new string('b', 3500) },
        });
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        var processing = MqConsumerSupport.ProcessMessageAsync(instance, topic, payload, "test:budget",
            harness.Buffer, decoder, NullLogger.Instance, timeout.Token);
        MqTopicRuntimeItem State() => MqRuntime.Snapshot().Single(item => item.InstanceId == instance.Id).Topics.Single();
        try
        {
            Assert.Contains(State().Failures, failure => failure.Code == "record_over_buffer_budget");
            harness.Buffer.Resize(64, 2500);
            while (!State().Failures.Any(failure => failure.Code == "record_over_buffer_budget" && failure.Occurrences >= 3))
            {
                await Task.Delay(15, timeout.Token);
            }

            Assert.Equal(1, decoder.Calls);
            Assert.Equal(1, State().BlockedMessages);
            Assert.Equal(0, State().PendingConfirmation);
            Assert.Equal(0, await harness.Manager.CountAsync(harness.Table, timeout.Token));
            if (cancel)
            {
                await timeout.CancelAsync();
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => processing);
                Assert.Equal(1, decoder.Calls);
                Assert.Equal(0, State().BlockedMessages);
                return;
            }

            harness.Buffer.Resize(64, 8192);
            await processing;
            Assert.Equal(2, decoder.Calls);
            Assert.Equal(1, State().PendingConfirmation);
            Assert.Contains(State().Failures, failure => failure.Code == "record_over_buffer_budget" && failure.RecoveredAt.HasValue);
            Assert.Equal(2, await harness.Manager.CountAsync(harness.Table, timeout.Token));
        }
        finally
        {
            await timeout.CancelAsync();
            try
            {
                await processing;
            }
            catch (OperationCanceledException) when (timeout.IsCancellationRequested)
            {
                // 结束仍在退避中的测试消息。
            }
            MqRuntime.Remove(instance.Id);
            MqRetry.Remove(instance.Id);
        }
    }

    private sealed class CountingDecoder : IMqLogDecoder
    {
        private readonly MqLogDecoder _decoder = new(new OtlpProtoParserService());
        private int _calls;

        public int Calls => Volatile.Read(ref _calls);

        public bool TryDecode(byte[] payload, MqTopicOptions topic, string source, out List<LogRecord> records, out string? error)
        {
            Interlocked.Increment(ref _calls);
            return _decoder.TryDecode(payload, topic, source, out records, out error);
        }
    }

    private sealed class Harness(string directory, DuckDbConnectionManager manager, IngestWriterService writer, IngestBuffer buffer, DateTimeOffset day)
        : IAsyncDisposable
    {
        public DuckDbConnectionManager Manager => manager;
        public IngestWriterService Writer => writer;
        public IngestBuffer Buffer => buffer;
        public string Table => TimeTables.Name(TimeTables.LogsPrefix, day);

        public static async Task<Harness> CreateAsync(long budget)
        {
            var directory = Directory.CreateTempSubdirectory("sdata-mq-admission-").FullName;
            var options = new SystemOptions { DuckDb = { Path = Path.Combine(directory, "store.duckdb") } };
            var tuning = new TuningState();
            var buffer = new IngestBuffer(tuning);
            buffer.Resize(64, budget);
            var ids = new DefaultIdProvider(1);
            var manager = new DuckDbConnectionManager(options, NullLogger<DuckDbConnectionManager>.Instance);
            await manager.InitializeAsync(threads: 2);
            var day = DateTimeOffset.UtcNow;
            await manager.EnsureDayTablesAsync(TimeTables.LogsPrefix, [day]);
            var writer = new IngestWriterService(buffer, manager, tuning, new ResourceInterner(ids), ids, NullLogger<IngestWriterService>.Instance);
            return new Harness(directory, manager, writer, buffer, day);
        }

        public LogRecord Log(int length) => new() { Timestamp = day, Service = "admission-test", Severity = "INFO", Body = new string('a', length) };

        public async ValueTask DisposeAsync()
        {
            await writer.StopAsync(CancellationToken.None);
            writer.Dispose();
            await manager.DisposeAsync();
            Directory.Delete(directory, recursive: true);
        }
    }
}
