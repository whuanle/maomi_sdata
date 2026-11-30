<<<<<<< HEAD
using System.Diagnostics;
using System.Text;
=======
using System.Buffers;
>>>>>>> origin/main
using System.Threading.Channels;
using DuckDB.NET.Data;
using SData.Store.Models;

namespace SData.Store;

/// <summary>
/// 接入数据类型.
/// </summary>
public enum IngestKind
{
    /// <summary>日志.</summary>
    Log,

    /// <summary>链路 span.</summary>
    Trace,

    /// <summary>指标.</summary>
    Metric,

    /// <summary>遥测.</summary>
    Telemetry,

    /// <summary>RUM 行为事件.</summary>
    RumEvent,

    /// <summary>RUM 会话.</summary>
    RumSession,

    /// <summary>RUM 回放分片.</summary>
    RumReplay,

    /// <summary>消费统计采样.</summary>
    MqConsumption,
}

/// <summary>
/// 缓冲条目.
/// </summary>
public readonly struct IngestItem
{
    /// <summary>
    /// Initializes a new instance of the <see cref="IngestItem"/> struct.
    /// </summary>
    /// <param name="kind">类型.</param>
    /// <param name="record">记录.</param>
    /// <param name="persisted">可选的持久化完成回执.</param>
    /// <param name="counted">是否占用条数闸门（MQ 持久化路径仅受字节预算约束，不占条数）.</param>
    public IngestItem(IngestKind kind, object record, TaskCompletionSource? persisted = null, bool counted = true)
        : this(kind, record, 0, persisted, counted)
    {
    }

    internal IngestItem(IngestKind kind, object record, long reservedBytes, TaskCompletionSource? persisted = null, bool counted = true)
    {
        Record = record;
        Persisted = persisted;
        ReservedBytes = reservedBytes;
        Kind = kind;
        Counted = counted;
        ReservedBytes = reservedBytes;
    }

    /// <summary>记录.</summary>
    public object Record { get; }

    /// <summary>可选的持久化完成回执.</summary>
    public TaskCompletionSource? Persisted { get; }

    internal long ReservedBytes { get; }

    /// <summary>类型.</summary>
    public IngestKind Kind { get; }

    /// <summary>是否占用条数闸门（写入器读出后按此释放）.</summary>
    public bool Counted { get; }

    /// <summary>该条目入队时占用的字节预算；未经过缓冲准入的条目为零.</summary>
    internal long ReservedBytes { get; }
}

/// <summary>
/// 接入内存缓冲实现（动态闸门：条数 + 字节预算双 CAS，容量随 AdaptiveTuningService 扩缩；
/// 通道本身以「硬顶 × 2」作溢出安全网，正常流量由动态闸门拒绝）.
/// </summary>
public class IngestBuffer : IIngestBuffer
{
    private static readonly string[] KindNames = Enum.GetNames<IngestKind>().Select(name => name.ToLowerInvariant()).ToArray();

    private readonly Channel<IngestItem> _channel;
    private readonly int _channelCapacity;
    private readonly object _publishGate = new();
    private readonly int[] _buffered = new int[KindNames.Length];
    private BatchWaiter? _batchWaiter;
    private int _capacity;
    private long _byteBudgetBytes;
    private long _estimatedBytes;
    private ByteBudgetSignal? _byteBudgetSignal;
    private readonly Dictionary<long, int> _waitingByteCounts = new();
    private int _count;
    private IngestWriterFailure? _writerFailure;
    private int _persistWaiters;

    public void WriterFailed(Exception exception)
    {
        var (code, reason) = ClassifyFailure(exception);
        Volatile.Write(ref _writerFailure, new IngestWriterFailure(code, reason, DateTimeOffset.UtcNow, null));
    }

