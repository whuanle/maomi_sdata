using System.Data.Common;
using System.Numerics;
using DuckDB.NET.Data;
using SData.Infra.Exceptions;
using SData.Metrics.Promql;
using SData.Settings;
using SData.Store;
using SData.Store.Core;
using SData.Store.QueryDsl;

namespace SData.Metrics.Promql;

/// <summary>
/// PromQL 查询执行（T711）：解析 → 表解析（区间一次 ResolveAsync）→ 翻译 → 参数化执行 → Prometheus 形状序列.
    /// 即时查询取区间末端；范围选择器、rate 及其聚合支持批量分桶.
/// 跨度校验与 QueryDsl 同规则（MaxQueryDays；含冷层放宽至 ColdMaxQueryDays，均为运行参数）.
/// </summary>
public class PromqlExecutor : IPromqlExecutor
{
    private const int RangeBucketsPerBatch = 128;
    private const int RawSeriesCacheLimit = 4096;

    private readonly DuckDbConnectionManager _connectionManager;
    private readonly ITableResolver _tableResolver;
    private readonly ISystemSettingsProvider _settings;

    /// <summary>
    /// Initializes a new instance of the <see cref="PromqlExecutor"/> class.
    /// </summary>
    /// <param name="connectionManager">DuckDB 连接管理器.</param>
    /// <param name="tableResolver">表解析器（C2）.</param>
    /// <param name="settings">系统设置（跨度上限，保存即生效）.</param>
    public PromqlExecutor(DuckDbConnectionManager connectionManager, ITableResolver tableResolver, ISystemSettingsProvider settings)
    {
        _connectionManager = connectionManager;
        _tableResolver = tableResolver;
        _settings = settings;
    }

    /// <inheritdoc/>
    public async Task<PromqlResult> ExecuteAsync(string query, DateTimeOffset from, DateTimeOffset to, TimeSpan? step, CancellationToken cancellationToken = default)
    {
        var node = PromqlParser.Parse(query);
        var sourceFrom = from;
        var sourceTo = to;
        if (FindSelector(node) is { Offset: { } offset } selector && offset != TimeSpan.Zero)
        {
            if (offset.Ticks > Math.Min(from.UtcTicks, to.UtcTicks))
            {
                throw new PromqlParseException(selector.Position, "offset 超出支持的时间范围");
            }

            sourceFrom = from.ToUniversalTime() - offset;
            sourceTo = to.ToUniversalTime() - offset;
        }

        using var sourceLease = await _connectionManager.ReadSourcesAsync(cancellationToken);
        // 用偏移后的采样区间一次解析冷热表，返回点仍使用请求的求值时间。
        var resolved = await _tableResolver.ResolveAsync(DataDomain.Metrics, sourceFrom, sourceTo, cancellationToken: cancellationToken);
        var hasCold = resolved.ColdParquetGlobs.Count > 0 || resolved.ColdFiles.Count > 0;
        var limits = _settings.GetRuntime().DuckDb;
        var maxDays = Math.Max(1, hasCold
            ? Math.Max(limits.MaxQueryDays, limits.ColdMaxQueryDays)
            : limits.MaxQueryDays);
        if ((to - from).TotalDays > maxDays)
        {
            throw BusinessException.Throw(400, $"查询跨度 {(to - from).TotalDays:0.#} 天超过上限 {maxDays} 天");
        }

        var result = new PromqlResult
        {
            ResultType = step == null ? "vector" : "matrix",
        };

        if (step == null)
        {
            // 即时查询：区间整体求值，值点时间 = to - 1ms（区间末端）
            var plan = BuildPlan(node, sourceFrom, sourceTo, resolved);
            if (plan != null)
            {
                var series = await ReadSeriesAsync(plan, cancellationToken);
                var stamp = to.AddMilliseconds(-1);
                foreach (var (metric, value) in series)
                {
                    result.Result.Add(new PromqlSeries { Metric = metric, Value = (stamp, value) });
                }
            }

            return result;
        }

        var safeStep = step.Value <= TimeSpan.Zero ? TimeSpan.FromSeconds(1) : step.Value;
        if (to - from > safeStep
            && sourceFrom.Ticks % TimeSpan.TicksPerMicrosecond == 0 && safeStep.Ticks % TimeSpan.TicksPerMicrosecond == 0
            && SupportsBatchedRange(node, sourceTo))
        {
            await ReadBatchRangeAsync(node, from, to, sourceFrom, safeStep, resolved, result, cancellationToken);
            return result;
        }

        // 无法按存储精度分批的窗口沿用逐桶求值。
        var rateLookback = RateLookback(node);
        var seriesByMetric = new Dictionary<Dictionary<string, string>, PromqlSeries>(MetricLabelSetComparer.Instance);
        for (var bucket = from; bucket < to;)
        {
            var bucketEnd = to - bucket <= safeStep ? to : bucket.Add(safeStep);
            var dataFrom = sourceFrom.Add(bucket - from);
            var dataTo = bucketEnd == to ? sourceTo : sourceFrom.Add(bucketEnd - from);
            bucket = bucketEnd;
            if (rateLookback is { } lookback)
            {
                // 回看起点不早于偏移后的采样起点。SQL 使用左闭右开区间。
                dataFrom = dataTo - sourceFrom < lookback ? sourceFrom : dataTo - lookback;
            }

            var bucketPlan = BuildPlan(node, dataFrom, dataTo, resolved);
            if (bucketPlan == null)
            {
                continue;
            }

            var bucketSeries = await ReadSeriesAsync(bucketPlan, cancellationToken);
            var stamp = bucketEnd.AddMilliseconds(-1);
            foreach (var (metric, value) in bucketSeries)
            {
                AppendRangePoint(result, seriesByMetric, metric, stamp, value);
            }
        }

        return result;
    }

