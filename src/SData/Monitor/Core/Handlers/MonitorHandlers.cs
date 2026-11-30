using System.Diagnostics;
using Mediator;
using SData.Infra.Configuration;
using SData.Store;
using SData.Settings;
using SData.Store.Core;

namespace SData.Monitor.Handlers;

/// <summary>
/// 服务状态查询处理.
/// </summary>
public class QueryStatusCommandHandler : IRequestHandler<QueryStatusCommand, StatusResponse>
{
    private static readonly (string Prefix, string Name)[] Domains =
    [
        (TimeTables.LogsPrefix, "logs"),
        (TimeTables.TracesPrefix, "traces"),
        (TimeTables.MetricsPrefix, "metrics"),
        (TimeTables.IotPrefix, "iot"),
    ];

    private static readonly string[] DomainPrefixes = Domains.Select(domain => domain.Prefix).ToArray();

    private readonly IIngestBuffer _buffer;
    private readonly IStoreInfo _storeInfo;
    private readonly SystemOptions _systemOptions;
    private readonly ResourceSampler _resources;
    private readonly DuckDbConnectionManager _duckDb;
    private readonly ITuningState _tuning;

    /// <summary>
    /// Initializes a new instance of the <see cref="QueryStatusCommandHandler"/> class.
    /// </summary>
    /// <param name="buffer">接入缓冲.</param>
    /// <param name="storeInfo">存储信息.</param>
    /// <param name="systemOptions">系统配置.</param>
    /// <param name="tuning">自动调参状态.</param>
    public QueryStatusCommandHandler(IIngestBuffer buffer, IStoreInfo storeInfo, SystemOptions systemOptions, ResourceSampler resources, DuckDbConnectionManager duckDb, ITuningState tuning)
    {
        _buffer = buffer;
        _storeInfo = storeInfo;
        _systemOptions = systemOptions;
        _resources = resources;
        _duckDb = duckDb;
        _tuning = tuning;
    }

    /// <inheritdoc/>
    public async ValueTask<StatusResponse> Handle(QueryStatusCommand request, CancellationToken cancellationToken)
    {
        using var process = Process.GetCurrentProcess();
        var response = new StatusResponse
        {
            Resources = _resources.Snapshot,
            UptimeSeconds = (long)(DateTimeOffset.UtcNow - process.StartTime).TotalSeconds,
            ProcessMemoryBytes = process.WorkingSet64,
            GcHeapBytes = GC.GetTotalMemory(false),
            ThreadCount = process.Threads.Count,
            Buffer = _buffer.GetStats(),
        };

        if (request.IncludeDetails)
        {
            response.MqConsumers = SData.Ingest.MqRuntime.Snapshot();
            response.Name = _systemOptions.Name;
            response.Version = typeof(QueryStatusCommandHandler).Assembly.GetName().Version?.ToString() ?? "0.0.0";
            response.Os = System.Runtime.InteropServices.RuntimeInformation.OSDescription;
            response.DuckDbMemoryLimit = _duckDb.EffectiveMemoryLimit;
            response.Tuning = _tuning.Snapshot;
        }

        var tableCounts = request.IncludeDetails ? _storeInfo.CountTablesByPrefix(DomainPrefixes) : null;
        var today = DateTimeOffset.UtcNow;
        var todayTables = new (string Name, string TableName)[Domains.Length];
        for (var i = 0; i < Domains.Length; i++)
        {
            var (prefix, name) = Domains[i];
            todayTables[i] = (name, TimeTables.Name(prefix, today));
            if (tableCounts is not null)
            {
                response.TableCounts[name] = tableCounts[i];
            }
        }

        var todayRows = await _storeInfo.CountTablesAsync(todayTables, cancellationToken);
        foreach (var (name, rows) in todayRows)
        {
            response.TodayRows[name] = rows;
        }

        return response;
    }
}
