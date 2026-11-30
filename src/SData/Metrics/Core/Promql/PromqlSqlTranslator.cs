using System.Buffers;
using DuckDB.NET.Data;
using SData.Metrics.Promql;
using SData.Store;
using SData.Store.QueryDsl;

namespace SData.Metrics.Promql;

/// <summary>
/// PromQL AST → 参数化 SQL 计划（T711；表集合由 ITableResolver 提供，冷层经 read_parquet 合并）.
/// 语义约定：rate = (max-min)/range_seconds；即时选择器取区间末端值（arg_max）；
/// by(keys) 按 JSON 标签分组；without 降级为按序列全标签分组（已知限制，见 docs/metrics/bdd.md）.
/// </summary>
public static class PromqlSqlTranslator
{
    private const int MaxLiteralAlternatives = 8;

    // 析取符可分隔字面量，其他正则元字符由 RE2 处理。
    private static readonly SearchValues<char> RegexSyntax = SearchValues.Create(@"\.^$?*+()[]{}");

    /// <summary>
    /// 由 AST 生成完整查询计划（调用层：Call→内层+rate 语义；Aggregate→内层+聚合层）.
    /// </summary>
    /// <param name="node">AST 根.</param>
    /// <param name="from">起始（含）.</param>
    /// <param name="to">结束（不含）.</param>
    /// <param name="tables">表集合.</param>
    /// <returns>计划；无数据源返回 null.</returns>
    public static PromqlSqlPlan? Build(PromqlNode node, DateTimeOffset from, DateTimeOffset to, ResolvedTables tables)
    {
        return node switch
        {
            PromqlVectorSelector selector => BuildSelector(selector, null, from, to, tables),
            PromqlCall call => call.Function switch
            {
                "rate" => BuildSelector(AsSelector(call.Argument), TimeSpan.FromSeconds(Math.Max(1, (long)(AsSelector(call.Argument).Range?.TotalSeconds ?? 0))), from, to, tables),
                _ => throw new PromqlParseException(call.Position, $"暂不支持的函数 {call.Function}"),
            },
            PromqlAggregate aggregate => BuildAggregate(aggregate, Build(aggregate.Argument, from, to, tables) ?? throw new PromqlParseException(aggregate.Position, "查询区间内无数据表")),
            PromqlNumber number => throw new PromqlParseException(number.Position, "独立数字查询暂不支持（作为聚合参数使用）"),
            _ => throw new PromqlParseException(0, "不支持的表达式"),
        };
    }

    internal static PromqlSqlPlan? BuildRange(PromqlNode node, DateTimeOffset requestFrom, DateTimeOffset batchFrom, DateTimeOffset batchTo, ResolvedTables tables, TimeSpan step)
    {
        var aggregate = node as PromqlAggregate;
        var input = aggregate?.Argument ?? node;
        var inner = input is PromqlCall { Argument: PromqlVectorSelector { Range: { } lookback } rateSelector }
            ? BuildRateRange(rateSelector, requestFrom, batchFrom, batchTo, step, lookback, tables, sortBuckets: aggregate == null)
            : BuildSelector((PromqlVectorSelector)input, null, batchFrom, batchTo, tables, step.Ticks / TimeSpan.TicksPerMicrosecond, sortBuckets: aggregate == null);
        return aggregate == null
            ? inner
            : BuildAggregate(aggregate, inner ?? throw new PromqlParseException(aggregate.Position, "查询区间内无数据表"), byBucket: true);
    }