    private static (string Code, string Reason) ClassifyFailure(Exception exception)
    {
        var failures = new List<Exception>();
        for (Exception? current = exception; current != null; current = current.InnerException)
        {
            failures.Add(current);
        }

        if (failures.OfType<DuckDBException>().Any(error =>
            error.Message.Contains("database has been invalidated", StringComparison.OrdinalIgnoreCase)
            || error.Message.Contains("FATAL", StringComparison.OrdinalIgnoreCase)))
        {
            return ("database_invalidated", "DuckDB 已失效，无法继续落库；请检查服务日志并重启服务，未提交消息不会确认");
        }

        if (failures.Any(error => error is OutOfMemoryException
            || error is DuckDBException && error.Message.Contains("Out of Memory", StringComparison.OrdinalIgnoreCase)))
        {
            return ("storage_memory", "DuckDB 内存不足，批次保留重试；请降低查询并发和线程数，并检查内存配额及临时磁盘空间");
        }

        if (failures.Any(error => error is IOException
            || error is DuckDBException && error.Message.Contains("IO Error", StringComparison.OrdinalIgnoreCase)))
        {
            return ("storage_io", "存储读写失败，请检查磁盘空间与权限");
        }

        return ("batch_write_failed", "DuckDB 批量提交失败，批次保留重试，请检查服务日志");
    }

    public void WriterRecovered()
    {
        var failure = Volatile.Read(ref _writerFailure);
        if (failure != null && failure.RecoveredAt == null)
            Interlocked.CompareExchange(ref _writerFailure, failure with { RecoveredAt = DateTimeOffset.UtcNow }, failure);
    }
    private readonly long _byteBudgetCeiling;
    private readonly long[] _processed = new long[KindNames.Length];
    private readonly long[] _dropped = new long[KindNames.Length];

    /// <summary>
    /// Initializes a new instance of the <see cref="IngestBuffer"/> class.
    /// </summary>
    /// <param name="tuning">自动调参状态（初始容量/预算取基线，后续随扩缩调整）.</param>
    public IngestBuffer(ITuningState tuning)
    {
        // 安全网容量 = 条数硬顶 × 2：正常流量由动态闸门拒绝，通道满仅是极端兜底
        _channelCapacity = Math.Max(1024, tuning.BufferCapacityCeiling * 2);
        _channel = Channel.CreateBounded<IngestItem>(new BoundedChannelOptions(_channelCapacity)
        {
            SingleReader = true,
            SingleWriter = false,
            FullMode = BoundedChannelFullMode.Wait,
        });
        Reader = new BufferedReader(_channel.Reader, _buffered);
        _byteBudgetCeiling = Math.Max(1L, tuning.BufferByteBudgetCeilingBytes);
        Volatile.Write(ref _capacity, Math.Max(1, tuning.BufferCapacity));
        Volatile.Write(ref _byteBudgetBytes, Math.Max(1L, tuning.BufferByteBudgetBytes));
    }

    /// <summary>
    /// 读取通道（写入器使用）.
    /// </summary>
    public ChannelReader<IngestItem> Reader { get; }

    /// <summary>
    /// 写入数据.
    /// </summary>
    /// <param name="kind">类型.</param>
    /// <param name="record">记录.</param>
    /// <returns>false = 缓冲满被丢弃.</returns>
    public bool TryEnqueue(IngestKind kind, object record)
    {
        var estimated = EstimateRecord(record);
        if (!TryReserveBytes(estimated))
        {
            Interlocked.Increment(ref _dropped[(int)kind]);
            return false;
        }

        if (!TryReserveSlot())
        {
            ReleaseBufferedBytes(estimated);
            Interlocked.Increment(ref _dropped[(int)kind]);
            return false;
        }

        if (TryWriteBuffered(new IngestItem(kind, record, estimated)))
        {
            return true;
        }

        ReleaseSlot();
        ReleaseBufferedBytes(estimated);
        Interlocked.Increment(ref _dropped[(int)kind]);
        return false;
    }

