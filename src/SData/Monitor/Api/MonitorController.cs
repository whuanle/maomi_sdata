using System.Globalization;
using System.Text;
using Mediator;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace SData.Monitor.Api;

/// <summary>
/// 监控接口.
/// </summary>
[ApiController]
[Route("monitor")]
public class MonitorController : ControllerBase
{
    private readonly IMediator _mediator;
    private readonly SData.Store.IIngestBuffer _buffer;
    private readonly SData.Store.IStorageMetrics _storageMetrics;
    private readonly SData.Store.IStorePerformanceMetrics _storePerformanceMetrics;

    /// <summary>
    /// Initializes a new instance of the <see cref="MonitorController"/> class.
    /// </summary>
    /// <param name="mediator">mediator.</param>
    /// <param name="buffer">接入缓冲.</param>
    /// <param name="storageMetrics">后台存储采样.</param>
    /// <param name="storePerformanceMetrics">Store 性能计数快照.</param>
    public MonitorController(
        IMediator mediator,
        SData.Store.IIngestBuffer buffer,
        SData.Store.IStorageMetrics storageMetrics,
        SData.Store.IStorePerformanceMetrics storePerformanceMetrics)
    {
        _mediator = mediator;
        _buffer = buffer;
        _storageMetrics = storageMetrics;
        _storePerformanceMetrics = storePerformanceMetrics;
    }

    /// <summary>
    /// 存活探针.
    /// </summary>
    /// <returns>ok.</returns>
    [HttpGet("/health")]
    [HttpGet("/api/health")]
    [AllowAnonymous]
    public IActionResult Health()
    {
        return Ok(new { status = "ok" });
    }

