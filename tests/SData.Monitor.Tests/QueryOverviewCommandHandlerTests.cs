using global::Xunit;
using Maomi;
using Mediator;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using SData.Infra.Configuration;
using SData.Monitor.Api;
using SData.Store;
using SData.Settings;
using SData.Ingest;
using System.Text.Json;
using SData.Store.Core;
using SData.Store.Models;

namespace SData.Monitor.Tests;

/// <summary>
/// 总览聚合测试（T314）：通道健康/今日量/存储用量聚合.
/// </summary>
public class QueryOverviewCommandHandlerTests
{
    [Fact]
    public async Task Handle_AggregatesChannelsTodayRowsAndStorage()
    {
        var today = DateTimeOffset.UtcNow;
        var todayTable = TimeTables.Name(TimeTables.LogsPrefix, today);
        var buffer = new StubBuffer();
        var storeInfo = new StubStoreInfo(new Dictionary<string, IReadOnlyList<string>>
        {
            [TimeTables.LogsPrefix] = [todayTable],
            [TimeTables.TracesPrefix] = ["traces_20261114"],
            [TimeTables.MetricsPrefix] = [],
            [TimeTables.IotPrefix] = [],
            [TimeTables.RumEventPrefix] = [],
            [TimeTables.RumSessionPrefix] = [],
            [TimeTables.RumReplayPrefix] = [],
        });
        storeInfo.Counts[todayTable] = 42;
        var options = new SystemOptions
        {
            DuckDb = new DuckDbOptions { Path = "data/overview-test.duckdb" },
        };

        await using var services = CreateServices(storeInfo, buffer, options: options);
        var response = await QueryOverviewAsync(services);

        // 今日量：logs 今日表 42，traces 今日表不存在为 0
        Assert.Equal(42, response.TodayRows["logs"]);
        Assert.Equal(0, response.TodayRows["traces"]);
        Assert.Equal(1, response.TableCounts["logs"]);
        Assert.Equal(0, storeInfo.TableNameCalls);
        Assert.Equal(1, storeInfo.BatchCalls);

        // 通道健康：7 通道，缓冲统计按 kind 小写键聚合，rum 前缀映射无下划线键
        Assert.Equal(7, response.Channels.Count);
        var logChannel = Assert.Single(response.Channels, x => x.Name == "logs");
        Assert.Equal(100, logChannel.Processed);
        Assert.Equal(0, logChannel.Dropped);
        Assert.True(logChannel.Healthy);
        var rumEventChannel = Assert.Single(response.Channels, x => x.Name == "rum_event");
        Assert.Equal(5, rumEventChannel.Dropped);
        Assert.False(rumEventChannel.Healthy);

        // 存储用量：配置路径与内存上限透传；文件不存在时字节为 0
        Assert.Equal(services.GetRequiredService<DuckDbConnectionManager>().EffectiveMemoryLimit, response.Storage.MemoryLimit);
        Assert.Equal("data/overview-test.duckdb", response.Storage.HotDbPath);
        Assert.Equal(0, response.Storage.HotDbBytes);
        Assert.False(response.Storage.ColdEnabled);
    }

    [Fact]
    public async Task Handle_UsesEffectiveSettingsAndReturnsSafeConsumerSnapshots()
    {
        var enabledId = Random.Shared.NextInt64(1_000_000, long.MaxValue);
        var deletedId = enabledId - 1;
        MqRuntime.Persisted(enabledId, 12);
        MqRuntime.SetState(enabledId, "error", "amqp://user:secret@host/token");
        MqRuntime.SetState(deletedId, "stopped");
        var settings = new StubSettings
        {
            S3 = new S3Options { Endpoint = "s3.example", Bucket = "archive", AccessKey = "private-key", SecretKey = "private-secret" },
            Instances =
            [
                new MqInstanceOptions { Id = enabledId, Name = "logs-source", Type = "rabbitmq", Enabled = true, Uri = "amqp://user:secret@host" },
                new MqInstanceOptions { Id = enabledId + 1, Name = "disabled-source", Enabled = false },
                new MqInstanceOptions { Id = enabledId + 2, Name = "pending-source", Enabled = true },
            ],
        };
        var buffer = new StubBuffer();
        buffer.Stats.Buffered["log"] = 2;
        buffer.Stats.Buffered["trace"] = 6;
        buffer.Stats.Buffered["mqconsumption"] = 1;
        buffer.Stats.TotalBuffered = 9;
        await using var services = CreateServices(new StubStoreInfo(new()), buffer, settings);

        var response = await QueryOverviewAsync(services);

        Assert.True(response.Storage.ColdEnabled);
        Assert.Equal(9, response.BufferedRecords);
        Assert.Equal(2, response.Channels.Single(channel => channel.Name == "logs").Buffered);
        Assert.Equal(6, response.Channels.Single(channel => channel.Name == "traces").Buffered);
        Assert.Equal(3, response.MqConsumers.Count);
        Assert.DoesNotContain(response.MqConsumers, x => x.InstanceId == deletedId);
        var consumer = Assert.Single(response.MqConsumers, x => x.InstanceId == enabledId);
        Assert.Equal("logs-source", consumer.Name);
        Assert.Equal("rabbitmq", consumer.Type);
        Assert.Equal("error", consumer.State);
        Assert.Equal(12, consumer.PersistedRecords);
        Assert.NotNull(consumer.LastPersistedAt);
        Assert.NotNull(consumer.LastError);
        Assert.Equal("disabled", response.MqConsumers[1].State);
        Assert.Equal("unknown", response.MqConsumers[2].State);
        var json = JsonSerializer.Serialize(response);
        Assert.DoesNotContain("private-key", json);
        Assert.DoesNotContain("private-secret", json);
        Assert.DoesNotContain("amqp://", json);
        Assert.DoesNotContain("user:secret", json);
    }