    private static bool SupportsBatchedRange(PromqlNode node, DateTimeOffset sourceTo)
    {
        while (node is PromqlAggregate aggregate)
        {
            if (aggregate is { Operator: "topk" or "bottomk", Param: null or < 0 })
            {
                return false;
            }

            node = aggregate.Argument;
        }

        return node is PromqlVectorSelector
            || (node is PromqlCall { Function: "rate", Argument: PromqlVectorSelector { Range: { } window } }
                && window > TimeSpan.Zero && window.Ticks % TimeSpan.TicksPerMicrosecond == 0
                && sourceTo.Ticks % TimeSpan.TicksPerMicrosecond == 0);
    }

    private async Task ReadBatchRangeAsync(PromqlNode node, DateTimeOffset from, DateTimeOffset to, DateTimeOffset sourceFrom, TimeSpan step, ResolvedTables tables, PromqlResult result, CancellationToken cancellationToken)
    {
        var seriesByMetric = new Dictionary<Dictionary<string, string>, PromqlSeries>(MetricLabelSetComparer.Instance);
        // SQL 返回的原标签在每个桶重复。缓存本次请求已注册的序列。
        var seriesByRawLabels = new Dictionary<(string? Name, string? Labels), PromqlSeries>();
        Dictionary<string, string>? projectedMetricLookup = null;
        // 限制一次 DuckDB 聚合覆盖的桶数，长区间仍按原步长取完所有点。
        var batchTicks = Math.Min(step.Ticks, long.MaxValue / RangeBucketsPerBatch) * RangeBucketsPerBatch;
        for (var batchFrom = from; batchFrom < to;)
        {
            var batchTo = (to - batchFrom).Ticks <= batchTicks ? to : batchFrom.AddTicks(batchTicks);
            var plan = PromqlSqlTranslator.BuildRange(node, sourceFrom,
                sourceFrom.Add(batchFrom - from), sourceFrom.Add(batchTo - from), tables, step);
            if (plan == null)
            {
                return;
            }

            await _connectionManager.QueryAsync(plan.Sql, plan.Parameters, async reader =>
            {
                var lastBucket = -1L;
                var stamp = default(DateTimeOffset);
                while (await reader.ReadAsync(cancellationToken))
                {
                    var bucket = reader.GetInt64(0);
                    if (bucket != lastBucket)
                    {
                        var bucketFrom = batchFrom.AddTicks(bucket * step.Ticks);
                        var bucketTo = batchTo - bucketFrom < step ? batchTo : bucketFrom.Add(step);
                        stamp = bucketTo.AddMilliseconds(-1);
                        lastBucket = bucket;
                    }

                    if (plan.ProjectedLabelNames is { } projectedLabels)
                    {
                        var metric = projectedMetricLookup ?? new Dictionary<string, string>();
                        ReadProjectedLabels(reader, projectedLabels, metric, firstLabelColumn: 1);
                        var projectedSeries = AppendRangePoint(result, seriesByMetric, metric, stamp, ReadValue(reader));
                        if (ReferenceEquals(projectedSeries.Metric, metric))
                        {
                            // 新序列接管字典，此后它也是分组索引的键。
                            projectedMetricLookup = null;
                        }
                        else
                        {
                            metric.Clear();
                            projectedMetricLookup = metric;
                        }

                        continue;
                    }

                    var rawKey = ReadRawSeriesKey(reader, plan.HasMetricName, firstLabelColumn: 1);
                    var sample = ReadValue(reader);
                    if (seriesByRawLabels.TryGetValue(rawKey, out var series))
                    {
                        series.Values.Add((stamp, sample));
                    }
                    else
                    {
                        series = AppendRangePoint(result, seriesByMetric, DecodeRawMetric(rawKey), stamp, sample);
                        if (seriesByRawLabels.Count < RawSeriesCacheLimit)
                        {
                            seriesByRawLabels.Add(rawKey, series);
                        }
                    }
                }

                return 0;
            }, cancellationToken);
            batchFrom = batchTo;
        }
    }