    private (long Accepted, long Dropped, IReadOnlyList<T> Rejected) TryEnqueueBatch<T>(IngestKind kind, IReadOnlyList<T> records)
    {
        var count = records.Count;
        if (count == 0)
        {
            return (0, 0, Array.Empty<T>());
        }

<<<<<<< HEAD
        if (count > Capacity)
        {
            return RejectBatch(kind, records);
        }

        // 在发布闸门外计算各条记录的预留值，成功入队后由对应条目持有。
        var estimates = new long[count];
        long totalEstimated = 0;
        for (var i = 0; i < count; i++)
=======
        if (count >= Capacity)
        {
            // 无法整批容纳的请求沿用逐条接收语义。
            List<T>? rejected = null;
            for (var i = 0; i < count; i++)
            {
                var record = records[i];
                if (!TryEnqueue(kind, record!))
                {
                    (rejected ??= []).Add(record);
                }
            }

            var dropped = rejected?.Count ?? 0;
            return (count - dropped, dropped, rejected is null ? Array.Empty<T>() : rejected);
        }

        // 水位已放不下时先拒绝，避免扫描整批正文。CAS 仍负责最终准入。
        if (count > Capacity - ApproximateBufferedCount)
>>>>>>> origin/main
        {
            return RejectBatch(kind, records, count);
        }

<<<<<<< HEAD
        if (!TryReserveSlots(count))
        {
            return RejectBatch(kind, records);
        }

        if (!TryReserveBytes(totalEstimated))
        {
            ReleaseSlots(count);
            return RejectBatch(kind, records);
        }

        if (!TryWriteBatch(kind, records, estimates))
        {
            ReleaseSlots(count);
            ReleaseBufferedBytes(totalEstimated);
            return RejectBatch(kind, records);
        }

        return (count, 0, Array.Empty<T>());
    }

    private (long Accepted, long Dropped, IReadOnlyList<T> Rejected) RejectBatch<T>(IngestKind kind, IReadOnlyList<T> records)
    {
        Interlocked.Add(ref _dropped[(int)kind], records.Count);
        return (0, records.Count, records.ToArray());
    }

    private bool TryWriteBatch<T>(IngestKind kind, IReadOnlyList<T> records, long[] estimates)
    {
        lock (_publishGate)
        {
            // MQ 不占动态条数预算，所以需要在所有生产者共用的发布闸门内再检查通道空间。
            if (estimates.Length > _channelCapacity - _channel.Reader.Count)
            {
                return false;
            }

            // 通道由本类持有且不会关闭。预检后只有读者能够并发改变通道空间。
            for (var i = 0; i < estimates.Length; i++)
            {
                var written = TryWriteBufferedCore(new IngestItem(kind, records[i]!, estimates[i]));
                Debug.Assert(written, "A reserved ingest batch item must fit in the channel.");
            }

            return true;
        }
=======
        var estimates = ArrayPool<long>.Shared.Rent(count);
        try
        {
            long totalEstimated = 0;
            for (var i = 0; i < count; i++)
            {
                estimates[i] = EstimateRecord(records[i]!);
                totalEstimated += estimates[i];
            }

            if (!TryReserveSlots(count))
            {
                return RejectBatch(kind, records, count);
            }

            if (!TryReserveBytes(totalEstimated))
            {
                ReleaseSlots(count);
                return RejectBatch(kind, records, count);
            }

            List<T>? rejected = null;
            for (var i = 0; i < count; i++)
            {
                var record = records[i];
                if (!TryWriteBuffered(new IngestItem(kind, record!, estimates[i])))
                {
                    // 通道已满时只回滚该条尚未提交的预留。
                    ReleaseSlot();
                    ReleaseBufferedBytes(estimates[i]);
                    Interlocked.Increment(ref _dropped[(int)kind]);
                    (rejected ??= []).Add(record);
                }
            }

            var dropped = rejected?.Count ?? 0;
            return (count - dropped, dropped, rejected is null ? Array.Empty<T>() : rejected);
        }
        finally
        {
            ArrayPool<long>.Shared.Return(estimates);
        }
    }

    private (long Accepted, long Dropped, IReadOnlyList<T> Rejected) RejectBatch<T>(IngestKind kind, IReadOnlyList<T> records, int count)
    {
        Interlocked.Add(ref _dropped[(int)kind], count);
        return (0, count, new List<T>(records));
>>>>>>> origin/main
    }

