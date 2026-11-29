using Mediator;
using SData.Infra.Configuration;
using SData.Ingest;
using SData.Settings;
using SData.Store;
using SData.Store.Core;

namespace SData.Monitor.Handlers;

/// <summary>
/// 总览页聚合处理：通道健康（缓冲统计）/ 今日量（天表行数）/ 存储用量（热层 DuckDB 文件）.
/// </summary>
public class QueryOverviewCommandHandler : IRequestHandler<QueryOverviewCommand, OverviewResponse>
{
    private static readonly string[] DomainPrefixes = OverviewTodayRowsCache.Domains.Select(domain => domain.Prefix).ToArray();

    private readonly IIngestBuffer _buffer;
    private readonly IStoreInfo _storeInfo;
    private readonly SystemOptions _systemOptions;
    private readonly ISystemSettingsProvider _settings;
    private readonly IStorageMetrics _metrics;
    private readonly DuckDbConnectionManager _duckDb;
    private readonly OverviewTodayRowsCache _todayRowsCache;

    /// <summary>
    /// Initializes a new instance of the <see cref="QueryOverviewCommandHandler"/> class.
    /// </summary>
    /// <param name="buffer">接入缓冲.</param>
    /// <param name="storeInfo">存储信息.</param>
    /// <param name="systemOptions">系统配置.</param>
    /// <param name="settings">有效运行配置.</param>
    /// <param name="metrics">后台存储采样.</param>
    /// <param name="duckDb">DuckDB 实际运行状态.</param>
    /// <param name="todayRowsCache">进程共享的总览行数缓存.</param>
    public QueryOverviewCommandHandler(IIngestBuffer buffer, IStoreInfo storeInfo, SystemOptions systemOptions, ISystemSettingsProvider settings, IStorageMetrics metrics, DuckDbConnectionManager duckDb, OverviewTodayRowsCache todayRowsCache)
    {
        _buffer = buffer;
        _storeInfo = storeInfo;
        _systemOptions = systemOptions;
        _settings = settings;
        _metrics = metrics;
        _duckDb = duckDb;
        _todayRowsCache = todayRowsCache;
    }

    /// <inheritdoc/>
    public async ValueTask<OverviewResponse> Handle(QueryOverviewCommand request, CancellationToken cancellationToken)
    {
        var response = new OverviewResponse
        {
            Storage = BuildStorage(),
            LocalResources = _metrics.Local,
            S3Resources = _metrics.S3,
        };

        var configured = _settings.GetMqInstances();
        var runtime = MqRuntime.SnapshotFor(configured.Select(instance => instance.Id).ToHashSet(), includeTopics: false);
        response.MqConsumers = configured.Select(instance =>
        {
            runtime.TryGetValue(instance.Id, out var item);
            return new OverviewMqConsumer
            {
                InstanceId = instance.Id,
                Name = instance.Name,
                Type = instance.Type,
                Enabled = instance.Enabled,
                State = instance.Enabled ? item?.State ?? "unknown" : "disabled",
                PersistedRecords = item?.PersistedRecords ?? 0,
                LastPersistedAt = item?.LastPersistedAt,
                // 原始客户端异常可能含 URI、口令；总览只返回安全提示。
                LastError = string.IsNullOrEmpty(item?.LastError) ? null : "消费出现异常，请联系管理员查看服务日志",
            };
        }).ToList();

        var stats = _buffer.GetStats();
        response.BufferedRecords = stats.TotalBuffered;
        var tableCounts = _storeInfo.CountTablesByPrefix(DomainPrefixes);
        var domains = OverviewTodayRowsCache.Domains;
        for (var i = 0; i < domains.Count; i++)
        {
            var (_, name, statsKey) = domains[i];
            response.TableCounts[name] = tableCounts[i];

            // 缓冲统计键为 IngestKind 枚举小写（log/trace/metric/telemetry/rumevent/rumsession/rumreplay）
            response.Channels.Add(new OverviewChannel
            {
                Name = name,
                Processed = stats.Processed.GetValueOrDefault(statsKey),
                Dropped = stats.Dropped.GetValueOrDefault(statsKey),
                Buffered = stats.Buffered.GetValueOrDefault(statsKey),
            });
        }

        var todayRows = await _todayRowsCache.GetAsync(cancellationToken);
        foreach (var (name, rows) in todayRows)
        {
            response.TodayRows[name] = rows;
        }

        return response;
    }

    private OverviewStorage BuildStorage()
    {
        var s3 = _settings.GetS3();
        var storage = new OverviewStorage
        {
            ColdEnabled = !string.IsNullOrWhiteSpace(s3.Endpoint) && !string.IsNullOrWhiteSpace(s3.Bucket),
            MemoryLimit = _duckDb.EffectiveMemoryLimit,
            HotDbPath = _systemOptions.DuckDb.Path,
        };

        try
        {
            var dbPath = Path.Combine(SData.Infra.AppConst.GetPath(), _systemOptions.DuckDb.Path.Replace('\\', '/'));
            var fileInfo = new FileInfo(dbPath);
            if (fileInfo.Exists)
            {
                storage.HotDbBytes = fileInfo.Length;
            }
        }
        catch (IOException)
        {
            // 文件系统不可达时保持 0，总览聚合不因存储探测失败而整体失败
        }

        return storage;
    }
}