    private static PromqlSeries AppendRangePoint(PromqlResult result, Dictionary<Dictionary<string, string>, PromqlSeries> seriesByMetric, Dictionary<string, string> metric, DateTimeOffset stamp, double value)
    {
        if (!seriesByMetric.TryGetValue(metric, out var existing))
        {
            existing = new PromqlSeries { Metric = metric };
            seriesByMetric.Add(metric, existing);
            result.Result.Add(existing);
        }

        existing.Values.Add((stamp, value));
        return existing;
    }

    private static PromqlSqlPlan? BuildPlan(PromqlNode node, DateTimeOffset from, DateTimeOffset to, ResolvedTables tables)
    {
        return PromqlSqlTranslator.Build(node, from, to, tables);
    }

    private static PromqlVectorSelector? FindSelector(PromqlNode node)
    {
        return node switch
        {
            PromqlVectorSelector selector => selector,
            PromqlCall call => FindSelector(call.Argument),
            PromqlAggregate aggregate => FindSelector(aggregate.Argument),
            _ => null,
        };
    }

    /// <summary>
    /// 提取表达式中 rate 声明的回看窗口（如 rate(x[5m]) → 5m）；无 rate 返回 null.
    /// </summary>
    private static TimeSpan? RateLookback(PromqlNode node)
    {
        return node switch
        {
            PromqlCall { Function: "rate", Argument: PromqlVectorSelector { Range: { } range } } => range,
            PromqlCall call => RateLookback(call.Argument),
            PromqlAggregate aggregate => RateLookback(aggregate.Argument),
            _ => null,
        };
    }

    private async Task<List<(Dictionary<string, string> Metric, double Value)>> ReadSeriesAsync(PromqlSqlPlan plan, CancellationToken cancellationToken)
    {
        var series = new List<(Dictionary<string, string>, double)>();
        await _connectionManager.QueryAsync(plan.Sql, [.. plan.Parameters], async reader =>
        {
            while (await reader.ReadAsync(cancellationToken))
            {
                series.Add(ReadSample(reader, plan));
            }

            return 0;
        }, cancellationToken);
        return series;
    }