    /// <inheritdoc/>
    public async Task PersistLogsAsync(IReadOnlyList<LogRecord> records, CancellationToken cancellationToken)
    {
        var count = records.Count;
        if (count == 0)
        {
            return;
        }

<<<<<<< HEAD
        // 超硬上限的记录永远无法入队。先检查整条 MQ 消息，避免前面的记录已提交而消息无法确认。
        cancellationToken.ThrowIfCancellationRequested();
        var firstEstimate = EstimatePersistedLog(records[0]);
        var remainingEstimates = records.Count == 1 ? null : new long[records.Count - 1];
        if (remainingEstimates is not null)
        {
            for (var i = 0; i < remainingEstimates.Length; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                remainingEstimates[i] = EstimatePersistedLog(records[i + 1]);
            }
        }

        Interlocked.Increment(ref _persistWaiters);
=======
        cancellationToken.ThrowIfCancellationRequested();
        var budget = RecordAdmissionBudgetBytes;
        var estimates = ArrayPool<long>.Shared.Rent(count);
>>>>>>> origin/main
        try
        {
            // 先逐条检查能否在空缓冲下容纳，避免前缀落库后被超限记录阻断。
            long requiredBudget = 0;
            for (var i = 0; i < count; i++)
            {
<<<<<<< HEAD
                var estimated = i == 0 ? firstEstimate : remainingEstimates![i - 1];
                var reservation = WaitReserveBytesAsync(estimated, cancellationToken);
                if (!reservation.IsCompleted)
                {
                    // 已有批次需先提交，等待字节的 MQ 才能入队。
                    Volatile.Read(ref _batchWaiter)?.Complete();
                }

                await reservation;
                var persisted = i == records.Count - 1 ? receipt : null;
                var item = new IngestItem(IngestKind.Log, records[i], estimated, persisted, counted: false);
                try
                {
                    await WriteBufferedAsync(item, cancellationToken);
                }
                catch
                {
                    ReleaseBufferedBytes(estimated);
                    throw;
                }
=======
                var estimated = EstimateRecord(records[i]);
                estimates[i] = estimated;
                requiredBudget = Math.Max(requiredBudget, estimated);
>>>>>>> origin/main
            }

            if (requiredBudget > budget)
            {
                throw new IngestRecordBudgetException(requiredBudget, budget);
            }

            cancellationToken.ThrowIfCancellationRequested();
            Interlocked.Increment(ref _persistWaiters);
            try
            {
                // 单读者 FIFO 且批次顺序落库，最后一条落库即代表整批已提交。
                var receipt = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                for (var i = 0; i < count; i++)
                {
                    var estimated = estimates[i];
                    await WaitReserveBytesAsync(estimated, cancellationToken);
                    var item = i == count - 1
                        ? new IngestItem(IngestKind.Log, records[i], estimated, receipt, counted: false)
                        : new IngestItem(IngestKind.Log, records[i], estimated, counted: false);
                    try
                    {
                        await WriteBufferedAsync(item, cancellationToken);
                    }
                    catch
                    {
                        ReleaseBufferedBytes(estimated);
                        throw;
                    }
                }

                await receipt.Task.WaitAsync(cancellationToken);
            }
            finally
            {
                Interlocked.Decrement(ref _persistWaiters);
            }
        }
        finally
        {
            ArrayPool<long>.Shared.Return(estimates);
        }
    }

    private long EstimatePersistedLog(LogRecord record)
    {
        var estimated = EstimateRecord(record);
        if (estimated > _byteBudgetCeiling)
        {
            throw new IngestRecordTooLargeException(estimated, _byteBudgetCeiling);
        }

        return estimated;
    }

    private bool TryWriteBuffered(IngestItem item)
    {
        lock (_publishGate)
        {
            return TryWriteBufferedCore(item);
        }
    }

