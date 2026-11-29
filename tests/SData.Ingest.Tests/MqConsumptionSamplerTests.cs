using System.Text.Json;
using SData.Ingest.Consumers;
using SData.Store;
using SData.Store.Core;
using SData.Store.Models;
using Xunit;

namespace SData.Ingest.Tests;

[Collection("mq-runtime")]
public class MqConsumptionSamplerTests
{
    [Theory]
    [InlineData(false, 2)]
    [InlineData(true, 0)]
    public void SamplingGapsBelongToTheCurrentSession(bool restart, int expectedGaps)
    {
        const long id = 8_300_000_000_000_000_001;
        var buffer = new SampleBuffer(id);
        using var sampler = new MqConsumptionSampler(buffer);
        try
        {
            MqRuntime.Start(id, [("logs", "exact")]);
            MqRuntime.Persisted(id, "logs", "exact", 5);
            var previousSession = Assert.Single(MqRuntime.Snapshot(), item => item.InstanceId == id).SessionId;
            sampler.SampleOnce();
            sampler.SampleOnce();
            Assert.Empty(buffer.Accepted);

            if (restart)
            {
                MqRuntime.Start(id, [("logs", "exact")]);
                MqRuntime.Persisted(id, "logs", "exact", 1);
            }

            buffer.Slots = 1;
            sampler.SampleOnce();
            var accepted = Assert.Single(buffer.Accepted);
            Assert.Equal(expectedGaps, accepted.SamplingGaps);
            Assert.Equal(restart ? 1 : 5, accepted.PersistedRecords);
            Assert.Equal(!restart, accepted.SessionId == previousSession);
        }
        finally
        {
            MqRuntime.Remove(id);
        }
    }

    [Fact]
    public void RetriesPendingBeforeNewSamplesAndDropsRemovedRules()
    {
        const long pendingId = 8_300_000_000_000_000_100;
        const long newId = pendingId - 1;
        var buffer = new SampleBuffer(pendingId, newId);
        using var sampler = new MqConsumptionSampler(buffer);
        try
        {
            MqRuntime.Start(pendingId, [("logs", "exact")]);
            sampler.SampleOnce();
            MqRuntime.Start(newId, [("logs", "exact")]);
            buffer.Slots = 1;
            sampler.SampleOnce();
            var first = Assert.Single(buffer.Accepted);
            Assert.Equal(pendingId, first.InstanceId);
            Assert.Equal(1, first.SamplingGaps);

            MqRuntime.Remove(newId);
            buffer.Slots = 2;
            sampler.SampleOnce();
            Assert.Equal(2, buffer.Accepted.Count);
            Assert.Equal(pendingId, buffer.Accepted[1].InstanceId);
            Assert.Equal(0, buffer.Accepted[1].SamplingGaps);
        }
        finally
        {
            MqRuntime.Remove(pendingId);
            MqRuntime.Remove(newId);
        }
    }

    [Fact]
    public void PreservesDiagnosticAndCounterSnapshotWhenRuntimeChangesBeforeEnqueue()
    {
        const long id = 8_300_000_000_000_000_200;
        const long idleId = id - 1;
        var incidents = new IngestWriterFailure("writer_failed", "写入失败", DateTimeOffset.UtcNow, null);
        var buffer = new SampleBuffer(id, idleId) { Slots = 6 };
        using var sampler = new MqConsumptionSampler(buffer);
        try
        {
            MqRuntime.Start(id, [("logs", "exact"), ("logs", "prefix")]);
            MqRuntime.Start(idleId, [("logs", "exact")]);
            MqRuntime.Connected(id);
            MqRuntime.Connected(idleId);
            MqRuntime.Received(id, "logs", "exact", "logs", 128);
            MqRuntime.Persisted(id, "logs", "exact", 5);
            MqRuntime.Confirmed(id, "logs", "exact", 1);
            MqRuntime.Decoded(id, "logs", "exact", failed: true);
            MqRuntime.ParseFailed(id, "logs", "exact", "bad_format", "格式错误", "logs");
            MqRuntime.ConfirmationPending(id, "logs", "exact", 2);
            MqRuntime.ConfirmationFailed(id, "logs", "exact");
            MqRuntime.Blocked(id, "logs", "exact", Guid.NewGuid());
            var exactToken = MqRuntime.BeginPersistence(id, "logs", "exact");
            var prefixToken = MqRuntime.BeginPersistence(id, "logs", "prefix");
            var expected = MqRuntime.Snapshot().Where(instance => instance.InstanceId is id or idleId).ToArray();
            buffer.ReadStats = () =>
            {
                MqRuntime.Decoded(id, "logs", "exact", failed: false);
                MqRuntime.EndPersistence(id, "logs", "exact", exactToken);
                MqRuntime.EndPersistence(id, "logs", "prefix", prefixToken);
                return new IngestBufferStats { WriterFailure = incidents };
            };

            sampler.SampleOnce();

            Assert.Collection(buffer.Accepted,
                sample => AssertSample(expected[0], expected[0].Topics[0], sample),
                sample => AssertSample(expected[1], expected[1].Topics[0], sample),
                sample => AssertSample(expected[1], expected[1].Topics[1], sample));
            sampler.SampleOnce();
            var incident = Assert.Single(MqFailureEvents.Drain(2048), item => item.InstanceId is id or idleId);
            Assert.Equal((id, "", "persist", incidents.Code, 1L),
                (incident.InstanceId, incident.Topic, incident.Stage, incident.Code, incident.Count));
        }
        finally
        {
            MqRuntime.Remove(id);
            MqRuntime.Remove(idleId);
        }
    }

