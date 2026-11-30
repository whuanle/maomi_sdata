using System.Buffers;
using System.Text;
using DuckDB.NET.Data;
using SData.Metrics.Promql;
using SData.Store;
using SData.Store.QueryDsl;

namespace SData.Metrics.Promql;

/// <summary>
/// PromQL AST → 参数化 SQL 计划（T711；表集合由 ITableResolver 提供，冷层经 read_parquet 合并）.
/// 语义约定：rate = (max-min)/range_seconds；即时选择器取区间末端值（arg_max）；
/// by(keys) 使用指定标签分组；without(keys) 使用其余标签分组.
/// </summary>
public static class PromqlSqlTranslator
{
    private const int MaxLiteralAlternatives = 8;

    // 历史非对象、重复键及无效 JSON 保留原文。DuckDB 按原标签去重后执行关联子查询。
    private const string CanonicalSeriesLabels = """
        coalesce((SELECT try(to_json(map_from_entries(
            list_sort(map_entries(raw.labels::JSON::MAP(VARCHAR, JSON))))))::VARCHAR), raw.labels)
        """;

    // 析取符可分隔字面量。正则元字符或含 NUL 的模式交给 RE2，后者需按字节绑定。
    private static readonly SearchValues<char> RegexLiteralExclusions = SearchValues.Create("\\.^$?*+()[]{}\0");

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