    private bool TryWriteBufferedCore(IngestItem item)
    {
        // 先计数再发布，读者可能在 TryWrite 返回前取走条目。
        ref var buffered = ref _buffered[(int)item.Kind];
        Interlocked.Increment(ref buffered);
        if (_channel.Writer.TryWrite(item))
        {
            var waiter = Volatile.Read(ref _batchWaiter);
            if (waiter is not null && !waiter.Task.IsCompleted
                && (!item.Counted || _channel.Reader.Count >= waiter.MinimumCount))
            {
                waiter.Complete();
            }

            return true;
        }

        Interlocked.Decrement(ref buffered);
        return false;
    }

    private async ValueTask WriteBufferedAsync(IngestItem item, CancellationToken cancellationToken)
    {
        // 只在实际尝试入队的短窗口计数，等待通道可写的 MQ 记录仍在通道外。
        cancellationToken.ThrowIfCancellationRequested();
        while (!TryWriteBuffered(item))
        {
            Volatile.Read(ref _batchWaiter)?.Complete();
            if (!await _channel.Writer.WaitToWriteAsync(cancellationToken))
            {
                throw new ChannelClosedException();
            }

            cancellationToken.ThrowIfCancellationRequested();
        }
    }

    /// <summary>有调用方正在等待落库回执（写入器应立即刷写，不做低水位聚合等待）.</summary>
    public bool HasPersistWaiters => Volatile.Read(ref _persistWaiters) > 0;

    /// <summary>单写入器在低水位等待半批、MQ 回执请求或本轮截止时间.</summary>
    internal async Task WaitForBatchAsync(int minimumCount, int flushIntervalMs, CancellationToken stoppingToken)
    {
        var waiter = new BatchWaiter(minimumCount);
        Volatile.Write(ref _batchWaiter, waiter);
        try
        {
            stoppingToken.ThrowIfCancellationRequested();
            // 登记后再检查，覆盖写入器判断低水位时已经开始的入队或 MQ 请求。
            if (HasPersistWaiters || _channel.Reader.Count >= minimumCount || flushIntervalMs <= 0)
            {
                return;
            }

            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
            using var registration = deadline.Token.UnsafeRegister(static state => ((BatchWaiter)state!).Complete(), waiter);
            deadline.CancelAfter(flushIntervalMs);
            await waiter.Task;
            stoppingToken.ThrowIfCancellationRequested();
        }
        finally
        {
            Volatile.Write(ref _batchWaiter, null);
        }
    }

    /// <inheritdoc/>
    public bool TryEnqueueLog(LogRecord record) => TryEnqueue(IngestKind.Log, record);

    /// <inheritdoc/>
    public (long Accepted, long Dropped, IReadOnlyList<LogRecord> Rejected) TryEnqueueLogs(IReadOnlyList<LogRecord> records)
        => TryEnqueueBatch(IngestKind.Log, records);

    /// <inheritdoc/>
    public bool TryEnqueueMqConsumption(MqConsumptionRecord record) => TryEnqueue(IngestKind.MqConsumption, record);

    /// <inheritdoc/>
    public bool TryEnqueueSpan(SpanRecord record) => TryEnqueue(IngestKind.Trace, record);

    /// <inheritdoc/>
    public (long Accepted, long Dropped, IReadOnlyList<SpanRecord> Rejected) TryEnqueueSpans(IReadOnlyList<SpanRecord> records)
        => TryEnqueueBatch(IngestKind.Trace, records);

    /// <inheritdoc/>
    public bool TryEnqueueMetric(MetricPointRecord record) => TryEnqueue(IngestKind.Metric, record);

    /// <inheritdoc/>
    public (long Accepted, long Dropped, IReadOnlyList<MetricPointRecord> Rejected) TryEnqueueMetrics(IReadOnlyList<MetricPointRecord> records)
        => TryEnqueueBatch(IngestKind.Metric, records);

    /// <inheritdoc/>
    public bool TryEnqueueTelemetry(TelemetryRecord record) => TryEnqueue(IngestKind.Telemetry, record);