    /// <summary>
    /// Prometheus 指标文本.
    /// </summary>
    /// <returns>文本.</returns>
    [HttpGet("/metrics")]
    [AllowAnonymous]
    [Produces("text/plain")]
    public async Task<string> Metrics(CancellationToken cancellationToken)
    {
        var status = await _mediator.Send(new QueryStatusCommand { IncludeDetails = false }, cancellationToken);
        var output = new StringBuilder(4096);
        var culture = CultureInfo.InvariantCulture;
        output.Append("# HELP sdata_uptime_seconds Service uptime in seconds.\n# TYPE sdata_uptime_seconds gauge\n");
        output.Append(culture, $"sdata_uptime_seconds {status.UptimeSeconds}\n");
        output.Append("# HELP sdata_process_memory_bytes Process working set bytes.\n# TYPE sdata_process_memory_bytes gauge\n");
        output.Append(culture, $"sdata_process_memory_bytes {status.ProcessMemoryBytes}\n");
        output.Append("# HELP sdata_gc_heap_bytes GC heap bytes.\n# TYPE sdata_gc_heap_bytes gauge\n");
        output.Append(culture, $"sdata_gc_heap_bytes {status.GcHeapBytes}\n");
        output.Append("# HELP sdata_gc_committed_bytes GC committed memory in bytes.\n# TYPE sdata_gc_committed_bytes gauge\n");
        output.Append(culture, $"sdata_gc_committed_bytes {GC.GetGCMemoryInfo().TotalCommittedBytes}\n");
        output.Append("# HELP sdata_gc_pause_seconds_total Total time paused for garbage collection in seconds.\n# TYPE sdata_gc_pause_seconds_total counter\n");
        output.Append(culture, $"sdata_gc_pause_seconds_total {GC.GetTotalPauseDuration().TotalSeconds:R}\n");
        output.Append("# HELP sdata_gc_collection_count_total GC collection count since process start.\n# TYPE sdata_gc_collection_count_total counter\n");
        output.Append(culture, $"sdata_gc_collection_count_total{{generation=\"0\"}} {status.Resources.GcCollectionCount0}\n");
        output.Append(culture, $"sdata_gc_collection_count_total{{generation=\"1\"}} {status.Resources.GcCollectionCount1}\n");
        output.Append(culture, $"sdata_gc_collection_count_total{{generation=\"2\"}} {status.Resources.GcCollectionCount2}\n");
        output.Append("# HELP sdata_threads Threads count.\n# TYPE sdata_threads gauge\n");
        output.Append(culture, $"sdata_threads {status.ThreadCount}\n");

        var storage = _storageMetrics.Local;
        if (storage.State is "ok" or "partial" && storage.DuckDbState == "ok" && storage.TrackedMemoryBytes is long trackedBytes)
        {
            output.Append("# HELP sdata_duckdb_tracked_memory_bytes DuckDB tracked memory from the latest successful sample.\n# TYPE sdata_duckdb_tracked_memory_bytes gauge\n");
            output.Append(culture, $"sdata_duckdb_tracked_memory_bytes {trackedBytes}\n");
        }

        if (storage.State is "ok" or "partial" && storage.FileState == "ok" && storage.WalBytes is long walBytes)
        {
            output.Append("# HELP sdata_duckdb_wal_bytes DuckDB WAL size from the latest successful sample.\n# TYPE sdata_duckdb_wal_bytes gauge\n");
            output.Append(culture, $"sdata_duckdb_wal_bytes {walBytes}\n");
        }

        var storePerformance = _storePerformanceMetrics.Snapshot;
        foreach (var histogram in storePerformance.Histograms)
        {
            output.Append(culture, $"# HELP {histogram.Name} Cumulative duration histogram in seconds.\n# TYPE {histogram.Name} histogram\n");
            for (var index = 0; index < histogram.UpperBoundsSeconds.Count; index++)
            {
                var bound = histogram.UpperBoundsSeconds[index];
                var count = histogram.BucketCounts[index];
                if (double.IsPositiveInfinity(bound))
                {
                    output.Append(culture, $"{histogram.Name}_bucket{{le=\"+Inf\"}} {count}\n");
                }
                else
                {
                    output.Append(culture, $"{histogram.Name}_bucket{{le=\"{bound:R}\"}} {count}\n");
                }
            }

            output.Append(culture, $"{histogram.Name}_count {histogram.Count}\n");
            output.Append(culture, $"{histogram.Name}_sum {histogram.SumSeconds:R}\n");
        }

        foreach (var counter in storePerformance.Counters)
        {
            output.Append(culture, $"# HELP {counter.Name} Cumulative Store row or work-item count.\n# TYPE {counter.Name} counter\n");
            output.Append(culture, $"{counter.Name} {counter.Value}\n");
        }

        if (status.Buffer != null)
        {
            foreach (var kind in status.Buffer.Buffered.Keys)
            {
                output.Append(culture, $"sdata_buffer_count{{kind=\"{kind}\"}} {status.Buffer.Buffered[kind]}\n");
                output.Append(culture, $"sdata_ingest_processed_total{{kind=\"{kind}\"}} {status.Buffer.Processed.GetValueOrDefault(kind, 0)}\n");
                output.Append(culture, $"sdata_ingest_dropped_total{{kind=\"{kind}\"}} {status.Buffer.Dropped.GetValueOrDefault(kind, 0)}\n");
            }
        }

        foreach (var (name, count) in status.TodayRows)
        {
            output.Append(culture, $"sdata_today_rows{{domain=\"{name}\"}} {count}\n");
        }

        return output.ToString();
    }

    /// <summary>
    /// 服务状态详情.
    /// </summary>
    /// <param name="cancellationToken">取消.</param>
    /// <returns>状态.</returns>
    [HttpGet("status")]
    [Authorize]
    public async Task<StatusResponse> Status(CancellationToken cancellationToken)
    {
        return await _mediator.Send(new QueryStatusCommand(), cancellationToken);
    }

    /// <summary>消费状态与历史采样，不返回连接配置.</summary>
    [HttpGet("mq-consumption")]
    [Authorize(Roles = "admin")]
    public ValueTask<QueryMqConsumptionResponse> MqConsumption([FromQuery] QueryMqConsumptionCommand command, CancellationToken cancellationToken)
        => _mediator.Send(command, cancellationToken);

    /// <summary>立即重试整个消费实例.</summary>
    [HttpPost("mq-consumption/retry")]
    [Authorize(Roles = "admin")]
    public ValueTask<bool> RetryMq([FromBody] RetryMqConsumerCommand command, CancellationToken cancellationToken)
        => _mediator.Send(command, cancellationToken);

    /// <summary>
    /// 总览页聚合：通道健康 / 今日量 / 存储用量.
    /// </summary>
    /// <param name="cancellationToken">取消.</param>
    /// <returns>总览聚合.</returns>
    [HttpGet("/api/overview/status")]
    [Authorize]
    public async Task<OverviewResponse> Overview(CancellationToken cancellationToken)
    {
        return await _mediator.Send(new QueryOverviewCommand(), cancellationToken);
    }
}