    [Fact]
    public async Task Handle_PreservesMqStatePriorityAndTopicTotals()
    {
        const long first = 8_400_000_000_000_001_000;
        var states = new[] { "starting", "retrying", "error", "persisting", "consuming", "idle" };
        var configured = states.Select((state, index) => new MqInstanceOptions { Id = first + index, Name = state, Enabled = true }).ToList();
        var topics = new[] { ("receive", "exact"), ("write", "exact"), ("connect", "exact") };
        var settings = new StubSettings { Instances = configured.AsEnumerable().Reverse().ToList() };
        try
        {
            foreach (var instance in configured)
            {
                MqRuntime.Start(instance.Id, topics);
                MqRuntime.Connected(instance.Id);
                MqRuntime.Persisted(instance.Id, 3);
                MqRuntime.Persisted(instance.Id, "write", "exact", 7);
            }

            MqRuntime.Received(first, "receive", "exact", "receive", 10);
            MqRuntime.BeginPersistence(first, "write", "exact");
            MqRuntime.TopicState(first, "connect", "exact", "connect", "starting");
            MqRuntime.PersistenceFailed(first + 1, "write", "exact");
            MqRuntime.RetryScheduled(first + 1, 2, DateTimeOffset.UtcNow.AddMinutes(10));
            MqRuntime.TopicState(first + 2, "connect", "exact", "connect", "starting");
            MqRuntime.PersistenceFailed(first + 2, "write", "exact");
            MqRuntime.Received(first + 3, "receive", "exact", "receive", 10);
            MqRuntime.BeginPersistence(first + 3, "write", "exact");
            MqRuntime.Received(first + 4, "receive", "exact", "receive", 10);
            var full = MqRuntime.Snapshot().Single(item => item.InstanceId == first + 2);
            await using var services = CreateServices(new StubStoreInfo(new()), settings: settings);

            var response = await QueryOverviewAsync(services);

            Assert.Equal(states.Reverse(), response.MqConsumers.Select(item => item.State));
            Assert.All(response.MqConsumers, item => Assert.Equal(10, item.PersistedRecords));
            var failed = Assert.Single(response.MqConsumers, item => item.InstanceId == first + 2);
            Assert.Equal(full.LastPersistedAt, failed.LastPersistedAt);
            Assert.Equal("消费出现异常，请联系管理员查看服务日志", failed.LastError);
            Assert.Equal(3, full.Topics.Count);
        }
        finally
        {
            foreach (var instance in configured)
            {
                MqRuntime.Remove(instance.Id);
            }
        }
    }

    [Theory]
    [InlineData("", "archive")]
    [InlineData("s3.example", "")]
    [InlineData(" ", "archive")]
    public async Task Handle_IncompleteS3ConfigurationIsNotEnabled(string endpoint, string bucket)
    {
        var settings = new StubSettings { S3 = new S3Options { Endpoint = endpoint, Bucket = bucket } };
        await using var services = CreateServices(new StubStoreInfo(new()), settings: settings);
        var response = await QueryOverviewAsync(services);
        Assert.False(response.Storage.ColdEnabled);
        Assert.Empty(response.MqConsumers);
    }