    /// <inheritdoc/>
    public (long Accepted, long Dropped, IReadOnlyList<TelemetryRecord> Rejected) TryEnqueueTelemetry(IReadOnlyList<TelemetryRecord> records)
        => TryEnqueueBatch(IngestKind.Telemetry, records);

    /// <inheritdoc/>
    public bool TryEnqueueRumEvent(RumEventRecord record) => TryEnqueue(IngestKind.RumEvent, record);

    /// <inheritdoc/>
    public bool TryEnqueueRumSession(RumSessionRecord record) => TryEnqueue(IngestKind.RumSession, record);

    /// <inheritdoc/>
    public bool TryEnqueueRumReplay(RumReplayRecord record) => TryEnqueue(IngestKind.RumReplay, record);

    /// <summary>运行时调整条数容量与字节预算（缩容只影响新准入，存量自然排空）.</summary>
    public void Resize(int capacityItems, long byteBudgetBytes)
    {
        Volatile.Write(ref _capacity, Math.Max(1, capacityItems));
        var budget = Math.Max(1L, byteBudgetBytes);
        if (Interlocked.Exchange(ref _byteBudgetBytes, budget) < budget)
        {
            SignalByteBudgetAvailable();
        }
    }

    /// <summary>写入器释放已读出条目的条数闸门（仅 TryEnqueue 路径占用的条目计数）.</summary>
    public void ReleaseSlots(int countedCount)
    {
        if (countedCount > 0)
        {
            Interlocked.Add(ref _count, -countedCount);
        }
    }

    /// <summary>释放单个条数闸门（入队失败回滚）.</summary>
    private void ReleaseSlot() => Interlocked.Decrement(ref _count);

    /// <inheritdoc/>
    public bool CanAcceptBytes(long bytes)
    {
        if (bytes <= 0)
        {
            return true;
        }

        var budget = Volatile.Read(ref _byteBudgetBytes);
        var current = Volatile.Read(ref _estimatedBytes);
        return current <= budget
            && bytes <= budget - current;
    }

    /// <inheritdoc/>
    public int ApproximateBufferedCount => Volatile.Read(ref _count);

    /// <inheritdoc/>
    public long RecordAdmissionBudgetBytes => Volatile.Read(ref _byteBudgetBytes);

    /// <inheritdoc/>
    public int Capacity => Volatile.Read(ref _capacity);

    /// <summary>条数闸门 CAS 预留（满即拒绝；容量动态可调）.</summary>
    private bool TryReserveSlot()
    {
        while (true)
        {
            var current = Volatile.Read(ref _count);
            if (current >= Volatile.Read(ref _capacity))
            {
                return false;
            }

            if (Interlocked.CompareExchange(ref _count, current + 1, current) == current)
            {
                return true;
            }
        }
    }

    /// <summary>条数闸门 CAS 批量预留（整批原子：名额不足则整批拒绝）.</summary>
    private bool TryReserveSlots(int count)
    {
        while (true)
        {
            var current = Volatile.Read(ref _count);
            if (count > Volatile.Read(ref _capacity) - current)
            {
                return false;
            }

            if (Interlocked.CompareExchange(ref _count, current + count, current) == current)
            {
                return true;
            }
        }
    }

    private bool TryReserveBytes(long bytes, long minimumBudget = 0)
    {
        if (bytes <= 0)
        {
            return true;
        }

        while (true)
        {
            var budget = Math.Max(Volatile.Read(ref _byteBudgetBytes), minimumBudget);
            var current = Volatile.Read(ref _estimatedBytes);
            if (current > budget || bytes > budget - current)
            {
                return false;
            }

            var next = current + bytes;
            if (Interlocked.CompareExchange(ref _estimatedBytes, next, current) == current)
            {
                return true;
            }
        }
    }

    private Task WaitReserveBytesAsync(long bytes, CancellationToken cancellationToken)
        => TryReserveBytes(bytes) ? Task.CompletedTask : WaitForByteBudgetAsync(bytes, cancellationToken);

