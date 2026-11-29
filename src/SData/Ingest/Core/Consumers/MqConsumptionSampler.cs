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
    private readonly List<(MqConsumptionRecord Record, MqConsumptionDiagnostics Diagnostics)> _samples = new();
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
        MqRuntime.CaptureConsumption(DateTimeOffset.UtcNow, _samples);
        var writerFailure = buffer.GetStats().WriterFailure;
        if (writerFailure is { RecoveredAt: null } && _reportedWriterFailure != writerFailure.At)
        {
            long? reportedInstance = null;
            foreach (var (sample, diagnostics) in _samples)
            {
                if (diagnostics.PendingPersistence > 0 && sample.InstanceId != reportedInstance)
                {
                    MqFailureEvents.Publish(new(sample.InstanceId, "", "persist", writerFailure.Code, writerFailure.Reason, writerFailure.At));
                    reportedInstance = sample.InstanceId;
                }
            }

            _reportedWriterFailure = writerFailure.At;
        }

        var hasPending = _pending.Count > 0;
        var round = unchecked(++_round);
        foreach (var (sample, diagnostics) in _samples)
        {
            var key = (sample.InstanceId, sample.Rule, sample.MatchMode);
            var previous = hasPending ? _pending.GetValueOrDefault(key).Sample : null;
            if (previous is not null && previous.SessionId == sample.SessionId)
            {
                sample.SamplingGaps = previous.SamplingGaps + 1;
            }

            sample.DiagnosticsJson = JsonSerializer.Serialize(diagnostics, MqConsumptionJsonContext.Default.MqConsumptionDiagnostics);
            if (hasPending || !buffer.TryEnqueueMqConsumption(sample))
            {
                _pending[key] = (sample, round);
            }
        }

        _samples.Clear();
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