    private static PromqlSqlPlan? BuildRateRange(PromqlVectorSelector selector, DateTimeOffset requestFrom, DateTimeOffset batchFrom, DateTimeOffset batchTo, TimeSpan step, TimeSpan lookback, ResolvedTables tables, bool sortBuckets)
    {
        var sqlTables = BuildTableUnion(tables);
        if (sqlTables.Length == 0)
        {
            return null;
        }

        var span = batchTo - batchFrom;
        var firstEnd = span < step ? batchTo : batchFrom.Add(step);
        var scanFrom = firstEnd - requestFrom < lookback ? requestFrom : firstEnd - lookback;
        var lastFrom = batchTo - requestFrom < lookback ? requestFrom : batchTo - lookback;
        var (parameters, predicate) = BuildSelectorFilter(selector, scanFrom, batchTo);
        parameters.AddRange([
            new("anchor", ToDbTime(batchFrom)),
            new("step_us", step.Ticks / TimeSpan.TicksPerMicrosecond),
            new("lookback_us", lookback.Ticks / TimeSpan.TicksPerMicrosecond),
            new("full_buckets", span.Ticks / step.Ticks),
            new("has_partial", span.Ticks % step.Ticks != 0),
            new("last_from", ToDbTime(lastFrom)),
            new("range_seconds", Math.Max(1, (long)lookback.TotalSeconds)),
        ]);

        // 结束时间 e 满足 ts < e <= ts + lookback。先合并覆盖相同桶号范围的样本，再展开区间。
        var sql = $"""
            WITH membership AS (
                SELECT name, labels, value,
                    greatest(0, (epoch_us(ts) - epoch_us($anchor::TIMESTAMP)) // $step_us) AS first_bucket,
                    CASE WHEN $has_partial AND ts >= $last_from THEN $full_buckets + 1
                         ELSE least($full_buckets, (epoch_us(ts) - epoch_us($anchor::TIMESTAMP) + $lookback_us) // $step_us)
                    END AS end_bucket
                FROM {sqlTables}
                WHERE {predicate}
            ), fragments AS (
                SELECT name, labels, first_bucket, end_bucket, min(value) AS low, max(value) AS high
                FROM membership
                WHERE first_bucket < end_bucket
                GROUP BY name, labels, first_bucket, end_bucket
            )
            SELECT bucket, name, labels, (max(high) - min(low)) / $range_seconds AS value
            FROM (SELECT unnest(range(first_bucket, end_bucket)) AS bucket, name, labels, low, high FROM fragments)
            GROUP BY bucket, name, labels
            {(sortBuckets ? "ORDER BY bucket" : string.Empty)}
            """;
        return new PromqlSqlPlan(sql, parameters, tables);
    }

    /// <summary>
    /// 选择器输出每个序列的值，范围批次另外输出所在的时间桶.
    /// </summary>
    private static PromqlSqlPlan? BuildSelector(PromqlVectorSelector selector, TimeSpan? rateRange, DateTimeOffset from, DateTimeOffset to, ResolvedTables tables, long? bucketMicroseconds = null, bool sortBuckets = true)
    {
        var sqlTables = BuildTableUnion(tables);
        if (sqlTables.Length == 0)
        {
            return null;
        }

        var (parameters, predicate) = BuildSelectorFilter(selector, from, to);
        string valueExpr;
        if (rateRange is { } range)
        {
            var seconds = Math.Max(1, (long)range.TotalSeconds);
            parameters.Add(new DuckDBParameter("range_seconds", seconds));
            valueExpr = "(max(value) - min(value)) / $range_seconds";
        }
        else
        {
            valueExpr = "arg_max(value, ts)";
        }

        var bucketProjection = string.Empty;
        var bucketGroup = string.Empty;
        var orderBy = string.Empty;
        if (bucketMicroseconds.HasValue)
        {
            parameters.Add(new DuckDBParameter("bucket_us", bucketMicroseconds.Value));
            bucketProjection = "((epoch_us(ts) - epoch_us($from::TIMESTAMP)) // $bucket_us) AS bucket, ";
            bucketGroup = ", bucket";
            orderBy = sortBuckets ? "ORDER BY bucket" : string.Empty;
        }

        var sql = $"""
            SELECT {bucketProjection}name, labels, {valueExpr} AS value
            FROM {sqlTables}
            WHERE {predicate}
            GROUP BY name, labels{bucketGroup}
            {orderBy}
            """;
        return new PromqlSqlPlan(sql, parameters, tables);
    }

