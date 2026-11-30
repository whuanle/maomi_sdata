using System.Text;
using Xunit;
using SData.Infra.Configuration;
using SData.Ingest.Consumers;
using SData.Ingest.Services;
using SData.Store;
using SData.Store.Models;

namespace SData.Ingest.Tests;

[Collection("mq-runtime")]
public class MqRuntimeTests
{
    [Fact]
    public void WindowExpiresWithoutLosingSessionCounters()
    {
        var id = Random.Shared.NextInt64(1_000_000, long.MaxValue);
        try
        {
            MqRuntime.Start(id, [("logs-", "prefix")]);
            MqRuntime.Connected(id);
            Parallel.For(0, 120, _ => MqRuntime.Received(id, "logs-", "prefix", "logs-a", 10));
            MqRuntime.Received(id, "logs-", "prefix", "logs-b", 10);
            MqRuntime.Persisted(id, "logs-", "prefix", 242);
            MqRuntime.Decoded(id, "logs-", "prefix", true);
            MqRuntime.ConfirmationFailed(id, "logs-", "prefix");
            MqRuntime.Persisted(id, "logs-", "prefix", 1);
            var snapshot = MqRuntime.Snapshot().Single(x => x.InstanceId == id);
            var topic = Assert.Single(snapshot.Topics);
            Assert.Equal(121, topic.ReceivedMessages);
            Assert.Equal(2, topic.MatchedTopics);
            Assert.Equal(243, topic.PersistedRecords);
            Assert.Equal(1, topic.ParseFailures);
            Assert.NotNull(topic.LastError);
            Assert.Equal(121 / 60d, topic.MessagesPerSecond);
            Assert.Equal(243 / 60d, topic.RecordsPerSecond);
            Assert.Equal(1210 / 60d, topic.BytesPerSecond);
            var beforeReceive = MqRuntime.Snapshot(DateTimeOffset.UtcNow.AddMinutes(-2)).Single(x => x.InstanceId == id);
            Assert.Equal(0, beforeReceive.Topics[0].MessagesPerSecond);
            Assert.Equal(0, beforeReceive.Topics[0].RecordsPerSecond);
            Assert.Equal(0, beforeReceive.Topics[0].BytesPerSecond);
            var expired = MqRuntime.Snapshot(DateTimeOffset.UtcNow.AddMinutes(2)).Single(x => x.InstanceId == id);
            Assert.Equal("error", expired.State);
            Assert.Equal(0, expired.Topics[0].MessagesPerSecond);
            Assert.Equal(0, expired.Topics[0].RecordsPerSecond);
            Assert.Equal(0, expired.Topics[0].BytesPerSecond);
            Assert.Equal(1210, expired.Topics[0].ReceivedBytes);
            Assert.Equal(243, expired.PersistedRecords);
            MqRuntime.Confirmed(id, "logs-", "prefix", 121);
            Assert.Null(MqRuntime.Snapshot().Single(x => x.InstanceId == id).Topics[0].LastError);
            MqRuntime.Start(id, [("logs-", "prefix")]);
            var restarted = MqRuntime.Snapshot().Single(x => x.InstanceId == id);
            Assert.NotEqual(snapshot.SessionId, restarted.SessionId);
            Assert.Equal(0, restarted.PersistedRecords);
        }
        finally
        {
            MqRuntime.Remove(id);
        }
    }

