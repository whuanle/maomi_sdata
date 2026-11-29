using SData.Ingest.Consumers;
using SData.Store;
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

        public IngestBufferStats GetStats() => new();

        public bool TryEnqueueLog(LogRecord record) => throw new NotSupportedException();

        public bool TryEnqueueSpan(SpanRecord record) => throw new NotSupportedException();

        public bool TryEnqueueMetric(MetricPointRecord record) => throw new NotSupportedException();

        public bool TryEnqueueTelemetry(TelemetryRecord record) => throw new NotSupportedException();

        public bool TryEnqueueRumEvent(RumEventRecord record) => throw new NotSupportedException();

        public bool TryEnqueueRumSession(RumSessionRecord record) => throw new NotSupportedException();

        public bool TryEnqueueRumReplay(RumReplayRecord record) => throw new NotSupportedException();
    }
}