    [Fact]
    public async Task Overview_ReusesTodayRowsAcrossRequestScopesAndRefreshesOtherFields()
    {
        var today = DateTimeOffset.UtcNow;
        var storeInfo = new StubStoreInfo(new Dictionary<string, IReadOnlyList<string>>
        {
            [TimeTables.LogsPrefix] = [TimeTables.Name(TimeTables.LogsPrefix, today)],
        });
        storeInfo.Counts[TimeTables.Name(TimeTables.LogsPrefix, today)] = 42;
        var buffer = new StubBuffer();
        var settings = new StubSettings();
        var metrics = new StubMetrics();
        await using var services = CreateServices(storeInfo, buffer, settings, metrics: metrics);

        var first = await QueryOverviewAsync(services);
        storeInfo.Counts[TimeTables.Name(TimeTables.LogsPrefix, today)] = 55;
        buffer.Stats.Buffered["log"] = 7;
        buffer.Stats.TotalBuffered = 7;
        settings.S3 = new S3Options { Endpoint = "s3.example", Bucket = "archive" };
        settings.Instances = [new MqInstanceOptions { Id = 28, Name = "new-source", Enabled = false }];
        metrics.Local = new LocalStorageSnapshot { DatabaseBytes = 77 };
        var second = await QueryOverviewAsync(services);

        Assert.Equal(1, storeInfo.CountTablesCalls);
        Assert.Equal(42, first.TodayRows["logs"]);
        Assert.Equal(42, second.TodayRows["logs"]);
        Assert.Equal(7, second.BufferedRecords);
        Assert.False(first.Storage.ColdEnabled);
        Assert.True(second.Storage.ColdEnabled);
        Assert.Empty(first.MqConsumers);
        Assert.Equal("new-source", Assert.Single(second.MqConsumers).Name);
        Assert.Equal(77, second.LocalResources.DatabaseBytes);
    }

    [Fact]
    public async Task Overview_CoalescesConcurrentRefreshes()
    {
        var storeInfo = new StubStoreInfo(new());
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        storeInfo.BeforeCount = token => release.Task.WaitAsync(token);
        await using var services = CreateServices(storeInfo);

        var requests = Enumerable.Range(0, 8).Select(_ => QueryOverviewAsync(services)).ToArray();
        release.SetResult();
        var results = await Task.WhenAll(requests);

        Assert.Equal(1, storeInfo.CountTablesCalls);
        Assert.All(results, result => Assert.Equal(7, result.TodayRows.Count));
    }

    [Fact]
    public async Task Overview_RefreshesAtExpiryAndUtcMidnight()
    {
        var beforeMidnight = new DateTimeOffset(2026, 11, 30, 23, 59, 54, TimeSpan.Zero);
        var clock = new ManualClock(beforeMidnight);
        var storeInfo = new StubStoreInfo(new());
        var firstTable = TimeTables.Name(TimeTables.LogsPrefix, beforeMidnight);
        var nextTable = TimeTables.Name(TimeTables.LogsPrefix, beforeMidnight.AddDays(1));
        storeInfo.Counts[firstTable] = 42;
        storeInfo.Counts[nextTable] = 91;
        await using var services = CreateServices(storeInfo, clock: clock);

        Assert.Equal(42, (await QueryOverviewAsync(services)).TodayRows["logs"]);
        storeInfo.Counts[firstTable] = 55;
        clock.Advance(TimeSpan.FromSeconds(4));
        Assert.Equal(42, (await QueryOverviewAsync(services)).TodayRows["logs"]);
        Assert.Equal(1, storeInfo.CountTablesCalls);

        clock.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal(55, (await QueryOverviewAsync(services)).TodayRows["logs"]);
        Assert.Equal(2, storeInfo.CountTablesCalls);

        clock.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal(91, (await QueryOverviewAsync(services)).TodayRows["logs"]);
        Assert.Equal(3, storeInfo.CountTablesCalls);
    }

