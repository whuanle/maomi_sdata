using System.Buffers;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Threading.Channels;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using SData.Infra.Configuration;
using SData.Settings;
using SData.Store;

namespace SData.Ingest.Consumers;

/// <summary>
/// MQ 消费管理器（多实例热更新）：启动及每轮 tick 读取实例列表，按实例指纹（配置 JSON）差异化启停消费者.
/// 新增/修改/删除/停用实例 → 对应消费者自动停止重建，无需重启 SData；Enabled=false 或缺连接串/topic 的实例不建任何连接.
/// </summary>
public class MqConsumerManagerService : BackgroundService, IMqConsumerControl
{
    /// <summary>配置检测周期（秒）.</summary>
    private const int PollIntervalSeconds = 10;

    /// <summary>停机等待消费者退出的最长时限.</summary>
    private static readonly TimeSpan ShutdownGrace = TimeSpan.FromSeconds(5);

    private const int MaxRetainedFingerprintBufferCapacity = 64 * 1024;

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    private readonly ISystemSettingsProvider _settingsProvider;
    private readonly IIngestBuffer _buffer;
    private readonly IMqLogDecoder _decoder;
    private readonly ILogger<MqConsumerManagerService> _logger;
    private readonly Dictionary<long, ConsumerHandle> _running = new();
    private readonly Dictionary<long, (MqInstanceOptions Instance, byte[] Fingerprint)> _fileDesired = new();
    private readonly HashSet<long> _retainedRuntimeIds = new();
    private readonly System.Collections.Concurrent.ConcurrentDictionary<long, byte> _retryRequests = new();
    private readonly SemaphoreSlim _wake = new(0, 1);
    private readonly SemaphoreSlim _reconcileGate = new(1, 1);
    private ArrayBufferWriter<byte> _fingerprintBuffer = new();
    private int _pendingRetryCount;
    private int _wakePending;
    private CancellationToken _stoppingToken;
    private volatile SavedConfiguration? _savedConfiguration;

    public bool RequestRetry(long instanceId)
    {
        if (!IsRetryTargetRunnable(instanceId)) return false;
        if (!_retryRequests.ContainsKey(instanceId))
        {
            // Reserve before publishing so a zero count rules out any live key.
            Interlocked.Increment(ref _pendingRetryCount);
            if (!_retryRequests.TryAdd(instanceId, 0))
            {
                Interlocked.Decrement(ref _pendingRetryCount);
            }
        }

        SignalReconcile();
        return true;
    }

    private void RemoveRetryRequest(long instanceId)
    {
        if (_retryRequests.TryRemove(instanceId, out _))
        {
            Interlocked.Decrement(ref _pendingRetryCount);
        }
    }

    private bool IsRetryTargetRunnable(long instanceId)
    {
        var saved = _savedConfiguration;
        if (saved is null)
        {
            return ContainsRunnableInstance(_settingsProvider.GetMqInstances(), instanceId);
        }

        var (configured, _) = _settingsProvider.ReadMqInstances(saved.Revision);
        return configured is null
            ? saved.Desired.ContainsKey(instanceId)
            : ContainsRunnableInstance(configured, instanceId);
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static bool ContainsRunnableInstance(List<MqInstanceOptions> configured, long instanceId)
    {
        foreach (var instance in configured)
        {
            if (instance.Id == instanceId && IsRunnable(instance))
            {
                return true;
            }
        }

        return false;
    }

    private void SignalReconcile()
    {
        if (!_stoppingToken.IsCancellationRequested && Interlocked.CompareExchange(ref _wakePending, 1, 0) == 0)
        {
            _wake.Release();
        }
    }

    /// <summary>
    /// 各类型实例的消费入口委托表（构造时注册，进程内后台消费任务，无任何外部命令执行）.
    /// </summary>
    private readonly Dictionary<string, Func<MqInstanceOptions, CancellationToken, Task>> _consumerEntries;

    /// <summary>
    /// Initializes a new instance of the <see cref="MqConsumerManagerService"/> class.
    /// </summary>
    /// <param name="settingsProvider">运行时系统设置（实例列表）.</param>
    /// <param name="buffer">接入缓冲.</param>
    /// <param name="decoder">消息解码.</param>
    /// <param name="logger">日志.</param>
    public MqConsumerManagerService(ISystemSettingsProvider settingsProvider, IIngestBuffer buffer, IMqLogDecoder decoder, ILogger<MqConsumerManagerService> logger)
    {
        _settingsProvider = settingsProvider;
        _buffer = buffer;
        _decoder = decoder;
        _logger = logger;
        _consumerEntries = new Dictionary<string, Func<MqInstanceOptions, CancellationToken, Task>>(StringComparer.Ordinal)
        {
            ["kafka"] = (instance, token) => KafkaInstanceRunner.ConsumeAsync(instance, _buffer, _decoder, _logger, token),
            ["rabbitmq"] = (instance, token) => RabbitMqInstanceRunner.ConsumeAsync(instance, _buffer, _decoder, _logger, token),
            ["pulsar"] = (instance, token) => PulsarInstanceRunner.ConsumeAsync(instance, _buffer, _decoder, _logger, token),
        };
    }

    /// <inheritdoc/>
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        _stoppingToken = stoppingToken;
        _logger.LogInformation("MQ 消费管理器启动（多实例，每 {Seconds}s 检测配置变化自动热更新）", PollIntervalSeconds);
        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                await ReconcileAsync();
                if (await _wake.WaitAsync(TimeSpan.FromSeconds(PollIntervalSeconds), stoppingToken))
                {
                    // Clear before the next round reads the work covered by this signal.
                    Interlocked.Exchange(ref _wakePending, 0);
                }
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // 停机取消，走统一清理
        }