    private async Task WaitForByteBudgetAsync(long bytes, CancellationToken cancellationToken)
    {
<<<<<<< HEAD
        cancellationToken.ThrowIfCancellationRequested();
        lock (_waitingByteCounts)
=======
        // 缩容只约束新准入。已经通过检查的较大记录在旧字节排空后仍能入队。
        while (!TryReserveBytes(bytes, minimumBudget: bytes))
>>>>>>> origin/main
        {
            _waitingByteCounts.TryGetValue(bytes, out var count);
            _waitingByteCounts[bytes] = count + 1;
        }

        try
        {
            do
            {
                var signal = Volatile.Read(ref _byteBudgetSignal);
                if (signal is null)
                {
                    var next = new ByteBudgetSignal();
                    signal = Interlocked.CompareExchange(ref _byteBudgetSignal, next, null) ?? next;
                }

                signal.Register(bytes);

                // 注册后再检查，覆盖首次预留失败和登记等待之间发生的释放或扩容。
                if (TryReserveBytes(bytes))
                {
                    return;
                }

                await signal.Task.WaitAsync(cancellationToken);
                cancellationToken.ThrowIfCancellationRequested();
            }
            while (!TryReserveBytes(bytes));
        }
        finally
        {
            lock (_waitingByteCounts)
            {
                var count = _waitingByteCounts[bytes];
                if (count == 1)
                {
                    _waitingByteCounts.Remove(bytes);
                }
                else
                {
                    _waitingByteCounts[bytes] = count - 1;
                }
            }
        }
    }

<<<<<<< HEAD
    /// <summary>取仍在等待且超过当前总预算的最小记录估算值；无符合项时为零.</summary>
    internal long MinimumWaitingBytesAbove(long budget)
    {
        lock (_waitingByteCounts)
        {
            var minimum = long.MaxValue;
            foreach (var (bytes, _) in _waitingByteCounts)
            {
                if (bytes > budget)
                {
                    minimum = Math.Min(bytes, minimum);
                }
            }

            return minimum == long.MaxValue ? 0 : minimum;
        }
    }

    /// <summary>释放未成功入队或已成功提交的条目预留.</summary>
=======
>>>>>>> origin/main
    internal void ReleaseBufferedBytes(long bytes)
    {
        if (bytes > 0)
        {
            Interlocked.Add(ref _estimatedBytes, -bytes);
            SignalByteBudgetAvailable();
        }
    }

    private void SignalByteBudgetAvailable()
    {
        var signal = Volatile.Read(ref _byteBudgetSignal);
        if (signal is not null && CanAcceptBytes(signal.MinimumBytes)
            && Interlocked.CompareExchange(ref _byteBudgetSignal, null, signal) == signal)
        {
            signal.Complete();
        }
    }

    private static long EstimateRecord(object record)
    {
        const long fixedCost = 64;
<<<<<<< HEAD
        const long defaultFixedCost = fixedCost + 128;
=======
>>>>>>> origin/main
        return record switch
        {
            LogRecord log => fixedCost
                + Utf8(log.Service) + Utf8(log.Severity) + Utf8(log.Body)
                + Utf8(log.TraceId) + Utf8(log.SpanId) + Utf8(log.AttributesJson)
                + Utf8(log.ResourceJson) + Utf8(log.Source),
            SpanRecord span => fixedCost
                + Utf8(span.TraceId) + Utf8(span.SpanId) + Utf8(span.ParentSpanId)
                + Utf8(span.Service) + Utf8(span.Name) + Utf8(span.Kind) + Utf8(span.Status)
                + Utf8(span.AttributesJson) + Utf8(span.EventsJson) + Utf8(span.ResourceJson),
            MetricPointRecord metric => fixedCost + Utf8(metric.Name)
                + Utf8(metric.LabelsJson) + Utf8(metric.Kind),
            TelemetryRecord telemetry => fixedCost + Utf8(telemetry.DeviceKey)
                + Utf8(telemetry.Signal) + Utf8(telemetry.StrValue),
            RumEventRecord rumEvent => defaultFixedCost
                + Utf8(rumEvent.ProjectKey) + Utf8(rumEvent.SessionId) + Utf8(rumEvent.EventType)
                + Utf8(rumEvent.EventName) + Utf8(rumEvent.PagePath) + Utf8(rumEvent.PayloadJson),
            RumSessionRecord rumSession => defaultFixedCost
                + Utf8(rumSession.ProjectKey) + Utf8(rumSession.SessionId)
                + Utf8(rumSession.UserAgent) + Utf8(rumSession.Domain),
            RumReplayRecord rumReplay => defaultFixedCost
                + Utf8(rumReplay.ProjectKey) + Utf8(rumReplay.SessionId) + Utf8(rumReplay.BlobBase64),
            MqConsumptionRecord mq => defaultFixedCost
                + Utf8(mq.SessionId) + Utf8(mq.Rule) + Utf8(mq.MatchMode) + Utf8(mq.State) + Utf8(mq.DiagnosticsJson),
            _ => defaultFixedCost,
        };
    }

