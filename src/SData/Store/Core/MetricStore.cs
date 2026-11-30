using DuckDB.NET.Data;
using SData.Infra.Configuration;
using SData.Store.Models;
using SData.Store.QueryDsl;

namespace SData.Store;

/// <summary>
/// 指标存储实现.
/// </summary>
public class MetricStore : IMetricStore
{
    // 每种原始标签文本只生成一次归并键。别名表只包含存在多种写法的标签组。
    private const string LabelAliases = """
        label_aliases AS MATERIALIZED (
            SELECT unnest(spellings) AS labels, series_labels
            FROM (
                SELECT list(labels) AS spellings, min(labels) AS series_labels
                FROM (SELECT DISTINCT labels FROM selected)
                GROUP BY coalesce(
                    try(to_json(map_from_entries(list_sort(map_entries(labels::JSON::MAP(VARCHAR, JSON)))))::VARCHAR),
                    labels)
                HAVING count(*) > 1
            )
        )
        """;

    private readonly DuckDbConnectionManager _connectionManager;
    private readonly DuckDbOptions _options;
    private readonly ITableResolver? _tableResolver;

    /// <summary>
    /// Initializes a new instance of the <see cref="MetricStore"/> class.
    /// </summary>
    /// <param name="connectionManager">连接管理器.</param>
    /// <param name="systemOptions">系统配置.</param>
    public MetricStore(DuckDbConnectionManager connectionManager, SystemOptions systemOptions, ITableResolver? tableResolver = null)
    {
        _connectionManager = connectionManager;
        _options = systemOptions.DuckDb;
        _tableResolver = tableResolver;
    }

    /// <inheritdoc/>
    public async Task<IReadOnlyList<string>> ListNamesAsync(CancellationToken cancellationToken = default)
    {
        using var sourceLease = await _connectionManager.ReadSourcesAsync(cancellationToken);
        var now = DateTimeOffset.UtcNow;
        var resolved = _tableResolver == null
            ? new ResolvedTables(_connectionManager.GetManagedTables(TimeTables.MetricsPrefix).TakeLast(7).ToList(), [])
            : await _tableResolver.ResolveAsync(DataDomain.Metrics, now.AddDays(-7), now.AddMinutes(5), cancellationToken: cancellationToken);
        var union = QueryDslCompiler.BuildBranchUnion(resolved, "name");
        if (union.Length == 0)
        {
            return Array.Empty<string>();
        }

        var sql = $"SELECT DISTINCT name FROM ({union}) ORDER BY name";
        var parameters = new[] { new DuckDBParameter("start", LogStore.ToDb(now.AddDays(-7))), new DuckDBParameter("end", LogStore.ToDb(now.AddMinutes(5))) };
        return await _connectionManager.QueryAsync(sql, parameters, async reader =>
        {
            var list = new List<string>();
            while (await reader.ReadAsync(cancellationToken))
            {
                list.Add(reader.GetString(0));
            }

            return (IReadOnlyList<string>)list;
        }, cancellationToken);
    }