        await ShutdownAllAsync();
    }

    /// <summary>
    /// 一轮协调：读取期望实例集 → 停掉不在期望集或指纹变化的运行实例 → 启动新增/变化的实例.
    /// </summary>
    public async Task ReconcileAsync()
    {
        await _reconcileGate.WaitAsync();
        try { await ReconcileCoreAsync(); }
        finally
        {
            _fileDesired.Clear();
            _reconcileGate.Release();
        }
    }

    private async Task ReconcileCoreAsync()
    {
        Dictionary<long, (MqInstanceOptions Instance, byte[] Fingerprint)> desired;
        List<MqInstanceOptions> configured;
        try
        {
            var saved = _savedConfiguration;
            var (instances, revision) = _settingsProvider.ReadMqInstances(saved?.Revision);
            if (instances is null)
            {
                configured = saved!.Configured;
                desired = saved.Desired;
            }
            else
            {
                configured = instances;
                // File fallback uses the map protected by the gate. Retry readers share the saved snapshot.
                desired = revision is null ? _fileDesired : new();
                PopulateDesiredWithUtf8Fingerprints(configured, desired);
                _savedConfiguration = revision is null ? null : new(revision, configured, desired);
            }
        }
        catch (Exception exception)
        {
            _logger.LogWarning(exception, "MQ 实例配置读取失败，本轮维持现状");
            return;
        }

        var stopping = RequestConsumerStops(desired);
        foreach (var (id, (instance, fingerprint)) in desired)
        {
            if (!_running.ContainsKey(id))
            {
                LaunchConsumer(id, instance, fingerprint);
            }
        }

        if (stopping is not null)
        {
            await CompleteConsumerStopsAsync(stopping, desired);
        }

        // The reconcile gate protects this set, including handles that have not stopped yet.
        _retainedRuntimeIds.Clear();
        foreach (var instance in configured)
        {
            _retainedRuntimeIds.Add(instance.Id);
        }

        foreach (var id in _running.Keys)
        {
            _retainedRuntimeIds.Add(id);
        }

        MqRuntime.RemoveExcept(_retainedRuntimeIds);

        foreach (var instance in configured)
        {
            if (!desired.ContainsKey(instance.Id) && !_running.ContainsKey(instance.Id))
            {
                MqRuntime.SetState(instance.Id, instance.Enabled ? "error" : "disabled", instance.Enabled ? "消费配置不完整或解析规则无效" : null);
            }
        }
    }

    /// <summary>
    /// 计算期望实例集：过滤不可运行实例，生成 id → (实例, 配置指纹)（指纹变化即触发重启）.
    /// </summary>
    /// <param name="instances">实例列表.</param>
    /// <returns>期望运行集.</returns>
    public static Dictionary<long, (MqInstanceOptions Instance, string Fingerprint)> ComputeDesired(List<MqInstanceOptions> instances)
    {
        var desired = new Dictionary<long, (MqInstanceOptions Instance, string Fingerprint)>();
        PopulateDesired(instances, desired, static instance => JsonSerializer.Serialize(instance, JsonOptions));
        return desired;
    }

    private static void PopulateDesired<TFingerprint>(List<MqInstanceOptions> instances,
        Dictionary<long, (MqInstanceOptions Instance, TFingerprint Fingerprint)> desired, Func<MqInstanceOptions, TFingerprint> fingerprint)
    {
        foreach (var instance in instances)
        {
            if (!IsRunnable(instance))
            {
                continue;
            }

            desired[instance.Id] = (instance, fingerprint(instance));
        }
    }

    private void PopulateDesiredWithUtf8Fingerprints(List<MqInstanceOptions> instances,
        Dictionary<long, (MqInstanceOptions Instance, byte[] Fingerprint)> desired)
    {
        if (instances.Count == 0)
        {
            return;
        }

        var buffer = _fingerprintBuffer;
        try
        {
            using var writer = new Utf8JsonWriter(buffer);
            PopulateDesired(instances, desired, instance =>
            {
                buffer.ResetWrittenCount();
                writer.Reset();
                JsonSerializer.Serialize(writer, instance, MqInstanceFingerprintJsonContext.Default.MqInstanceOptions);
                writer.Flush();
                return _running.TryGetValue(instance.Id, out var current) && buffer.WrittenSpan.SequenceEqual(current.Fingerprint)
                    ? current.Fingerprint
                    : buffer.WrittenSpan.ToArray();
            });
        }
        finally
        {
            // Earlier instances may have written farther into the buffer than the last one.
            buffer.ResetWrittenCount();
            if (buffer.Capacity != 0)
            {
                buffer.GetSpan(buffer.Capacity).Clear();
            }

            if (buffer.Capacity > MaxRetainedFingerprintBufferCapacity)
            {
                _fingerprintBuffer = new();
            }
        }
    }

    /// <summary>
    /// 实例是否可运行：已启用、类型合法、连接串与有效 topic 齐备.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public static bool IsRunnable(MqInstanceOptions instance)
    {
        if (!instance.Enabled)
        {
            return false;
        }

        var endpoint = instance.Type switch
        {
            "kafka" => instance.BootstrapServers,
            "rabbitmq" => instance.Uri,
            "pulsar" => instance.ServiceUrl,
            _ => null,
        };
        if (string.IsNullOrWhiteSpace(endpoint))
        {
            return false;
        }

        foreach (var topic in instance.Topics)
        {
            if (IsValidTopic(topic))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// 有效 topic 列表（名称非空且解析规则在白名单内；无效项由 Runner 记 warning 忽略）.
    /// </summary>
    public static List<MqTopicOptions> ValidTopics(MqInstanceOptions instance)
    {
        return instance.Topics
            .Where(IsValidTopic)
            .ToList();
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool IsValidTopic(MqTopicOptions topic)
        => !string.IsNullOrWhiteSpace(topic.Name) && MqLogFormat.IsSupported(topic.Format);

    private void LaunchConsumer(long id, MqInstanceOptions instance, byte[] fingerprint)
    {
        if (!_consumerEntries.TryGetValue(instance.Type, out var entry))
        {
            return;
        }

        var cts = CancellationTokenSource.CreateLinkedTokenSource(_stoppingToken);
        Task task;
        try
        {
            MqRuntime.Start(id, instance.Topics.Select(t => (t.Name, t.MatchMode)));
            task = Task.Run(() => entry(instance, cts.Token), CancellationToken.None);
        }
        catch (Exception exception)
        {
            // 线程池拒绝等极端情形：不启动，下一轮重试
            _logger.LogWarning(exception, "MQ 消费者启动失败（实例={Name}），下轮重试", instance.Name);
            cts.Dispose();
            return;
        }

        _running[id] = new ConsumerHandle(fingerprint, task, cts);
        _logger.LogInformation("MQ 消费者已启动（实例={Name}，类型={Type}，topics={Topics}）", instance.Name, instance.Type, string.Join(",", ValidTopics(instance).Select(t => t.Name)));
    }

    private Dictionary<Task, ConsumerStop>? RequestConsumerStops(
        Dictionary<long, (MqInstanceOptions Instance, byte[] Fingerprint)> desired)
    {
        if (Volatile.Read(ref _pendingRetryCount) != 0)
        {
            foreach (var id in _retryRequests.Keys)
            {
                if (!desired.ContainsKey(id) || !_running.ContainsKey(id))
                {
                    RemoveRetryRequest(id);
                }
            }
        }

        Dictionary<Task, ConsumerStop>? stopping = null;
        foreach (var (id, handle) in _running)
        {
            var configured = desired.TryGetValue(id, out var target);
            var retry = configured && Volatile.Read(ref _pendingRetryCount) != 0 && _retryRequests.ContainsKey(id);
            if (!retry && configured && target.Fingerprint.AsSpan().SequenceEqual(handle.Fingerprint)
                && !handle.ConsumerTask.IsCompleted && !handle.Cts.IsCancellationRequested)
            {
                continue;
            }

            var completion = handle.RequestStop();
            if (handle.StopWaitExpired && !completion.IsCompleted)
            {
                continue;
            }

            var reason = retry ? "管理员立即重试" : configured ? "配置变更或任务结束" : "实例已删除或停用";
            (stopping ??= []).Add(completion, new(id, handle, reason, retry));
        }

        return stopping;
    }

    private async Task CompleteConsumerStopsAsync(Dictionary<Task, ConsumerStop> stopping,
        Dictionary<long, (MqInstanceOptions Instance, byte[] Fingerprint)> desired)
    {
        using var timer = new CancellationTokenSource();
        var deadline = Task.Delay(ShutdownGrace, timer.Token);
        try
        {
            CompleteReadyConsumerStops(stopping, desired);
            if (stopping.Count == 1)
            {
                await Task.WhenAny(stopping.Keys.First(), deadline);
            }
            else if (stopping.Count > 1)
            {
                var completions = Channel.CreateUnbounded<Task>(new UnboundedChannelOptions
                {
                    SingleReader = true,
                    AllowSynchronousContinuations = true,
                });
                foreach (var completion in stopping.Keys.Append(deadline))
                {
                    _ = completion.ContinueWith(static (task, state) =>
                    {
                        ((ChannelWriter<Task>)state!).TryWrite(task);
                    }, completions.Writer, timer.Token, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
                }

                while (stopping.Count != 0)
                {
                    var completion = await completions.Reader.ReadAsync();
                    if (completion == deadline)
                    {
                        break;
                    }

                    stopping.Remove(completion, out var stop);
                    CompleteConsumerStop(stop, completion, desired);
                }
            }
        }
        finally
        {
            timer.Cancel();
        }

        CompleteReadyConsumerStops(stopping, desired);
        foreach (var (completion, stop) in stopping)
        {
            if (_stoppingToken.CanBeCanceled && !_stoppingToken.IsCancellationRequested)
            {
                stop.Handle.StopWaitExpired = true;
                _ = completion.ContinueWith(static (_, state) => ((MqConsumerManagerService)state!).SignalReconcile(),
                    this, _stoppingToken, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            }

            _logger.LogWarning("MQ 消费者尚未退出，延后重建（实例={InstanceId}，{Reason}）", stop.Id, stop.Reason);
        }
    }

    private void CompleteReadyConsumerStops(Dictionary<Task, ConsumerStop> stopping,
        Dictionary<long, (MqInstanceOptions Instance, byte[] Fingerprint)> desired)
    {
        foreach (var (completion, stop) in stopping)
        {
            if (completion.IsCompleted)
            {
                stopping.Remove(completion);
                CompleteConsumerStop(stop, completion, desired);
            }
        }
    }

    private void CompleteConsumerStop(ConsumerStop stop, Task completion,
        Dictionary<long, (MqInstanceOptions Instance, byte[] Fingerprint)> desired)
    {
        if (completion.IsFaulted)
        {
            _logger.LogDebug(completion.Exception, "MQ 消费者退出（实例={InstanceId}）", stop.Id);
        }

        _running.Remove(stop.Id);
        if (stop.Retry)
        {
            RemoveRetryRequest(stop.Id);
        }

        MqRuntime.SetState(stop.Id, "stopped");
        stop.Handle.Cts.Dispose();
        _logger.LogInformation("MQ 消费者已停止（{Reason}）", stop.Reason);
        if (desired.TryGetValue(stop.Id, out var target))
        {
            LaunchConsumer(stop.Id, target.Instance, target.Fingerprint);
        }
    }

    private async Task ShutdownAllAsync()
    {
        var handles = _running.Values.ToList();
        _running.Clear();
        if (handles.Count == 0)
        {
            return;
        }

        // 有界等待消费者退出；超时不阻塞宿主停机（消费循环会随取消令牌自行结束）
        var allStopped = Task.WhenAll(handles.Select(handle => handle.RequestStop()));
        await Task.WhenAny(allStopped, Task.Delay(ShutdownGrace));
    }

    private sealed record SavedConfiguration(object Revision, List<MqInstanceOptions> Configured,
        Dictionary<long, (MqInstanceOptions Instance, byte[] Fingerprint)> Desired);

    private readonly record struct ConsumerStop(long Id, ConsumerHandle Handle, string Reason, bool Retry);

    /// <summary>
    /// 单实例运行态：配置指纹 + 消费任务 + 取消令牌.
    /// </summary>
    private sealed class ConsumerHandle(byte[] fingerprint, Task task, CancellationTokenSource cts)
    {
        public byte[] Fingerprint { get; } = fingerprint;

        private Task? _stop;

        public Task ConsumerTask { get; } = task;

        public CancellationTokenSource Cts { get; } = cts;

        public bool StopWaitExpired { get; set; }

        public Task RequestStop() => _stop ??= Task.WhenAll(ConsumerTask, Cts.CancelAsync());
    }
}