    [Fact]
    public void UpdatesKeepRuleKeysAndConcurrentPersistenceWaitsIndependent()
    {
        const long id = 8_500_000_000_000_000_001;
        const string rule = "a:b";
        MqRuntime.Start(id, [(rule, "exact"), (rule, "prefix"), ("A:B", "exact")]);
        MqRuntime.Connected(id);
        try
        {
            Parallel.For(0, 128, index =>
            {
                var mode = index % 2 == 0 ? "exact" : "prefix";
                MqRuntime.Received(id, rule, mode, rule, 11);
                MqRuntime.Persisted(id, rule, mode, 2);
                MqRuntime.ConfirmationPending(id, rule, mode, 1);
                MqRuntime.Confirmed(id, rule, mode, 1);
            });

            var first = MqRuntime.BeginPersistence(id, rule, "exact");
            var start = MqRuntime.Snapshot().Single(item => item.InstanceId == id).Topics[0].StageSince;
            var second = MqRuntime.BeginPersistence(id, rule, "exact");
            var current = MqRuntime.Snapshot().Single(item => item.InstanceId == id);
            Assert.Collection(current.Topics, topic => AssertRule(topic, rule, "exact", 64),
                topic => AssertRule(topic, rule, "prefix", 64), topic => AssertRule(topic, "A:B", "exact", 0));
            Assert.Equal((2, start), (current.Topics[0].PendingPersistence, current.Topics[0].StageSince));
            Assert.Equal(0, current.Topics[1].PendingPersistence);

            MqRuntime.EndPersistence(id, rule, "exact", second);
            var remaining = MqRuntime.Snapshot().Single(item => item.InstanceId == id).Topics[0];
            Assert.Equal((1, start), (remaining.PendingPersistence, remaining.StageSince));

            MqRuntime.EndPersistence(id, rule, "exact", first);
            MqRuntime.EndPersistence(id, rule, "exact", first);
            var released = MqRuntime.Snapshot().Single(item => item.InstanceId == id).Topics[0];
            Assert.Equal(0, released.PendingPersistence);
            Assert.Null(released.StageSince);
            Assert.Equal(0, released.PendingConfirmation);
        }
        finally
        {
            MqRuntime.Remove(id);
        }
    }

    private static void AssertRule(MqTopicRuntimeItem topic, string name, string mode, long messages)
    {
        Assert.Equal((name, mode), (topic.Name, topic.MatchMode));
        Assert.Equal((messages, messages * 11, messages * 2, messages),
            (topic.ReceivedMessages, topic.ReceivedBytes, topic.PersistedRecords, topic.ConfirmedMessages));
    }

    [Fact]
    public void PersistenceDiagnosticsAdvanceAfterTheOldestWaitEnds()
    {
        const long id = 8_500_000_000_000_000_002;
        MqRuntime.Start(id, [("logs", "exact")]);
        MqRuntime.Connected(id);
        try
        {
            var first = MqRuntime.BeginPersistence(id, "logs", "exact");
            var firstStart = Assert.IsType<DateTimeOffset>(ReadDiagnostics().StageSince);
            Assert.True(SpinWait.SpinUntil(() => DateTimeOffset.UtcNow > firstStart, TimeSpan.FromSeconds(1)));
            var second = MqRuntime.BeginPersistence(id, "logs", "exact");
            var third = MqRuntime.BeginPersistence(id, "logs", "exact");
            Assert.Equal(("persist", 3, firstStart), ReadDiagnostics());

            MqRuntime.EndPersistence(id, "logs", "exact", third);
            Assert.Equal(("persist", 2, firstStart), ReadDiagnostics());

            MqRuntime.EndPersistence(id, "logs", "exact", first);
            var remaining = ReadDiagnostics();
            Assert.Equal("persist", remaining.Stage);
            Assert.Equal(1, remaining.Pending);
            Assert.True(remaining.StageSince > firstStart);

            MqRuntime.EndPersistence(id, "logs", "exact", second);
            Assert.Equal(("receive", 0, (DateTimeOffset?)null), ReadDiagnostics());
        }
        finally { MqRuntime.Remove(id); }

        (string Stage, int Pending, DateTimeOffset? StageSince) ReadDiagnostics()
        {
            var topic = Assert.Single(MqRuntime.Snapshot().Single(item => item.InstanceId == id).Topics);
            var samples = new List<(MqConsumptionRecord Record, MqConsumptionDiagnostics Diagnostics)>();
            MqRuntime.CaptureConsumption(DateTimeOffset.UtcNow, samples);
            var sample = Assert.Single(samples, item => item.Record.InstanceId == id).Diagnostics;
            var status = (topic.Stage, topic.PendingPersistence, topic.StageSince);
            Assert.Equal(status, (sample.Stage, sample.PendingPersistence, sample.StageSince));
            return status;
        }
    }