    private static (List<DuckDBParameter> Parameters, string Predicate) BuildSelectorFilter(PromqlVectorSelector selector, DateTimeOffset from, DateTimeOffset to)
    {
        var parameters = new List<DuckDBParameter> { new("from", ToDbTime(from)), new("to", ToDbTime(to)) };
        var conditions = new List<string> { "ts >= $from", "ts < $to" };
        if (!string.IsNullOrEmpty(selector.MetricName))
        {
            parameters.Add(new DuckDBParameter("metric_name", selector.MetricName));
            conditions.Add("name = $metric_name");
        }

        for (var i = 0; i < selector.Matchers.Count; i++)
        {
            conditions.Add(BuildLabelCondition(selector.Matchers[i], i, parameters));
        }

        return (parameters, string.Join(" AND ", conditions));
    }

    private static string BuildLabelCondition(PromqlLabelMatcher matcher, int index, List<DuckDBParameter> parameters)
    {
        parameters.Add(new DuckDBParameter($"label_path{index}", $"$.{matcher.Label}"));
        var extracted = $"try(json_extract_string(labels, $label_path{index}))";
        var label = $"coalesce({extracted}, '')";
        var value = $"label_value{index}";
        var op = matcher.Operator;
        if ((op is "=~" or "!~") && !matcher.Value.AsSpan().ContainsAny(RegexSyntax))
        {
            var alternatives = matcher.Value.Split('|', MaxLiteralAlternatives + 1);
            if (alternatives.Length == 1)
            {
                op = op == "=~" ? "=" : "!=";
            }
            else if (alternatives.Length <= MaxLiteralAlternatives)
            {
                parameters.Add(new DuckDBParameter(value, alternatives));
                var contains = $"list_contains(${value}::VARCHAR[], {label})";
                return op == "=~" ? contains : $"NOT {contains}";
            }
        }

        parameters.Add(new DuckDBParameter(value, matcher.Value));
        return op switch
        {
            "=" when matcher.Value.Length > 0 => $"{extracted} = ${value}",
            "!=" when matcher.Value.Length > 0 => $"{extracted} IS DISTINCT FROM ${value}",
            "=" => $"{label} = ${value}",
            "!=" => $"{label} != ${value}",
            "=~" => $"regexp_full_match({label}, ${value}, 's')",
            "!~" => $"NOT regexp_full_match({label}, ${value}, 's')",
            _ => throw new PromqlParseException(0, $"未知标签操作符 {matcher.Operator}"),
        };
    }

    /// <summary>
    /// 聚合层（sum/avg/min/max/count 单行；topk/bottomk 排序截断；by 分组）.
    /// </summary>
    private static PromqlSqlPlan BuildAggregate(PromqlAggregate aggregate, PromqlSqlPlan inner, bool byBucket = false)
    {
        var parameters = new List<DuckDBParameter>(inner.Parameters);
        var op = aggregate.Operator;
        var projectsLabels = aggregate.GroupingLabels is { Count: > 0 } && !aggregate.Without;

        var keys = projectsLabels
            ? aggregate.GroupingLabels!.Select((label, i) =>
            {
                parameters.Add(new DuckDBParameter($"group_path{i}", $"$.{label}"));
                return $"json_extract_string(labels, $group_path{i})";
            }).ToArray()
            : [];

        string outerSql;
        if (op is "topk" or "bottomk")
        {
            parameters.Add(new DuckDBParameter("topn", aggregate.Param ?? 10));
            var direction = op == "topk" ? "DESC" : "ASC";
            var keyOut = projectsLabels
                ? KeyProjections(aggregate.GroupingLabels!, keys)
                : "ranked.labels";
            // 按源样本值排序，避免按投影出的同名 value 标签排序。
            outerSql = byBucket
                ? $"""
                    SELECT ranked.bucket, {keyOut}, ranked.value
                    FROM (
                        SELECT bucket, labels, value FROM ({inner.Sql})
                        QUALIFY row_number() OVER (PARTITION BY bucket ORDER BY value {direction}) <= $topn
                    ) AS ranked
                    ORDER BY ranked.bucket, ranked.value {direction}
                    """
                : $"SELECT {keyOut}, ranked.value FROM ({inner.Sql}) AS ranked ORDER BY ranked.value {direction} LIMIT $topn";
        }
        else
        {
            var func = op switch
            {
                "sum" => "sum(samples.value)",
                "avg" => "avg(samples.value)",
                "min" => "min(samples.value)",
                "max" => "max(samples.value)",
                "count" => "count(samples.value)",
                _ => throw new PromqlParseException(aggregate.Position, $"未知聚合 {op}"),
            };
            // without 沿用原标签分组。无分组参数时合并全部序列，并跳过空输入。
            var groups = new List<string>(keys.Length + 1);
            if (byBucket)
            {
                groups.Add("samples.bucket");
            }

            groups.AddRange(keys);
            if (aggregate.Without)
            {
                groups.Add("samples.labels");
            }

            var groupClause = groups.Count > 0 ? $"GROUP BY {string.Join(", ", groups)}" : "HAVING count(*) > 0";
            var labelOut = projectsLabels ? KeyProjections(aggregate.GroupingLabels!, keys) : "NULL AS labels";
            var bucketOut = byBucket ? "samples.bucket, " : string.Empty;
            var orderBy = byBucket ? "ORDER BY samples.bucket" : string.Empty;
            outerSql = $"SELECT {bucketOut}{labelOut}, {func} AS value FROM ({inner.Sql}) AS samples {groupClause} {orderBy}";
        }

        return new PromqlSqlPlan(outerSql, parameters, inner.Tables) { ProjectsLabels = projectsLabels };
    }