    [Fact]
    public async Task Overview_CanceledRefreshLetsAnotherRequestPopulateTheCache()
    {
        var storeInfo = new StubStoreInfo(new());
        var pending = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        storeInfo.BeforeCount = token => storeInfo.CountTablesCalls == 1 ? pending.Task.WaitAsync(token) : Task.CompletedTask;
        await using var services = CreateServices(storeInfo);
        using var cancellation = new CancellationTokenSource();

        var canceledRequest = QueryOverviewAsync(services, cancellation.Token);
        var retry = QueryOverviewAsync(services);
        cancellation.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => canceledRequest);
        Assert.Equal(7, (await retry.WaitAsync(TimeSpan.FromSeconds(5))).TodayRows.Count);
        Assert.Equal(7, (await QueryOverviewAsync(services)).TodayRows.Count);
        Assert.Equal(2, storeInfo.CountTablesCalls);
    }

    private static ServiceProvider CreateServices(StubStoreInfo storeInfo, StubBuffer? buffer = null, StubSettings? settings = null,
        TimeProvider? clock = null, SystemOptions? options = null, StubMetrics? metrics = null)
    {
        var services = new ServiceCollection().AddLogging()
            .AddSingleton(options ?? new SystemOptions()).AddSingleton<IStoreInfo>(storeInfo)
            .AddSingleton<IIngestBuffer>(buffer ?? new StubBuffer())
            .AddSingleton<ISystemSettingsProvider>(settings ?? new StubSettings())
            .AddSingleton<IStorageMetrics>(metrics ?? new StubMetrics())
            .AddSingleton<DuckDbConnectionManager>();
        if (clock is not null)
        {
            services.AddSingleton(clock);
        }

        var context = new DefaultServiceContext(services, new ConfigurationBuilder().Build());
        new ConfigureMediatorModule().ConfigureServices(context);
        new MonitorCoreModule().ConfigureServices(context);
        return services.BuildServiceProvider(validateScopes: true);
    }

    private static async Task<OverviewResponse> QueryOverviewAsync(IServiceProvider services, CancellationToken cancellationToken = default)
    {
        await using var scope = services.CreateAsyncScope();
        var scoped = scope.ServiceProvider;
        var controller = new MonitorController(scoped.GetRequiredService<IMediator>(), scoped.GetRequiredService<IIngestBuffer>(),
            scoped.GetRequiredService<IStorageMetrics>(), scoped.GetRequiredService<DuckDbConnectionManager>());
        return await controller.Overview(cancellationToken);
    }

    private sealed class ManualClock(DateTimeOffset now) : TimeProvider
    {
        private DateTimeOffset _now = now;
        private long _ticks;

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override DateTimeOffset GetUtcNow() => _now;
        public override long GetTimestamp() => _ticks;

        public void Advance(TimeSpan elapsed)
        {
            _now += elapsed;
            _ticks += elapsed.Ticks;
        }
    }

    private sealed class StubSettings : ISystemSettingsProvider
    {
        public S3Options S3 { get; set; } = new();
        public List<MqInstanceOptions> Instances { get; set; } = new();
        public RuntimeSettings GetRuntime() => new();
        public S3Options GetS3() => S3;
        public List<MqInstanceOptions> GetMqInstances() => Instances;
        public RetentionPlanOptions GetRetention() => new();
        public CompressionOptions GetCompression() => new();
        public OtlpOptions GetOtlp() => new();
        public Task SaveAsync(string key, string json, CancellationToken cancellationToken) => throw new NotSupportedException();
    }

    private sealed class StubMetrics : IStorageMetrics
    {
        public LocalStorageSnapshot Local { get; set; } = new();
        public S3StorageSnapshot S3 { get; } = new();
    }

    private sealed class StubBuffer : IIngestBuffer
    {
        public IngestBufferStats Stats { get; set; } = new();

        public bool TryEnqueueLog(LogRecord record) => true;

        public bool TryEnqueueSpan(SpanRecord record) => true;

        public bool TryEnqueueMetric(MetricPointRecord record) => true;

        public bool TryEnqueueTelemetry(TelemetryRecord record) => true;

        public bool TryEnqueueRumEvent(RumEventRecord record) => true;

        public bool TryEnqueueRumSession(RumSessionRecord record) => true;

        public bool TryEnqueueRumReplay(RumReplayRecord record) => true;

        public IngestBufferStats GetStats()
        {
            Stats.Processed["log"] = 100;
            Stats.Dropped["rumevent"] = 5;
            return Stats;
        }
    }

    private sealed class StubStoreInfo(Dictionary<string, IReadOnlyList<string>> tables) : IStoreInfo
    {
        private int _countTablesCalls;

        public Dictionary<string, long> Counts { get; } = new();
        public int CountTablesCalls => Volatile.Read(ref _countTablesCalls);
        public int TableNameCalls { get; private set; }
        public int BatchCalls { get; private set; }
        public Func<CancellationToken, Task>? BeforeCount { get; set; }

        public Task<long> CountTableAsync(string tableName, CancellationToken cancellationToken = default)
        {
            return Task.FromResult(Counts.GetValueOrDefault(tableName));
        }

        public async Task<IReadOnlyDictionary<string, long>> CountTablesAsync(IReadOnlyList<(string Name, string TableName)> tables, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _countTablesCalls);
            if (BeforeCount is { } beforeCount)
            {
                await beforeCount(cancellationToken);
            }

            var result = new Dictionary<string, long>(StringComparer.Ordinal);
            foreach (var (name, table) in tables)
            {
                result[name] = Counts.GetValueOrDefault(table);
            }
            return result;
        }

        public IReadOnlyList<string> GetTableNames(string prefix)
        {
            TableNameCalls++;
            return tables.GetValueOrDefault(prefix, []);
        }

        public IReadOnlyList<int> CountTablesByPrefix(IReadOnlyList<string> prefixes)
        {
            BatchCalls++;
            return prefixes.Select(prefix => tables.GetValueOrDefault(prefix, []).Count).ToArray();
        }
    }
}
