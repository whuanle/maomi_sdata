using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using SData.Infra.Configuration;
using SData.Ingest.Consumers;
using SData.Ingest.Services;
using SData.Store;
using SData.Store.Models;
using Xunit;

namespace SData.Ingest.Tests;

[Collection("mq-runtime")]
public class MqMessageBlockingTests
{
    [Theory]
    [InlineData("json", "{bad")]
    [InlineData("json", "")]
    [InlineData("json", "[{\"body\":\"valid\"},42]")]
    [InlineData("json", "[]")]
    [InlineData("unsupported", "raw message")]
    [InlineData("regex", "unmatched")]
    public async Task InvalidMessageBlocksWithoutWritingOrConfirming(string format, string text)
    {
        var instance = Instance(format);
        var buffer = new Buffer();
        MqRuntime.Start(instance.Id, [("logs", "exact")]);
        MqRuntime.Connected(instance.Id);
        using var stop = new CancellationTokenSource();
        try
        {
            var processing = MqConsumerSupport.ProcessMessageAsync(instance, instance.Topics[0], Encoding.UTF8.GetBytes(text),
                "test:logs", buffer, new MqLogDecoder(new OtlpProtoParserService()), NullLogger.Instance, stop.Token);
            var item = MqRuntime.Snapshot().Single(x => x.InstanceId == instance.Id);
            var topic = Assert.Single(item.Topics);
            Assert.False(processing.IsCompleted);
            Assert.Equal(1, topic.BlockedMessages);
            Assert.NotNull(topic.BlockedSince);
            Assert.Equal("parse", topic.Stage);
            Assert.Equal(0, topic.PersistedRecords);
            Assert.Equal(0, topic.PendingConfirmation);
            Assert.Equal(0, topic.ConfirmedMessages);
            Assert.Equal(0, buffer.Writes);
            stop.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => processing);
            Assert.Equal(0, buffer.Writes);
            Assert.Equal(0, MqRuntime.Snapshot().Single(x => x.InstanceId == instance.Id).Topics[0].BlockedMessages);
        }
        finally { MqRuntime.Remove(instance.Id); MqRetry.Remove(instance.Id); }
    }

    [Fact]
    public async Task RetriesOriginalPayloadAndReturnsOnlyAfterSuccessfulCommit()
    {
        var instance = Instance("raw");
        var buffer = new Buffer();
        var decoder = new RecoveringDecoder();
        var payload = Encoding.UTF8.GetBytes("original message");
        MqRuntime.Start(instance.Id, [("logs", "exact")]);
        MqRuntime.Connected(instance.Id);
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        try
        {
            var processing = MqConsumerSupport.ProcessMessageAsync(instance, instance.Topics[0], payload,
                "test:logs", buffer, decoder, NullLogger.Instance, stop.Token);
            Assert.Equal(0, buffer.Writes);
            Assert.Equal(1, MqRuntime.Snapshot().Single(x => x.InstanceId == instance.Id).Topics[0].BlockedMessages);
            await processing;
            Assert.Equal(2, decoder.Payloads.Count);
            Assert.All(decoder.Payloads, actual => Assert.Same(payload, actual));
            Assert.Equal(1, buffer.Writes);
            var topic = MqRuntime.Snapshot().Single(x => x.InstanceId == instance.Id).Topics[0];
            Assert.Equal(1, topic.ReceivedMessages);
            Assert.Equal(1, topic.ParseFailures);
            Assert.Equal(1, topic.PersistedRecords);
            Assert.Equal(0, topic.ConfirmedMessages);
            Assert.Equal(1, topic.PendingConfirmation);
            Assert.Equal(0, topic.BlockedMessages);
        }
        finally { MqRuntime.Remove(instance.Id); MqRetry.Remove(instance.Id); }
    }

    [Fact]
    public async Task SuccessfulMessageLeavesAnotherMessagesBlockInPlace()
    {
        var instance = Instance("json");
        var rule = instance.Topics[0];
        var buffer = new Buffer();
        var decoder = new MqLogDecoder(new OtlpProtoParserService());
        MqRuntime.Start(instance.Id, [(rule.Name, rule.MatchMode)]);
        MqRuntime.Connected(instance.Id);
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var blocked = MqConsumerSupport.ProcessMessageAsync(instance, rule, Encoding.UTF8.GetBytes("{bad"),
            "test:logs", buffer, decoder, NullLogger.Instance, stop.Token);
        try
        {
            var before = CurrentTopic();
            Assert.Equal(1, before.BlockedMessages);
            Assert.NotNull(before.BlockedSince);

            await MqConsumerSupport.ProcessMessageAsync(instance, rule, Encoding.UTF8.GetBytes("""{"body":"valid"}"""),
                "test:logs", buffer, decoder, NullLogger.Instance, CancellationToken.None);
            var afterSuccess = CurrentTopic();
            Assert.Equal(1, afterSuccess.BlockedMessages);
            Assert.Equal(before.BlockedSince, afterSuccess.BlockedSince);
            Assert.Equal(1, afterSuccess.PersistedRecords);
            Assert.Equal(1, afterSuccess.PendingConfirmation);

            stop.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => blocked);
            var afterCancellation = CurrentTopic();
            Assert.Equal(0, afterCancellation.BlockedMessages);
            Assert.Null(afterCancellation.BlockedSince);
            Assert.Equal(1, afterCancellation.PendingConfirmation);
            Assert.Equal(1, buffer.Writes);
        }
        finally
        {
            stop.Cancel();
            await blocked.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            MqRuntime.Remove(instance.Id);
            MqRetry.Remove(instance.Id);
        }

        MqTopicRuntimeItem CurrentTopic() => Assert.Single(MqRuntime.Snapshot().Single(x => x.InstanceId == instance.Id).Topics);
    }

    [Fact]
    public async Task PersistenceFailureRetriesSameMessageWithoutEarlyConfirmation()
    {
        var instance = Instance("raw");
        var buffer = new Buffer { FailFirst = true };
        MqRuntime.Start(instance.Id, [("logs", "exact")]);
        MqRuntime.Connected(instance.Id);
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        try
        {
            var processing = MqConsumerSupport.ProcessMessageAsync(instance, instance.Topics[0], Encoding.UTF8.GetBytes("original"),
                "test:logs", buffer, new MqLogDecoder(new OtlpProtoParserService()), NullLogger.Instance, stop.Token);
            var before = MqRuntime.Snapshot().Single(x => x.InstanceId == instance.Id).Topics[0];
            Assert.False(processing.IsCompleted);
            Assert.Equal(0, before.PendingConfirmation);
            Assert.Equal(0, before.PersistedRecords);
            await processing;
            Assert.Equal(2, buffer.Writes);
            var after = MqRuntime.Snapshot().Single(x => x.InstanceId == instance.Id).Topics[0];
            Assert.Equal(1, after.PersistedRecords);
            Assert.Equal(0, after.ConfirmedMessages);
            Assert.Equal(1, after.PendingConfirmation);
        }
        finally { MqRuntime.Remove(instance.Id); MqRetry.Remove(instance.Id); }
    }

    private static MqInstanceOptions Instance(string format) => new()
    {
        Id = Random.Shared.NextInt64(1_000_000, long.MaxValue), RetryInitialSeconds = 1, RetryMaxSeconds = 1,
        Topics = [new() { Name = "logs", Format = format }],
    };

    [Fact]
    public async Task EscapedParseErrorBlocksTheWholeMessage()
    {
        var instance = Instance("json");
        var topic = instance.Topics[0];
        var buffer = new Buffer();
        var plain = new LogRecord { Body = "valid" };
        var invalid = new LogRecord { AttributesJson = """{"\u005fparse_error":"invalid"}""" };
        var records = new List<LogRecord> { plain, invalid };
        MqRuntime.Start(instance.Id, [(topic.Name, "exact")]);
        using var stop = new CancellationTokenSource();
        try
        {
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                MqConsumerSupport.PersistAsync(instance, topic, records, buffer, stop.Token));
            var processing = MqConsumerSupport.ProcessMessageAsync(instance, topic, [1], "test:logs",
                buffer, new FixedDecoder(records), NullLogger.Instance, stop.Token);
            Assert.False(processing.IsCompleted);
            Assert.Equal(0, buffer.Writes);
            Assert.Null(plain.AttributesJson);
            Assert.Equal(1, Assert.Single(MqRuntime.Snapshot().Single(x => x.InstanceId == instance.Id).Topics).BlockedMessages);
            stop.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => processing);
        }
        finally
        {
            stop.Cancel();
            MqRuntime.Remove(instance.Id);
            MqRetry.Remove(instance.Id);
        }
    }

    [Fact]
    public async Task PublishedSourceAttributesOverrideOnlyRootKeys()
    {
        var instance = Instance("json");
        instance.Name = "trusted";
        instance.Topics[0].MatchMode = "prefix";
        var actual = new MqTopicOptions { Name = "logs-service", Format = "json" };
        var records = new List<LogRecord>
        {
            new(),
            new() { AttributesJson = "{}" },
            new() { AttributesJson = "[1,2]" },
            new() { AttributesJson = """{"_mq_instance":"spoof","_mq_rule":"spoof","_mq_topic":"spoof","nested":{"_mq_topic":"keep","_parse_error":"keep"},"count":7}""" },
        };
        var buffer = new Buffer();
        await MqConsumerSupport.ProcessMessageAsync(instance, actual, [1], "test:logs",
            buffer, new FixedDecoder(records), NullLogger.Instance, CancellationToken.None);

        Assert.Equal(1, buffer.Writes);
        Assert.Equal(records[0].AttributesJson, records[1].AttributesJson);
        Assert.Equal(records[0].AttributesJson, records[2].AttributesJson);
        foreach (var record in records)
        {
            using var json = JsonDocument.Parse(record.AttributesJson!);
            Assert.Equal("trusted", json.RootElement.GetProperty("_mq_instance").GetString());
            Assert.Equal("logs", json.RootElement.GetProperty("_mq_rule").GetString());
            Assert.Equal("logs-service", json.RootElement.GetProperty("_mq_topic").GetString());
        }

        using var enriched = JsonDocument.Parse(records[3].AttributesJson!);
        Assert.Equal(7, enriched.RootElement.GetProperty("count").GetInt32());
        var nested = enriched.RootElement.GetProperty("nested");
        Assert.Equal("keep", nested.GetProperty("_mq_topic").GetString());
        Assert.Equal("keep", nested.GetProperty("_parse_error").GetString());
    }

    private sealed class FixedDecoder(List<LogRecord> decoded) : IMqLogDecoder
    {
        public bool TryDecode(byte[] payload, MqTopicOptions topic, string source, out List<LogRecord> records, out string? error)
        {
            records = decoded;
            error = null;
            return true;
        }
    }

    private sealed class RecoveringDecoder : IMqLogDecoder
    {
        public List<byte[]> Payloads { get; } = [];
        public bool TryDecode(byte[] payload, MqTopicOptions topic, string source, out List<LogRecord> records, out string? error)
        {
            Payloads.Add(payload);
            records = [new() { Body = "original message" }];
            error = Payloads.Count == 1 ? "bad format" : null;
            return true;
        }
    }

    private sealed class Buffer : IIngestBuffer
    {
        public int Writes;
        public bool FailFirst;
        public Task PersistLogsAsync(IReadOnlyList<LogRecord> records, CancellationToken token)
        {
            Writes++;
            return FailFirst && Writes == 1 ? Task.FromException(new IOException("disk")) : Task.CompletedTask;
        }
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