    /// <summary>
    /// DateTimeOffset → DuckDB TIMESTAMP（UTC）.
    /// </summary>
    private static DateTime ToDbTime(DateTimeOffset time)
    {
        return time.ToUniversalTime().UtcDateTime;
    }

    /// <summary>
    /// 分组键投影（json_extract 表达式 AS 原标签名，输出列名即标签名）.
    /// </summary>
    private static string KeyProjections(IReadOnlyList<string> labels, string[] keys)
    {
        return string.Join(", ", labels.Select((label, i) => $"{keys[i]} AS \"{label}\""));
    }

    /// <summary>
    /// 表集合 → FROM 子查询（本地 UNION ALL + 冷层 read_parquet；配置值单引号转义）.
    /// </summary>
    private static string BuildTableUnion(ResolvedTables tables)
    {
        var parts = new List<string>();
        if (tables.LocalTables.Count > 0)
        {
            parts.Add(string.Join(" UNION ALL ", tables.LocalTables.Select(t => $"SELECT name, labels, ts, value FROM {t}")));
        }

        foreach (var glob in tables.ColdParquetGlobs)
        {
            parts.Add($"SELECT name, labels, ts, value FROM read_parquet('{glob.Replace("'", "''")}', union_by_name=true)");
        }

        if (tables.ColdFiles.Count > 0)
        {
            // 台账驱动的逐日精确路径：列表形式合入单分支（与 Glob 兜底互斥）
            var files = string.Join(", ", tables.ColdFiles.Select(file => $"'{file.Replace("'", "''")}'"));
            parts.Add($"SELECT name, labels, ts, value FROM read_parquet([{files}], union_by_name=true)");
        }

        return parts.Count == 0 ? string.Empty : $"({string.Join(" UNION ALL ", parts)})";
    }

    private static PromqlVectorSelector AsSelector(PromqlNode node)
    {
        return node as PromqlVectorSelector
            ?? throw new PromqlParseException(node.Position, "rate 的参数必须是向量选择器（metric{labels}[range]）");
    }
}

/// <summary>
/// SQL 计划（Sql + 参数 + 表集合）.
/// </summary>
public sealed record PromqlSqlPlan(string Sql, IReadOnlyList<DuckDBParameter> Parameters, ResolvedTables Tables)
{
    /// <summary>
    /// 聚合结果返回单独的标签列，列名使用查询指定的标签名.
    /// </summary>
    internal bool ProjectsLabels { get; init; }
}