    [Fact]
    public void WriterIncidentNotifiesEachInstanceWhenItBeginsWaiting()
    {
        const long first = 8_300_000_000_000_000_300;
        const long later = first + 1;
        var buffer = new IngestBuffer(new TuningState());
        using var sampler = new MqConsumptionSampler(buffer);
        MqRuntime.Start(first, [("logs", "exact"), ("logs", "prefix")]);
        MqRuntime.Start(later, [("logs", "exact")]);
        try
        {
            buffer.WriterFailed(new IOException("private details"));
            sampler.SampleOnce();
            Assert.Empty(DrainIncidents());

            MqRuntime.BeginPersistence(first, "logs", "exact");
            MqRuntime.BeginPersistence(first, "logs", "prefix");
            sampler.SampleOnce();
            var firstEvent = Assert.Single(DrainIncidents());
            Assert.Equal((first, "storage_io", 1L), (firstEvent.InstanceId, firstEvent.Code, firstEvent.Count));
            Assert.DoesNotContain("private", firstEvent.Reason);

            MqRuntime.BeginPersistence(later, "logs", "exact");
            sampler.SampleOnce();
            Assert.Equal(later, Assert.Single(DrainIncidents()).InstanceId);

            buffer.WriterFailed(new IOException("retry"));
            sampler.SampleOnce();
            Assert.Empty(DrainIncidents());

            buffer.WriterFailed(new InvalidOperationException("different classification"));
            sampler.SampleOnce();
            Assert.Equal(new[] { first, later }, DrainIncidents().Select(item => item.InstanceId).Order().ToArray());

            buffer.WriterRecovered();
            // The next incident can begin before the sampler sees recovery.
            buffer.WriterFailed(new InvalidOperationException("recurrence"));
            sampler.SampleOnce();
            Assert.Equal(new[] { first, later }, DrainIncidents().Select(item => item.InstanceId).Order().ToArray());

            buffer.WriterRecovered();
            sampler.SampleOnce();
            Assert.Empty(DrainIncidents());
        }
        finally
        {
            MqRuntime.Remove(first);
            MqRuntime.Remove(later);
            DrainIncidents();
        }

        static MqFailureEvent[] DrainIncidents()
            => MqFailureEvents.Drain(2048).Where(item => item.InstanceId is first or later).ToArray();
    }

    [Fact]
    public void WriterIncidentRetriesPublicationAfterTheEventQueueFreesCapacity()
    {
        const long id = 8_300_000_000_000_000_400;
        MqFailureEvents.Drain(2048);
        for (var index = 0; index < 2048; index++)
        {
            MqFailureEvents.Publish(new(index, "occupied", "parse", "busy", "fixture", DateTimeOffset.UtcNow));
        }

        var buffer = new IngestBuffer(new TuningState());
        using var sampler = new MqConsumptionSampler(buffer);
        MqRuntime.Start(id, [("logs", "exact")]);
        try
        {
            MqRuntime.BeginPersistence(id, "logs", "exact");
            buffer.WriterFailed(new IOException("writer failure"));
            sampler.SampleOnce();
            Assert.DoesNotContain(MqFailureEvents.Drain(2048), item => item.InstanceId == id);

            sampler.SampleOnce();
            sampler.SampleOnce();
            Assert.Equal(1, Assert.Single(MqFailureEvents.Drain(2048), item => item.InstanceId == id).Count);
        }
        finally
        {
            MqRuntime.Remove(id);
            MqFailureEvents.Drain(2048);
        }
    }

    private static void AssertSample(MqRuntimeItem instance, MqTopicRuntimeItem topic, MqConsumptionRecord sample)
    {
        Assert.Equal((instance.InstanceId, instance.SessionId, topic.Name, topic.MatchMode, topic.State),
            (sample.InstanceId, sample.SessionId, sample.Rule, sample.MatchMode, sample.State));
        Assert.Equal((topic.ReceivedMessages, topic.ReceivedBytes, topic.PersistedRecords, topic.ParseFailures,
                topic.ConfirmedMessages, topic.ConfirmationFailures, 0L, 0L),
            (sample.ReceivedMessages, sample.ReceivedBytes, sample.PersistedRecords, sample.ParseFailures,
                sample.ConfirmedMessages, sample.ConfirmationFailures, sample.SkippedMessages, sample.SamplingGaps));
        Assert.Equal(JsonSerializer.Serialize(new
        {
            topic.Stage, topic.StageSince, topic.PendingPersistence, topic.PendingConfirmation,
            topic.LastProgressAt, topic.Failures, topic.BlockedMessages, topic.BlockedSince,
        }), sample.DiagnosticsJson);
    }

    private sealed class SampleBuffer(params long[] trackedIds) : IIngestBuffer
    {
        public int Slots { get; set; }

        public List<MqConsumptionRecord> Accepted { get; } = [];

        public bool TryEnqueueMqConsumption(MqConsumptionRecord record)
        {
            if (!trackedIds.Contains(record.InstanceId))
            {
                return true;
            }

            if (Slots == 0)
            {
                return false;
            }

            Slots--;
            Accepted.Add(record);
            return true;
        }

        public Func<IngestBufferStats> ReadStats { get; set; } = static () => new();

        public IngestBufferStats GetStats() => ReadStats();

        public bool TryEnqueueLog(LogRecord record) => throw new NotSupportedException();

        public bool TryEnqueueSpan(SpanRecord record) => throw new NotSupportedException();

        public bool TryEnqueueMetric(MetricPointRecord record) => throw new NotSupportedException();

        public bool TryEnqueueTelemetry(TelemetryRecord record) => throw new NotSupportedException();

        public bool TryEnqueueRumEvent(RumEventRecord record) => throw new NotSupportedException();

        public bool TryEnqueueRumSession(RumSessionRecord record) => throw new NotSupportedException();

        public bool TryEnqueueRumReplay(RumReplayRecord record) => throw new NotSupportedException();
    }
}
