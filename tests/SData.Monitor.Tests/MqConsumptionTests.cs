using FluentValidation;
using SData.Infra.Configuration;
using SData.Ingest;
using SData.Monitor.Handlers;
using SData.Settings;
using SData.Store.Models;
using Xunit;

namespace SData.Monitor.Tests;

public class MqConsumptionTests
{
    [Fact]
    public async Task QueryFiltersDeletedInstancesAndNeverRestoresHistoricalState()
    {
        var id = Random.Shared.NextInt64(1_000_000, long.MaxValue - 1);
        MqRuntime.Start(id, [("logs", "exact")]);
        MqRuntime.Connected(id);
        try
        {
            var handler = new QueryMqConsumptionCommandHandler(new Settings(id), new History(id));
            var now = DateTimeOffset.UtcNow;
            var response = await handler.Handle(new QueryMqConsumptionCommand { From = now.AddHours(-1), To = now }, CancellationToken.None);
            Assert.Equal(2, response.Instances.Count);
            Assert.Equal("idle", response.Instances[0].State);
            Assert.Equal("disabled", response.Instances[1].State);
            Assert.Single(response.History);
            Assert.Equal("old-session", response.History[0].SessionId);
            Assert.NotEqual("old-session", response.Instances[0].SessionId);
        }
        finally
        {
            MqRuntime.Remove(id);
        }
    }

    [Fact]
    public async Task ScopedConsumptionUsesOnlyConfiguredRuntimeAndHistory()
    {
        const long id = 8_500_000_000_000_001_000;
        var disabledId = id + 1;
        var removedId = id + 100;
        MqRuntime.Start(id, [("logs", "exact")]);
        MqRuntime.Start(disabledId, [("disabled-runtime", "exact")]);
        MqRuntime.Start(removedId, [("removed-runtime", "exact")]);
        MqRuntime.Connected(id);
        MqRuntime.Connected(disabledId);
        MqRuntime.Persisted(id, "logs", "exact", 7);
        try
        {
            var handler = new QueryMqConsumptionCommandHandler(new Settings(id), new History(id));
            var now = DateTimeOffset.UtcNow;
            var live = await handler.Handle(new QueryMqConsumptionCommand { InstanceId = id, From = now.AddHours(-1), To = now }, CancellationToken.None);
            var active = Assert.Single(live.Instances);
            Assert.Equal(id, active.InstanceId);
            Assert.Equal(7, active.PersistedRecords);
            Assert.Equal("logs", Assert.Single(active.Topics).Name);
            Assert.Equal("old-session", Assert.Single(live.History).SessionId);
            Assert.NotEqual("old-session", active.SessionId);

            var disabled = await handler.Handle(new QueryMqConsumptionCommand { InstanceId = disabledId }, CancellationToken.None);
            Assert.Equal("disabled", Assert.Single(disabled.Instances).State);
            Assert.Equal("idle", Assert.Single(MqRuntime.Snapshot(), item => item.InstanceId == disabledId).State);

            var removed = await handler.Handle(new QueryMqConsumptionCommand { InstanceId = removedId, From = now.AddHours(-1), To = now }, CancellationToken.None);
            Assert.Empty(removed.Instances);
            Assert.Empty(removed.History);
        }
        finally
        {
            MqRuntime.Remove(id);
            MqRuntime.Remove(disabledId);
            MqRuntime.Remove(removedId);
        }
    }

    [Fact]
    public async Task SnapshotsAndConsumptionQueriesSurviveConcurrentInstanceChanges()
    {
        const long stableId = 8_500_000_000_000_000_001;
        const int changingInstances = 64;
        using var stop = new CancellationTokenSource();
        using var started = new Barrier(3);
        MqRuntime.Start(stableId, [("logs", "exact")]);
        MqRuntime.Connected(stableId);
        var expectedSession = Assert.Single(MqRuntime.Snapshot(), item => item.InstanceId == stableId).SessionId;
        var writerA = StartWriter(stableId + 1000);
        var writerB = StartWriter(stableId + 2000);
        try
        {
            var handler = new QueryMqConsumptionCommandHandler(new Settings(stableId), new History(stableId));
            var query = new QueryMqConsumptionCommand();
            started.SignalAndWait();
            for (var index = 0; index < 1_024; index++)
            {
                var snapshot = MqRuntime.Snapshot();
                Assert.Equal(expectedSession, Assert.Single(snapshot, item => item.InstanceId == stableId).SessionId);
                for (var position = 1; position < snapshot.Count; position++)
                {
                    Assert.True(snapshot[position - 1].InstanceId < snapshot[position].InstanceId);
                }

                var response = await handler.Handle(query, CancellationToken.None);
                Assert.Equal(2, response.Instances.Count);
                Assert.Equal(expectedSession, response.Instances[0].SessionId);
                Assert.Equal("idle", response.Instances[0].State);
                Assert.Equal("logs", Assert.Single(response.Instances[0].Topics).Name);
                Assert.Equal("disabled", response.Instances[1].State);
            }
        }
        finally
        {
            await stop.CancelAsync();
            await Task.WhenAll(writerA, writerB);
            MqRuntime.Remove(stableId);
        }

        Task StartWriter(long firstId) => Task.Factory.StartNew(() =>
        {
            started.SignalAndWait();
            while (!stop.IsCancellationRequested)
            {
                for (var index = 0; index < changingInstances; index++)
                {
                    MqRuntime.Start(firstId + index, [("changing", "exact")]);
                }

                for (var index = 0; index < changingInstances; index++)
                {
                    MqRuntime.Remove(firstId + index);
                }
            }
        }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
    }

    [Fact]
    public void HistoryRequiresPairedBoundedRange()
    {
        var validator = new InlineValidator<QueryMqConsumptionCommand>();
        QueryMqConsumptionCommand.Validate(validator);
        var now = DateTimeOffset.UtcNow;
        Assert.True(validator.Validate(new QueryMqConsumptionCommand()).IsValid);
        Assert.False(validator.Validate(new QueryMqConsumptionCommand { From = now }).IsValid);
        Assert.False(validator.Validate(new QueryMqConsumptionCommand { From = now.AddDays(-8), To = now }).IsValid);
        Assert.False(validator.Validate(new QueryMqConsumptionCommand { From = now, To = now }).IsValid);
    }

    private sealed class History(long id) : IMqConsumptionStore
    {
        public Task<IReadOnlyList<MqConsumptionRecord>> QueryAsync(DateTimeOffset from, DateTimeOffset to, long? instanceId, CancellationToken cancellationToken)
            => Task.FromResult<IReadOnlyList<MqConsumptionRecord>>([
                new() { InstanceId = id, SessionId = "old-session", State = "consuming" },
                new() { InstanceId = id + 100, SessionId = "deleted" },
            ]);
    }

    private sealed class Settings(long id) : ISystemSettingsProvider
    {
        public List<MqInstanceOptions> GetMqInstances() => [
            new() { Id = id, Enabled = true, Topics = [new() { Name = "logs" }] },
            new() { Id = id + 1, Enabled = false },
        ];
        public RuntimeSettings GetRuntime() => new();
        public S3Options GetS3() => new();
        public RetentionPlanOptions GetRetention() => new();
        public CompressionOptions GetCompression() => new();
        public OtlpOptions GetOtlp() => new();
        public Task SaveAsync(string key, string json, CancellationToken cancellationToken) => throw new NotSupportedException();
    }
}
