using System.Text.Json;
using Microsoft.Extensions.Hosting;
using SData.Store;
using SData.Store.Models;

namespace SData.Ingest.Consumers;

/// <summary>消费统计采样不等待落库，不影响 broker 确认；满缓冲时合并累计快照.</summary>
public class MqConsumptionSampler(IIngestBuffer buffer) : BackgroundService
{
    private readonly Dictionary<(long Id, string Rule, string Mode), (MqConsumptionRecord Sample, long Round)> _pending = new();
    private readonly List<(long Id, string Rule, string Mode)> _completed = new();
    private DateTimeOffset? _reportedWriterFailure;
    private long _round;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        _pending.Clear();
        _reportedWriterFailure = null;
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(10));
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            SampleOnce();
        }
    }

    internal void SampleOnce()
    {
        var now = DateTimeOffset.UtcNow;
        var snapshot = MqRuntime.Snapshot(now);
        var writerFailure = buffer.GetStats().WriterFailure;
        if (writerFailure is { RecoveredAt: null } && _reportedWriterFailure != writerFailure.At)
        {
            foreach (var instance in snapshot.Where(instance => instance.Topics.Any(topic => topic.PendingPersistence > 0)))
            {
                MqFailureEvents.Publish(new(instance.InstanceId, "", "persist", writerFailure.Code, writerFailure.Reason, writerFailure.At));
            }

            _reportedWriterFailure = writerFailure.At;
        }

        var hasPending = _pending.Count > 0;
        var round = unchecked(++_round);
        foreach (var instance in snapshot)
        {
            foreach (var topic in instance.Topics)
            {
                var key = (instance.InstanceId, topic.Name, topic.MatchMode);
                var previous = hasPending ? _pending.GetValueOrDefault(key).Sample : null;
                var sample = new MqConsumptionRecord
                {
                    Timestamp = now, InstanceId = instance.InstanceId,
                    SessionId = instance.SessionId, Rule = topic.Name, MatchMode = topic.MatchMode,
                    State = topic.State, ReceivedMessages = topic.ReceivedMessages,
                    ReceivedBytes = topic.ReceivedBytes, PersistedRecords = topic.PersistedRecords,
                    ParseFailures = topic.ParseFailures, SkippedMessages = 0,
                    ConfirmedMessages = topic.ConfirmedMessages, ConfirmationFailures = topic.ConfirmationFailures,
                    SamplingGaps = previous is not null && previous.SessionId == instance.SessionId ? previous.SamplingGaps + 1 : 0,
                    DiagnosticsJson = JsonSerializer.Serialize(new
                    {
                        topic.Stage, topic.StageSince, topic.PendingPersistence, topic.PendingConfirmation,
                        topic.LastProgressAt, topic.Failures, topic.BlockedMessages, topic.BlockedSince,
                    }),
                };
                if (hasPending || !buffer.TryEnqueueMqConsumption(sample))
                {
                    _pending[key] = (sample, round);
                }
            }
        }

        if (hasPending)
        {
            // Entries not refreshed this round belong to rules that are no longer active.
            foreach (var (key, entry) in _pending)
            {
                if (entry.Round != round || buffer.TryEnqueueMqConsumption(entry.Sample))
                {
                    _completed.Add(key);
                }
            }

            foreach (var key in _completed)
            {
                _pending.Remove(key);
            }

            _completed.Clear();
        }
    }
}