    [Fact]
    public void LegacyPersistenceDeltaPreservesStageTimeUntilTrackedWaitsReplaceIt()
    {
        const long id = 8_500_000_000_000_000_003;
        MqRuntime.Start(id, [("logs", "exact")]);
        MqRuntime.Connected(id);
        try
        {
            MqRuntime.Persisting(id, "logs", "exact", 2);
            var legacyStart = Assert.IsType<DateTimeOffset>(CurrentTopic().StageSince);
            MqRuntime.Persisting(id, "logs", "exact", -1);
            Assert.Equal((1, legacyStart), (CurrentTopic().PendingPersistence, CurrentTopic().StageSince));

            Assert.True(SpinWait.SpinUntil(() => DateTimeOffset.UtcNow > legacyStart, TimeSpan.FromSeconds(1)));
            var tracked = MqRuntime.BeginPersistence(id, "logs", "exact");
            var current = CurrentTopic();
            Assert.Equal(1, current.PendingPersistence);
            Assert.True(current.StageSince > legacyStart);

            MqRuntime.Persisting(id, "logs", "exact", 1);
            var mixed = CurrentTopic();
            Assert.Equal((2, current.StageSince), (mixed.PendingPersistence, mixed.StageSince));
            MqRuntime.EndPersistence(id, "logs", "exact", tracked);
            var released = CurrentTopic();
            Assert.Equal(0, released.PendingPersistence);
            Assert.Null(released.StageSince);
        }
        finally { MqRuntime.Remove(id); }

        MqTopicRuntimeItem CurrentTopic() => Assert.Single(MqRuntime.Snapshot().Single(item => item.InstanceId == id).Topics);
    }

    [Fact]
    public void UnknownJsonPreservesOriginalBodyAndReportsFailure()
    {
        const string json = """{"message":"must not disappear"}""";
        var decoder = new MqLogDecoder(new OtlpProtoParserService());
        Assert.True(decoder.TryDecode(Encoding.UTF8.GetBytes(json),
            new MqTopicOptions { Name = "logs", Format = "json" }, "kafka:logs", out var records, out var error));
        Assert.NotNull(error);
        Assert.Equal(json, Assert.Single(records).Body);
        Assert.Contains("_parse_error", records[0].AttributesJson);
    }