    private static (Dictionary<string, string> Metric, double Value) ReadSample(DbDataReader reader, PromqlSqlPlan plan)
    {
        var value = ReadValue(reader);
        if (plan.ProjectedLabelNames is not { } projectedLabels)
        {
            return (DecodeRawMetric(ReadRawSeriesKey(reader, plan.HasMetricName, firstLabelColumn: 0)), value);
        }

        var metric = new Dictionary<string, string>();
        ReadProjectedLabels(reader, projectedLabels, metric, firstLabelColumn: 0);
        return (metric, value);
    }

    private static void ReadProjectedLabels(DbDataReader reader, IReadOnlyList<string> projectedLabels, Dictionary<string, string> metric, int firstLabelColumn)
    {
        // 读取计划中的标签名，保留大小写和与物理列同名的标签。
        for (var i = 0; i < projectedLabels.Count; i++)
        {
            if (reader.GetValue(firstLabelColumn + i) is string labelValue)
            {
                metric[projectedLabels[i]] = labelValue;
            }
        }
    }

    private static double ReadValue(DbDataReader reader)
    {
        // DuckDB 的整数 SUM 可以返回 HUGEINT，驱动将它映射为 BigInteger。
        var value = reader.GetValue(reader.FieldCount - 1);
        return value is BigInteger integer ? (double)integer : Convert.ToDouble(value);
    }

    private static (string? Name, string? Labels) ReadRawSeriesKey(DbDataReader reader, bool hasMetricName, int firstLabelColumn)
    {
        return (hasMetricName ? reader.GetValue(firstLabelColumn) as string : null,
            reader.GetValue(reader.FieldCount - 2) as string);
    }

    private static Dictionary<string, string> DecodeRawMetric((string? Name, string? Labels) raw)
    {
        var metric = new Dictionary<string, string>();
        if (raw.Name != null)
        {
            metric["__name__"] = raw.Name;
        }

        if (raw.Labels != null)
        {
            MergeLabels(metric, raw.Labels);
        }

        return metric;
    }

    private static void MergeLabels(Dictionary<string, string> metric, string labelsJson)
    {
        try
        {
            using var document = System.Text.Json.JsonDocument.Parse(labelsJson);
            if (document.RootElement.ValueKind != System.Text.Json.JsonValueKind.Object)
            {
                return;
            }

            foreach (var property in document.RootElement.EnumerateObject())
            {
                if (property.Value.ValueKind == System.Text.Json.JsonValueKind.String)
                {
                    metric[property.Name] = property.Value.GetString() ?? string.Empty;
                }
            }
        }
        catch (System.Text.Json.JsonException)
        {
            // 非法 labels JSON 忽略标签内容，保留其余列
        }
    }

    private sealed class MetricLabelSetComparer : IEqualityComparer<Dictionary<string, string>>
    {
        public static MetricLabelSetComparer Instance { get; } = new();

        public bool Equals(Dictionary<string, string>? left, Dictionary<string, string>? right)
        {
            if (ReferenceEquals(left, right))
            {
                return true;
            }

            if (left == null || right == null || left.Count != right.Count)
            {
                return false;
            }

            foreach (var (name, value) in left)
            {
                if (!right.TryGetValue(name, out var otherValue) || !string.Equals(value, otherValue, StringComparison.Ordinal))
                {
                    return false;
                }
            }

            return true;
        }

        public int GetHashCode(Dictionary<string, string> labels)
        {
            // 先对每个键值对哈希，再以与枚举顺序无关的方式合并。
            var hash = 0;
            foreach (var (name, value) in labels)
            {
                hash = unchecked(hash + HashCode.Combine(name, value));
            }

            return HashCode.Combine(labels.Count, hash);
        }
    }
}