    /// <inheritdoc/>
    public async Task<SeriesResponse> QueryRangeAsync(MetricSeriesQuery query, CancellationToken cancellationToken = default)
    {
        using var sourceLease = await _connectionManager.ReadSourcesAsync(cancellationToken);
        var (start, end) = LogStore.NormalizeRange(query.Start, query.End, TimeSpan.FromMinutes(30));
        var spanHours = (end - start).TotalHours;
        if (_tableResolver == null && spanHours > 24 && query.Aggregation is MetricAggregation.Avg or MetricAggregation.Sum or MetricAggregation.Max or MetricAggregation.Min or MetricAggregation.Count)
        {
            // 契约 C6：跨度 > 24h 且聚合可由 rollup 列推导时走汇总表（p95/last 语义 rollup 无法表达，保持原始表）
            return await QueryRollupAsync(query, start, end, cancellationToken);
        }

        var stepSeconds = Math.Clamp(query.StepSeconds, 10, 86400);
        var resolved = _tableResolver == null
            ? new ResolvedTables(_connectionManager.GetDayTables(TimeTables.MetricsPrefix, start, end), [])
            : await _tableResolver.ResolveAsync(DataDomain.Metrics, start, end, cancellationToken: cancellationToken);
        var tables = resolved.LocalTables;
        if (tables.Count == 0 && resolved.ColdFiles.Count == 0 && resolved.ColdParquetGlobs.Count == 0)
        {
            return new SeriesResponse();
        }

        var name = query.Name;
        var parameters = new List<DuckDBParameter>
        {
            new("name", name),
            new("start", LogStore.ToDb(start)),
            new("end", LogStore.ToDb(end)),
            new("stepMs", (long)stepSeconds * 1000),
        };

        var where = new List<string> { "name = $name" };
        AddLabelFilters(query.Labels, parameters, where);

        var union = QueryDslCompiler.BuildBranchUnion(resolved, "name, labels, ts, value");
        var (partial, single, merged) = SeriesAggregations(query.Aggregation);
        // p95 必须使用分桶内的原始值，其他聚合可以先收缩到每种原始标签和时间桶。
        var needsRawSamples = query.Aggregation == MetricAggregation.P95;
        var group = needsRawSamples ? string.Empty : "GROUP BY 1, 2";
        var groupSingle = needsRawSamples ? "GROUP BY labels, bucket" : string.Empty;
        var sql = $$"""
            WITH selected AS MATERIALIZED (
                SELECT coalesce(labels, '{}') AS labels, (epoch_ms(ts) // $stepMs) * $stepMs AS bucket, {{partial}}
                FROM ({{union}})
                WHERE {{string.Join(" AND ", where)}}
                {{group}}
            ), {{LabelAliases}}
            SELECT labels, bucket, CAST({{single}} AS DOUBLE) AS value
            FROM selected ANTI JOIN label_aliases USING (labels)
            {{groupSingle}}
            UNION ALL
            SELECT series_labels, bucket, CAST({{merged}} AS DOUBLE) AS value
            FROM selected INNER JOIN label_aliases USING (labels)
            GROUP BY series_labels, bucket
            ORDER BY bucket
            """;

        return await ReadSeriesAsync(sql, parameters, name, cancellationToken);
    }

    /// <summary>
    /// 长区间查询（跨度 &gt; 24h）：从 metrics_rollup_1h 汇总表聚合；步长下限 1h（rollup 桶粒度）.
    /// </summary>
    /// <param name="query">序列查询.</param>
    /// <param name="start">起.</param>
    /// <param name="end">止.</param>
    /// <param name="cancellationToken">取消.</param>
    /// <returns>序列响应.</returns>
    internal async Task<SeriesResponse> QueryRollupAsync(MetricSeriesQuery query, DateTimeOffset start, DateTimeOffset end, CancellationToken cancellationToken)
    {
        var name = query.Name;
        var stepSeconds = Math.Max(Math.Clamp(query.StepSeconds, 10, 86400), 3600);
        var parameters = new List<DuckDBParameter>
        {
            new("name", name),
            new("start", LogStore.ToDb(start)),
            new("end", LogStore.ToDb(end)),
            new("stepMs", (long)stepSeconds * 1000),
        };

        var where = new List<string> { "name = $name", "bucket_ts >= $start", "bucket_ts < $end" };
        AddLabelFilters(query.Labels, parameters, where);

        var aggregation = query.Aggregation switch
        {
            MetricAggregation.Avg => "(sum(\"sum\") / NULLIF(sum(\"count\"), 0))",
            MetricAggregation.Sum => "sum(\"sum\")",
            MetricAggregation.Max => "max(\"max\")",
            MetricAggregation.Min => "min(\"min\")",
            _ => "sum(\"count\")",
        };

        var sql = $$"""
            WITH selected AS MATERIALIZED (
                SELECT coalesce(labels, '{}') AS labels, (epoch_ms(bucket_ts) // $stepMs) * $stepMs AS bucket, "min", "max", "sum", "count"
                FROM {{TimeTables.Rollup1hTable}}
                WHERE {{string.Join(" AND ", where)}}
            ), {{LabelAliases}}
            SELECT coalesce(series_labels, labels) AS series_key, bucket, CAST({{aggregation}} AS DOUBLE) AS value
            FROM selected LEFT JOIN label_aliases USING (labels)
            GROUP BY series_key, bucket
            ORDER BY bucket
            """;

        return await ReadSeriesAsync(sql, parameters, name, cancellationToken);
    }