    internal static PromqlSqlPlan? BuildRange(PromqlNode node, DateTimeOffset requestFrom, DateTimeOffset batchFrom, DateTimeOffset batchTo, ResolvedTables tables, TimeSpan step, bool sortBuckets = true)
    {
        return node switch
        {
            PromqlAggregate aggregate => BuildAggregate(aggregate,
                BuildRange(aggregate.Argument, requestFrom, batchFrom, batchTo, tables, step, sortBuckets: false)
                    ?? throw new PromqlParseException(aggregate.Position, "查询区间内无数据表"), byBucket: true, sortBuckets),
            PromqlCall { Function: "rate", Argument: PromqlVectorSelector { Range: { } lookback } selector } =>
                BuildRateRange(selector, requestFrom, batchFrom, batchTo, step, lookback, tables, sortBuckets),
            PromqlVectorSelector selector =>
                BuildSelector(selector, null, batchFrom, batchTo, tables, step.Ticks / TimeSpan.TicksPerMicrosecond, sortBuckets),
            _ => throw new PromqlParseException(node.Position, "表达式不支持批量分桶"),
        };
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
            ), series_fragments AS (
                SELECT * REPLACE ({CanonicalSeriesLabels} AS labels)
                FROM fragments AS raw
            )
            SELECT bucket, name, labels, (max(high) - min(low)) / $range_seconds AS value
            FROM (SELECT unnest(range(first_bucket, end_bucket)) AS bucket, name, labels, low, high FROM series_fragments)
            GROUP BY bucket, name, labels
            {(sortBuckets ? "ORDER BY bucket" : string.Empty)}
            """;
        return new PromqlSqlPlan(sql, parameters, tables) { HasMetricName = true };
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
        string sampleExpr;
        string valueExpr;
        if (rateRange is { } range)
        {
            var seconds = Math.Max(1, (long)range.TotalSeconds);
            parameters.Add(new DuckDBParameter("range_seconds", seconds));
            sampleExpr = "min(value) AS low, max(value) AS high";
            valueExpr = "(max(high) - min(low)) / $range_seconds";
        }
        else
        {
            // 旧 Parquet 可能包含空值。两级聚合都以最近一条非空样本为准。
            sampleExpr = "arg_max(value, ts) AS value, max(ts) FILTER (WHERE value IS NOT NULL) AS sample_time";
            valueExpr = "arg_max(value, sample_time)";
        }

        var bucketProjection = string.Empty;
        var bucketOut = string.Empty;
        var bucketGroup = string.Empty;
        var orderBy = string.Empty;
        if (bucketMicroseconds.HasValue)
        {
            parameters.Add(new DuckDBParameter("bucket_us", bucketMicroseconds.Value));
            bucketProjection = "((epoch_us(ts) - epoch_us($from::TIMESTAMP)) // $bucket_us) AS bucket, ";
            bucketOut = "bucket, ";
            bucketGroup = ", bucket";
            orderBy = sortBuckets ? "ORDER BY bucket" : string.Empty;
        }

        var sql = $"""
            WITH raw_samples AS (
                SELECT {bucketProjection}name, labels, {sampleExpr}
                FROM {sqlTables}
                WHERE {predicate}
                GROUP BY name, labels{bucketGroup}
            )
            SELECT {bucketOut}name, labels, {valueExpr} AS value
            FROM (SELECT * REPLACE ({CanonicalSeriesLabels} AS labels) FROM raw_samples AS raw)
            GROUP BY name, labels{bucketGroup}
            {orderBy}
            """;
        return new PromqlSqlPlan(sql, parameters, tables) { HasMetricName = true };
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

        if (selector.Matchers.Count > 0)
        {
            var useDirectFilter = selector.Matchers.All(IsNonemptyLiteralMatcher)
                || (selector.Matchers.Count == 2
                    && selector.Matchers.Any(matcher => matcher.Operator == "=" && IsNonemptyLiteralMatcher(matcher))
                    && selector.Matchers.Any(matcher => (matcher.Operator is "=~" or "!~")
                        && matcher.Label != "__name__" && matcher.Value.AsSpan().ContainsAny(RegexLiteralExclusions)));
            if (useDirectFilter)
            {
                for (var i = 0; i < selector.Matchers.Count; i++)
                {
                    conditions.Add(BuildDirectLabelCondition(selector.Matchers[i], i, parameters));
                }
            }
            else
            {
                var labels = selector.Matchers.Select(matcher => matcher.Label).ToArray();
                var labelValues = RawLabelValues(labels, hasMetricName: true, parameters, sourceAlias: null);
                var matchers = selector.Matchers.Select((matcher, i) => BuildLabelCondition(matcher, i, parameters, $"matcher_tags[{i + 1}]"));
                conditions.Add($"(SELECT {string.Join(" AND ", matchers)} FROM (SELECT {labelValues} AS matcher_tags) AS matcher_input)");
            }
        }

        return (parameters, string.Join(" AND ", conditions));
    }

    private static bool IsNonemptyLiteralMatcher(PromqlLabelMatcher matcher)
        => (matcher.Operator is "=" or "!=") && matcher.Value.Length > 0 && matcher.Label != "__name__";

    private static string BuildDirectLabelCondition(PromqlLabelMatcher matcher, int index, List<DuckDBParameter> parameters)
    {
        var path = $"label_path{index}";
        var key = $"label_key{index}";
        parameters.Add(new DuckDBParameter(path, $"$.{matcher.Label}"));
        parameters.Add(new DuckDBParameter(key, matcher.Label));
        const string document = "try_cast(labels AS JSON)";
        var tag = $"""
            (CASE WHEN coalesce(len(list_filter(json_keys({document}), lambda key: key = ${key})), 0) <= 1
                  THEN json_extract({document}, ${path})
                  ELSE {LastStringLabel(LabelEntriesReversed(document), $"${key}")}
             END)
            """;
        if (matcher.Operator is "=~" or "!~")
        {
            var decoded = $"CASE WHEN starts_with({tag}::VARCHAR, '\"') THEN json_extract_string({tag}, '$') END";
            return BuildLabelCondition(matcher, index, parameters, decoded);
        }

        var value = BindLabelValue($"label_value{index}", matcher.Value, parameters);
        var comparison = matcher.Operator == "=" ? "=" : "IS DISTINCT FROM";
        var unmatched = matcher.Operator == "=" ? "false" : "true";
        // 无转义的对象必须含有完整字面量才可能相等。命中原文时仍按 JSON 类型和重复键规则比较。
        return $"""
            CASE WHEN contains(labels, '"' || {value}::VARCHAR || '"') OR contains(labels, chr(92))
                 THEN {tag}::VARCHAR {comparison} to_json({value}::VARCHAR)::VARCHAR
                 ELSE {unmatched}
            END
            """;
    }

    private static string BuildLabelCondition(PromqlLabelMatcher matcher, int index, List<DuckDBParameter> parameters, string extracted)
    {
        var label = $"coalesce({extracted}, '')";
        var name = $"label_value{index}";
        var op = matcher.Operator;
        if ((op is "=~" or "!~") && !matcher.Value.AsSpan().ContainsAny(RegexLiteralExclusions))
        {
            var alternatives = matcher.Value.Split('|', MaxLiteralAlternatives + 1);
            if (alternatives.Length == 1)
            {
                op = op == "=~" ? "=" : "!=";
            }
            else if (alternatives.Length <= MaxLiteralAlternatives)
            {
                parameters.Add(new DuckDBParameter(name, alternatives));
                var contains = $"list_contains(${name}::VARCHAR[], {label})";
                return op == "=~" ? contains : $"NOT {contains}";
            }
        }

        var value = BindLabelValue(name, matcher.Value, parameters);
        return op switch
        {
            "=" when matcher.Value.Length > 0 => $"{extracted} = {value}",
            "!=" when matcher.Value.Length > 0 => $"{extracted} IS DISTINCT FROM {value}",
            "=" => $"{label} = {value}",
            "!=" => $"{label} != {value}",
            "=~" => $"regexp_full_match({label}, {value}, 's')",
            "!~" => $"NOT regexp_full_match({label}, {value}, 's')",
            _ => throw new PromqlParseException(0, $"未知标签操作符 {matcher.Operator}"),
        };
    }

    private static string BindLabelValue(string name, string value, List<DuckDBParameter> parameters)
    {
        if (value.AsSpan().Contains('\0'))
        {
            // DuckDB.NET 的 VARCHAR 参数在 NUL 截断，BLOB 保留完整 UTF-8 长度。
            parameters.Add(new DuckDBParameter(name, Encoding.UTF8.GetBytes(value)));
            return $"decode(${name})";
        }

        parameters.Add(new DuckDBParameter(name, value));
        return $"${name}";
    }

    /// <summary>
    /// 聚合层（sum/avg/min/max/count 按组归约；topk/bottomk 排序截断）.
    /// </summary>
    private static PromqlSqlPlan BuildAggregate(PromqlAggregate aggregate, PromqlSqlPlan inner, bool byBucket = false, bool sortBuckets = true)
    {
        if (aggregate.Without)
        {
            return BuildWithoutAggregate(aggregate, inner, byBucket, sortBuckets);
        }

        var parameters = new List<DuckDBParameter>(inner.Parameters);
        if (aggregate.Operator is "topk" or "bottomk")
        {
            var input = inner.ProjectedLabelNames == null ? inner.Sql : PackProjectedLabels(inner, parameters, byBucket);
            var groupKey = aggregate.GroupingLabels is { Count: > 0 } labels
                ? RawLabelValues(labels, inner.HasMetricName, parameters)
                : null;
            return BuildRanking(aggregate, inner, parameters, input, groupKey, byBucket, sortBuckets);
        }

        var projectedLabels = aggregate.GroupingLabels is { Count: > 0 } ? aggregate.GroupingLabels : null;
        string source;
        string[] keys = [];
        if (inner.ProjectedLabelNames is { } innerLabels)
        {
            source = AliasProjectedColumns(inner, "samples", byBucket);
            if (projectedLabels != null)
            {
                var positions = new Dictionary<string, int>(innerLabels.Count, StringComparer.Ordinal);
                for (var i = 0; i < innerLabels.Count; i++)
                {
                    positions.TryAdd(innerLabels[i], i);
                }

                keys = projectedLabels.Select(label => positions.TryGetValue(label, out var position)
                    ? $"samples.tag{position}"
                    : "CAST(NULL AS VARCHAR)").ToArray();
            }
        }
        else
        {
            source = $"({inner.Sql}) AS samples";
            if (projectedLabels != null)
            {
                var groupKey = RawLabelValues(projectedLabels, inner.HasMetricName, parameters, keepJson: true);
                // DuckDB 将相关子查询去相关，同一原标签集合的分组键只需计算一次。
                source = $"(SELECT samples.*, (SELECT {groupKey}) AS group_tags FROM {source}) AS samples";
                keys = Enumerable.Range(1, projectedLabels.Count)
                    .Select(i => $"json_extract_string(samples.group_tags[{i}], '$')").ToArray();
            }
        }

        var groups = new List<string>(keys.Length + 1);
        if (byBucket)
        {
            groups.Add("samples.bucket");
        }

        if (projectedLabels != null && inner.ProjectedLabelNames == null)
        {
            groups.Add("samples.group_tags");
        }
        else
        {
            groups.AddRange(keys);
        }

        var groupClause = groups.Count > 0 ? $"GROUP BY {string.Join(", ", groups)}" : "HAVING count(*) > 0";
        var labelOut = projectedLabels != null ? KeyProjections(projectedLabels, keys) : "NULL AS labels";
        var bucketOut = byBucket ? "samples.bucket, " : string.Empty;
        var orderBy = byBucket && sortBuckets ? "ORDER BY samples.bucket" : string.Empty;
        var outerSql = $"SELECT {bucketOut}{labelOut}, {AggregateValue(aggregate)} AS value FROM {source} {groupClause} {orderBy}";
        return new PromqlSqlPlan(outerSql, parameters, inner.Tables)
        {
            ProjectedLabelNames = projectedLabels,
        };
    }

    private static string RawLabelValues(IReadOnlyList<string> labels, bool hasMetricName, List<DuckDBParameter> parameters, bool keepJson = false, string? sourceAlias = "samples")
    {
        var prefix = sourceAlias == null ? string.Empty : $"{sourceAlias}.";
        var paths = $"label_paths{parameters.Count}";
        var keys = $"label_keys{parameters.Count}";
        parameters.Add(new DuckDBParameter(paths, labels.Select(key => $"$.{key}").ToArray()));
        parameters.Add(new DuckDBParameter(keys, labels.ToArray()));
        var metricNameFallback = string.Empty;
        if (hasMetricName && labels.Contains("__name__", StringComparer.Ordinal))
        {
            var metricName = keepJson ? $"to_json({prefix}name)" : $"{prefix}name";
            metricNameFallback = $"WHEN list_extract(${keys}::VARCHAR[], position) = '__name__' THEN {metricName}";
        }

        var document = $"try_cast({prefix}labels AS JSON)";
        var tags = $"""
            CASE WHEN coalesce(len(json_keys({document})) = list_unique(json_keys({document})), true)
                 THEN json_extract({document}, ${paths}::VARCHAR[])
                 ELSE list_transform([{LabelEntriesReversed(document)}],
                          lambda entries: list_transform(${keys}::VARCHAR[], lambda wanted: {LastStringLabel("entries", "wanted")}))[1]
            END
            """;
        var value = keepJson ? "tag" : "json_extract_string(tag, '$')";
        // json_extract 重新序列化的有效 JSON 中，只有字符串以引号开头。
        // 普通聚合可以在分组后再解码，排名则保留字符串排序。
        return $"""
            list_transform(
                coalesce({tags},
                         list_resize([]::JSON[], len(${paths}::VARCHAR[]))),
                lambda tag, position: CASE WHEN starts_with(tag::VARCHAR, '"') THEN {value}
                                           {metricNameFallback} END
            )
            """;
    }

    private static string LabelEntriesReversed(string document)
        => $"list_reverse(list_zip(json_keys({document}), json_extract({document}, '$.*')))";

    private static string LastStringLabel(string entries, string key)
        // 忽略非字符串，并从末尾取值，与响应层及 without 的重复键规则一致。
        => $"list_extract(list_filter({entries}, lambda member: member[1] = {key} AND starts_with(member[2]::VARCHAR, '\"')), 1)[2]";

    private static PromqlSqlPlan BuildRanking(PromqlAggregate aggregate, PromqlSqlPlan inner, List<DuckDBParameter> parameters, string input, string? groupKey, bool byBucket, bool sortBuckets)
    {
        var limit = $"rank_topn{parameters.Count}";
        parameters.Add(new DuckDBParameter(limit, aggregate.Param ?? 10));
        var direction = aggregate.Operator == "topk" ? "DESC" : "ASC";
        // 将 NaN 置于最后，并用同一个数值键完成排名及输出排序。
        var order = $"(CASE WHEN isnan(samples.value) THEN NULL ELSE samples.value END) {direction} NULLS LAST";
        var bucket = byBucket ? "samples.bucket, " : string.Empty;
        var metricName = inner.HasMetricName ? "samples.name, " : string.Empty;
        var columns = $"{bucket}{metricName}samples.labels, samples.value";
        string sql;
        if (!byBucket && groupKey == null)
        {
            sql = $"SELECT {columns} FROM ({input}) AS samples ORDER BY {order} LIMIT ${limit}";
        }
        else
        {
            var partition = "samples.bucket";
            if (groupKey != null)
            {
                input = $"SELECT samples.*, {groupKey} AS rank_group FROM ({input}) AS samples";
                partition = $"{bucket}samples.rank_group";
            }

            var orderBy = !byBucket || sortBuckets ? $"ORDER BY {partition}, {order}" : string.Empty;
            sql = $"""
                SELECT {columns}
                FROM ({input}) AS samples
                QUALIFY row_number() OVER (PARTITION BY {partition} ORDER BY {order}) <= ${limit}
                {orderBy}
                """;
        }

        return new PromqlSqlPlan(sql, parameters, inner.Tables) { HasMetricName = inner.HasMetricName };
    }

    private static PromqlSqlPlan BuildWithoutAggregate(PromqlAggregate aggregate, PromqlSqlPlan inner, bool byBucket, bool sortBuckets)
    {
        var parameters = new List<DuckDBParameter>(inner.Parameters);
        var excludeParameter = $"without_keys{parameters.Count}";
        var excluded = (aggregate.GroupingLabels ?? []).Append("__name__").ToArray();
        parameters.Add(new DuckDBParameter(excludeParameter, excluded));
        var input = inner.ProjectedLabelNames == null ? inner.Sql : PackProjectedLabels(inner, parameters, byBucket);

        // DuckDB 按标签文本去相关。排序后，属性顺序不影响分组。
        var groupedInput = $"""
            SELECT original.*, coalesce((
                    SELECT to_json(map_from_entries(list(struct_pack(key := label_key, value := label_value) ORDER BY label_key)))::VARCHAR
                    FROM (
                        SELECT properties.key AS label_key,
                               arg_max(json_extract_string(properties.value, '$'), properties.id) AS label_value
                        FROM json_each(try_cast(original.labels AS JSON)) AS properties
                        WHERE json_type(try_cast(original.labels AS JSON)) = 'OBJECT'
                          AND properties.type = 'VARCHAR'
                          AND NOT list_contains(${excludeParameter}::VARCHAR[], properties.key)
                        GROUP BY properties.key
                    ) AS remaining
                ), json_object()::VARCHAR) AS group_labels
            FROM ({input}) AS original
            """;
        var bucket = byBucket ? "samples.bucket, " : string.Empty;
        var group = $"{bucket}samples.group_labels";
        if (aggregate.Operator is "topk" or "bottomk")
        {
            return BuildRanking(aggregate, inner, parameters, groupedInput, "samples.group_labels", byBucket, sortBuckets);
        }

        var orderBy = byBucket && sortBuckets ? "ORDER BY samples.bucket" : string.Empty;
        var reduction = $"""
            SELECT {bucket}samples.group_labels AS labels, {AggregateValue(aggregate)} AS value
            FROM ({groupedInput}) AS samples
            GROUP BY {group}
            {orderBy}
            """;
        return new PromqlSqlPlan(reduction, parameters, inner.Tables);
    }

    private static string PackProjectedLabels(PromqlSqlPlan inner, List<DuckDBParameter> parameters, bool byBucket)
    {
        var arguments = new List<string>();
        var labels = inner.ProjectedLabelNames!;
        for (var i = 0; i < labels.Count; i++)
        {
            var key = $"packed_label{parameters.Count}";
            parameters.Add(new DuckDBParameter(key, labels[i]));
            arguments.Add($"${key}, projected.tag{i}");
        }

        var bucket = byBucket ? "projected.bucket, " : string.Empty;
        return $"SELECT {bucket}json_object({string.Join(", ", arguments)})::VARCHAR AS labels, projected.value FROM {AliasProjectedColumns(inner, "projected", byBucket)}";
    }

    private static string AliasProjectedColumns(PromqlSqlPlan inner, string alias, bool byBucket)
    {
        // 按列序号命名，使用户标签与 SQL 列名及大小写变体彼此独立。
        var labels = Enumerable.Range(0, inner.ProjectedLabelNames!.Count).Select(i => $"tag{i}");
        var bucket = byBucket ? "bucket, " : string.Empty;
        return $"({inner.Sql}) AS {alias}({bucket}{string.Join(", ", labels)}, value)";
    }

    private static string AggregateValue(PromqlAggregate aggregate)
    {
        return aggregate.Operator switch
        {
            "sum" => "sum(samples.value)",
            "avg" => "avg(samples.value)",
            "min" => "min(samples.value)",
            "max" => "max(samples.value)",
            "count" => "count(samples.value)",
            _ => throw new PromqlParseException(aggregate.Position, $"未知聚合 {aggregate.Operator}"),
        };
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
    internal IReadOnlyList<string>? ProjectedLabelNames { get; init; }

    internal bool HasMetricName { get; init; }
}