    private static long Utf8(string? value)
    {
        return string.IsNullOrEmpty(value) ? 0 : Encoding.UTF8.GetByteCount(value);
    }

    /// <inheritdoc/>
    public IngestBufferStats GetStats()
    {
        var stats = new IngestBufferStats
        {
            WriterFailure = Volatile.Read(ref _writerFailure),
            TotalBuffered = _channel.Reader.Count,
        };
        for (var i = 0; i < KindNames.Length; i++)
        {
            var name = KindNames[i];
            stats.Buffered[name] = Volatile.Read(ref _buffered[i]);
            stats.Processed[name] = Interlocked.Read(ref _processed[i]);
            stats.Dropped[name] = Interlocked.Read(ref _dropped[i]);
        }

        stats.BufferedBytes = Volatile.Read(ref _estimatedBytes);
        stats.ByteBudgetBytes = RecordAdmissionBudgetBytes;

        return stats;
    }

    /// <summary>
    /// 写入器标记一批已处理.
    /// </summary>
    /// <param name="kind">类型.</param>
    /// <param name="count">条数.</param>
    public void MarkProcessed(IngestKind kind, int count)
    {
        Interlocked.Add(ref _processed[(int)kind], count);
    }

    private sealed class BatchWaiter(int minimumCount)
    {
        private readonly TaskCompletionSource _completion = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public int MinimumCount { get; } = minimumCount;

        public Task Task => _completion.Task;

        public void Complete() => _completion.TrySetResult();
    }

    private sealed class ByteBudgetSignal
    {
        private readonly TaskCompletionSource _completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private long _minimumBytes = long.MaxValue;

        public Task Task => _completion.Task;

        // 取消可能留下偏小的阈值。它只会提前唤醒一次，随后由仍在等待的请求登记新阈值。
        public long MinimumBytes => Volatile.Read(ref _minimumBytes);

        public void Register(long bytes)
        {
            var minimum = MinimumBytes;
            while (bytes < minimum)
            {
                var previous = Interlocked.CompareExchange(ref _minimumBytes, bytes, minimum);
                if (previous == minimum)
                {
                    return;
                }

                minimum = previous;
            }
        }

        public void Complete() => _completion.TrySetResult();
    }

    private sealed class BufferedReader(ChannelReader<IngestItem> inner, int[] buffered) : ChannelReader<IngestItem>
    {
        public override Task Completion => inner.Completion;

        public override bool CanCount => inner.CanCount;

        public override int Count => inner.Count;

        public override bool CanPeek => inner.CanPeek;

        public override bool TryPeek(out IngestItem item) => inner.TryPeek(out item);

        public override ValueTask<bool> WaitToReadAsync(CancellationToken cancellationToken = default)
            => inner.WaitToReadAsync(cancellationToken);

        public override bool TryRead(out IngestItem item)
        {
            if (!inner.TryRead(out item))
            {
                return false;
            }

            Interlocked.Decrement(ref buffered[(int)item.Kind]);
            return true;
        }
    }
}