    private static (string Partial, string Single, string Merged) SeriesAggregations(MetricAggregation aggregation) => aggregation switch
    {
        MetricAggregation.Sum => ("sum(value) AS subtotal", "subtotal", "sum(subtotal)"),
        MetricAggregation.Count => ("count(value) AS n", "n", "sum(n)"),
        MetricAggregation.Min => ("min(value) AS extreme", "extreme", "min(extreme)"),
        MetricAggregation.Max => ("max(value) AS extreme", "extreme", "max(extreme)"),
        MetricAggregation.Last => ("arg_max(value, ts) AS latest, max(ts) FILTER (WHERE value IS NOT NULL) AS latest_ts", "latest", "arg_max(latest, latest_ts)"),
        MetricAggregation.P95 => ("value", AggExpression(aggregation, "value"), AggExpression(aggregation, "value")),
        _ => ("sum(value) AS subtotal, count(value) AS n", "subtotal / NULLIF(n, 0)", "sum(subtotal) / NULLIF(sum(n), 0)"),
    };

    private static void AddLabelFilters(IReadOnlyDictionary<string, string> requested, List<DuckDBParameter> parameters, List<string> where)
    {
        var labels = requested.Where(label => !string.IsNullOrEmpty(label.Key)).Take(10).ToArray();
        if (labels.Length == 0)
        {
            return;
        }

        if (labels.Any(label => label.Value is null))
        {
            where.Add("FALSE");
            return;
        }

        // 保留前两个条件的短路过滤，其余标签在同一次 JSON 解析中读取。
        var scalarCount = labels.Length >= 4 ? 2 : labels.Length;
        var scalarFilters = new string[scalarCount];
        for (var i = 0; i < scalarCount; i++)
        {
            parameters.Add(new DuckDBParameter($"labelPath{i}", LabelPath(labels[i].Key)));
            parameters.Add(new DuckDBParameter($"labelValue{i}", labels[i].Value));
            scalarFilters[i] = $"json_extract_string(labels, $labelPath{i}) = $labelValue{i}";
        }

        if (scalarCount == labels.Length)
        {
            where.AddRange(scalarFilters);
            return;
        }

        var remaining = labels[scalarCount..];
        parameters.Add(new DuckDBParameter("labelPaths", remaining.Select(label => LabelPath(label.Key)).ToArray()));
        parameters.Add(new DuckDBParameter("labelValues", remaining.Select(label => label.Value).ToArray()));
        where.Add($"CASE WHEN {string.Join(" AND ", scalarFilters)} THEN json_extract_string(labels, $labelPaths::VARCHAR[]) = $labelValues::VARCHAR[] ELSE FALSE END");
    }

    // 数字键用 JSONPath 的对象属性语法，避免 JSON Pointer 把它解释成数组下标。
    private static string LabelPath(string key) => key.All(char.IsAsciiDigit)
        ? $"$.{key}"
        : "/" + key.Replace("~", "~0", StringComparison.Ordinal).Replace("/", "~1", StringComparison.Ordinal);

    private Task<SeriesResponse> ReadSeriesAsync(string sql, IReadOnlyCollection<DuckDBParameter> parameters, string name, CancellationToken cancellationToken)
    {
        return _connectionManager.QueryAsync(sql, parameters, async reader =>
        {
            var response = new SeriesResponse();
            var byLabels = new Dictionary<string, SeriesResponse.Series>(StringComparer.Ordinal);
            while (await reader.ReadAsync(cancellationToken))
            {
                var labelsJson = reader.GetString(0);
                if (!byLabels.TryGetValue(labelsJson, out var series))
                {
                    series = new SeriesResponse.Series { Name = name, LabelsJson = labelsJson };
                    byLabels.Add(labelsJson, series);
                    response.SeriesList.Add(series);
                }

                series.Points.Add(new SeriesPoint
                {
                    TimestampMs = reader.GetInt64(1),
                    Value = reader.IsDBNull(2) ? null : reader.GetDouble(2),
                });
            }

            return response;
        }, cancellationToken);
    }

    internal static string AggExpression(MetricAggregation aggregation, string column)
    {
        return aggregation switch
        {
            MetricAggregation.Avg => $"avg({column})",
            MetricAggregation.Sum => $"sum({column})",
            MetricAggregation.Max => $"max({column})",
            MetricAggregation.Min => $"min({column})",
            MetricAggregation.Count => $"count({column})",
            MetricAggregation.Last => $"arg_max({column}, ts)",
            MetricAggregation.P95 => $"quantile_cont({column}, 0.95)",
            _ => $"avg({column})",
        };
    }
}