    [Fact]
    public async Task PersistenceCountersWaitForReceiptAndNeverConfirmMessages()
    {
        var id = Random.Shared.NextInt64(1_000_000, long.MaxValue);
        var rule = new MqTopicOptions { Name = "logs", Format = "raw" };
        var instance = new MqInstanceOptions { Id = id, Topics = [rule] };
        var buffer = new ReceiptBuffer();
        MqRuntime.Start(id, [("logs", "exact")]);
        MqRuntime.Connected(id);
        try
        {
            var firstReceipt = buffer.Receipt;
            var pending = MqConsumerSupport.PersistAsync(instance, rule, [new LogRecord { Body = "test" }], buffer, CancellationToken.None);
            var before = MqRuntime.Snapshot().Single(x => x.InstanceId == id);
            Assert.Equal("persisting", before.State);
            Assert.Equal(0, before.PersistedRecords);
            Assert.Equal(1, before.Topics[0].PendingPersistence);
            Assert.Equal(0, before.Topics[0].PendingConfirmation);

            buffer.Receipt = new(TaskCreationOptions.RunContinuationsAsynchronously);
            var second = MqConsumerSupport.PersistAsync(instance, rule, [new(), new()], buffer, CancellationToken.None);
            Assert.Equal(2, MqRuntime.Snapshot().Single(x => x.InstanceId == id).Topics[0].PendingPersistence);
            buffer.Receipt.SetResult();
            await second;
            var midway = MqRuntime.Snapshot().Single(x => x.InstanceId == id).Topics[0];
            Assert.Equal(1, midway.PendingPersistence);
            Assert.Equal(before.Topics[0].StageSince, midway.StageSince);
            Assert.Equal(2, midway.PersistedRecords);
            Assert.Equal(1, midway.PendingConfirmation);
            Assert.Equal(0, midway.ConfirmedMessages);

            firstReceipt.SetResult();
            await pending;
            var after = MqRuntime.Snapshot().Single(x => x.InstanceId == id).Topics[0];
            Assert.Equal(3, after.PersistedRecords);
            Assert.Equal(0, after.PendingPersistence);
            Assert.Equal(2, after.PendingConfirmation);
            Assert.Equal(0, after.ConfirmedMessages);

            MqConsumerSupport.Confirmed(instance, rule);
            buffer.Receipt = new(TaskCreationOptions.RunContinuationsAsynchronously);
            var failed = MqConsumerSupport.PersistAsync(instance, rule, [new LogRecord()], buffer, CancellationToken.None);
            buffer.Receipt.SetException(new IOException("disk"));
            await Assert.ThrowsAsync<IOException>(() => failed);
            var afterFailure = MqRuntime.Snapshot().Single(x => x.InstanceId == id).Topics[0];
            Assert.Equal(3, afterFailure.PersistedRecords);
            Assert.Equal(0, afterFailure.PendingPersistence);
            Assert.Equal(1, afterFailure.PendingConfirmation);
            Assert.Equal(1, afterFailure.ConfirmedMessages);

            using var stop = new CancellationTokenSource();
            buffer.Receipt = new(TaskCreationOptions.RunContinuationsAsynchronously);
            var cancelled = MqConsumerSupport.PersistAsync(instance, rule, [new LogRecord()], buffer, stop.Token);
            stop.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cancelled);
            var afterCancellation = MqRuntime.Snapshot().Single(x => x.InstanceId == id).Topics[0];
            Assert.Equal(3, afterCancellation.PersistedRecords);
            Assert.Equal(0, afterCancellation.PendingPersistence);
            Assert.Equal(1, afterCancellation.PendingConfirmation);
            Assert.Equal(1, afterCancellation.ConfirmedMessages);
        }
        finally
        {
            MqRuntime.Remove(id);
            MqRetry.Remove(id);
        }
    }

    [Fact]
    public void DiagnosticsPreserveFailureUntilParsingRecovers()
    {
        var id = Random.Shared.NextInt64(1_000_000, long.MaxValue);
        var rule = new MqTopicOptions { Name = "logs", Format = "json" };
        var instance = new MqInstanceOptions { Id = id, Topics = [rule] };
        MqRuntime.Start(id, [("logs", "exact")]);
        MqRuntime.Connected(id);
        try
        {
            var first = MqConsumerSupport.Decoded(instance, rule, true, "secret payload LineNumber: 0 | BytePositionInLine: 141");
            var second = MqConsumerSupport.Decoded(instance, rule, true, "other secret");
            var failure = Assert.Single(MqRuntime.Snapshot().Single(x => x.InstanceId == id).Topics[0].Failures);
            Assert.Equal(second, failure.Id);
            Assert.NotEqual(first, second);
            Assert.DoesNotContain("secret", failure.Reason);
            Assert.Equal(2, failure.Occurrences);
            MqRuntime.Decoded(id, "logs", "exact", false);
            failure = Assert.Single(MqRuntime.Snapshot().Single(x => x.InstanceId == id).Topics[0].Failures);
            Assert.Equal(second, failure.Id);
            Assert.NotNull(failure.RecoveredAt);
            MqRuntime.ConfirmationPending(id, "logs", "exact", 2);
            MqRuntime.ConfirmationFailed(id, "logs", "exact");
            MqRuntime.Confirmed(id, "logs", "exact", 1);
            var topic = MqRuntime.Snapshot().Single(x => x.InstanceId == id).Topics[0];
            Assert.Equal("confirm", topic.Stage);
            Assert.Equal(1, topic.PendingConfirmation);
            Assert.Contains(topic.Failures, x => x.Stage == "confirm");
        }
        finally
        {
            MqRuntime.Remove(id);
        }
    }

    private sealed class ReceiptBuffer : IIngestBuffer
    {
        public TaskCompletionSource Receipt { get; set; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task PersistLogsAsync(IReadOnlyList<LogRecord> records, CancellationToken cancellationToken) => Receipt.Task.WaitAsync(cancellationToken);
        public bool TryEnqueueLog(LogRecord record) => false;
        public bool TryEnqueueSpan(SpanRecord record) => false;
        public bool TryEnqueueMetric(MetricPointRecord record) => false;
        public bool TryEnqueueTelemetry(TelemetryRecord record) => false;
        public bool TryEnqueueRumEvent(RumEventRecord record) => false;
        public bool TryEnqueueRumSession(RumSessionRecord record) => false;
        public bool TryEnqueueRumReplay(RumReplayRecord record) => false;
        public IngestBufferStats GetStats() => new();
    }
}
