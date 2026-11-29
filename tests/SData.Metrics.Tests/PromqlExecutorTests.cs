using global::Xunit;
using Microsoft.Extensions.Logging.Abstractions;
using SData.Infra;
using SData.Infra.Configuration;
using SData.Metrics.Promql;
using SData.Settings.Services;
using SData.Store;
using SData.Store.Core;
using SData.Store.QueryDsl;

namespace SData.Metrics.Tests;

/// <summary>
/// PromQL 端到端测试（T711）：DuckDB 写入 metrics 天表 → AST→SQL → Prometheus 形状序列.
/// </summary>
public class PromqlExecutorTests : IDisposable
{
    private readonly string _tempDirectory;
    private readonly DuckDbConnectionManager _connectionManager;
    private readonly PromqlExecutor _executor;

    /// <summary>
    /// Initializes a new instance of the <see cref="PromqlExecutorTests"/> class.
    /// </summary>
    public PromqlExecutorTests()
    {
        _tempDirectory = Path.Combine(Path.GetTempPath(), "sdata-prom-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDirectory);
        AppConst.ContentRoot = _tempDirectory;

        var options = new SystemOptions();
        options.DuckDb.Path = "prom-test.duckdb";
        options.S3 = new S3Options();

        _connectionManager = new DuckDbConnectionManager(options, NullLogger<DuckDbConnectionManager>.Instance);
        _connectionManager.InitializeAsync(threads: 2).GetAwaiter().GetResult();
        var today = DateTimeOffset.UtcNow;
        _connectionManager.EnsureDayTablesAsync(TimeTables.MetricsPrefix, [today, today.AddDays(1)]).GetAwaiter().GetResult();

        var resolver = new LocalOnlyResolver(_connectionManager);
        _executor = new PromqlExecutor(_connectionManager, resolver, SystemSettingsProvider.FileOnly(options));
    }

    /// <summary>
    /// rate(counter[5m])：三样本 (100,200,400) → (max-min)/300s ≈ 1.0/s（任务卡验收表达式）.
    /// </summary>
    [Fact]
    public async Task Rate_EndToEnd_ReturnsPerSecondDelta()
    {
        var now = DateTimeOffset.UtcNow;
        Insert("http_server_requests_total", now.AddSeconds(-300), 100, "{\"service\":\"api\"}");
        Insert("http_server_requests_total", now.AddSeconds(-150), 200, "{\"service\":\"api\"}");
        Insert("http_server_requests_total", now.AddSeconds(-1), 400, "{\"service\":\"api\"}");

        var from = now.AddHours(-1);
        var to = now.AddMinutes(1);
        var result = await _executor.ExecuteAsync("rate(http_server_requests_total[5m])", from, to, null);

        Assert.Equal("vector", result.ResultType);
        var series = Assert.Single(result.Result);
        Assert.Equal("http_server_requests_total", series.Metric["__name__"]);
        Assert.Equal("api", series.Metric["service"]);
        Assert.Equal(1.0, series.Value!.Value.Value, precision: 1); // (400-100)/300 ≈ 1
    }

    /// <summary>
    /// sum by (service)：两序列同 service 求和合并为单序列.
    /// </summary>
    [Fact]
    public async Task SumBy_GroupsByLabel()
    {
        var now = DateTimeOffset.UtcNow;
        Insert("cpu_usage", now, 10, "{\"service\":\"a\",\"host\":\"h1\"}");
        Insert("cpu_usage", now, 20, "{\"service\":\"a\",\"host\":\"h2\"}");
        Insert("cpu_usage", now, 5, "{\"service\":\"b\",\"host\":\"h1\"}");

        var result = await _executor.ExecuteAsync("sum by (service) (cpu_usage)", now.AddMinutes(-5), now.AddMinutes(5), null);

        Assert.Equal(2, result.Result.Count);
        var a = result.Result.Single(x => x.Metric.GetValueOrDefault("service") == "a");
        Assert.Equal(30, a.Value!.Value.Value);
        Assert.False(a.Metric.ContainsKey("__name__")); // 聚合后无指标名
        var b = result.Result.Single(x => x.Metric.GetValueOrDefault("service") == "b");
        Assert.Equal(5, b.Value!.Value.Value);
    }

    /// <summary>
    /// topk 排序截断与 query_range matrix 形状.
    /// </summary>
    [Fact]
    public async Task Topk_And_RangeQuery()
    {
        var now = DateTimeOffset.UtcNow;
        Insert("mem_used", now, 1, "{\"host\":\"h1\"}");
        Insert("mem_used", now, 9, "{\"host\":\"h2\"}");
        Insert("mem_used", now, 5, "{\"host\":\"h3\"}");

        var result = await _executor.ExecuteAsync("topk(2, mem_used)", now.AddMinutes(-1), now.AddMinutes(1), null);
        Assert.Equal(2, result.Result.Count);
        Assert.Equal(9, result.Result[0].Value!.Value.Value);
        Assert.Equal(5, result.Result[1].Value!.Value.Value);

        var range = await _executor.ExecuteAsync("mem_used", now.AddSeconds(-30), now.AddSeconds(30), TimeSpan.FromSeconds(10));
        Assert.Equal("matrix", range.ResultType);
        Assert.Equal(3, range.Result.Count); // 每序列一个 series
        var matrix = range.Result.Single(x => x.Metric.GetValueOrDefault("host") == "h2");
        Assert.Equal(1, matrix.Values.Count); // 数据仅 now 一个时间点，只落一个桶
        Assert.Equal(9, matrix.Values.Last().Value);
    }

    /// <summary>
    /// 非法表达式 → PromqlParseException（Controller 转 Prometheus 风格 error）.
    /// </summary>
    [Fact]
    public async Task InvalidExpression_ThrowsParseError()
    {
        await Assert.ThrowsAsync<PromqlParseException>(
            () => _executor.ExecuteAsync("sum(", DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, null));
    }

    [Theory]
    [InlineData("host=\"\"", 1, 2, 3, 4)]
    [InlineData("host!=\"prod\"", 1, 2, 3, 4, 6, 7, 8, 9, 10, 11, 12)]
    [InlineData("host!=\"\"", 5, 6, 7, 8, 9, 10, 11, 12)]
    [InlineData("host=~\"prod\"", 5)]
    [InlineData("host!~\"prod\"", 1, 2, 3, 4, 6, 7, 8, 9, 10, 11, 12)]
    [InlineData("host=~\"prod|stage\"", 5, 8)]
    [InlineData("host=~\"prod|stage|a|b|c|d|e|f|g\"", 5, 8)]
    [InlineData("host!~\"prod|stage\"", 1, 2, 3, 4, 6, 7, 9, 10, 11, 12)]
    [InlineData("host=~\"|prod|stage\"", 1, 2, 3, 4, 5, 8)]
    [InlineData("host=~\"\"", 1, 2, 3, 4)]
    [InlineData("host=~\"O'Reilly|stage\"", 8)]
    [InlineData("host!~\".*\"")]
    [InlineData("host!~\".+\"", 1, 2, 3, 4)]
    [InlineData("host=~\"prod.canary\"", 6, 10, 12)]
    [InlineData("host=~\"(?-s:prod.canary)\"", 6, 12)]
    [InlineData("host=~\"prod\\\\.canary\"", 12)]
    [InlineData("host=~\"prod|stage\",host!=\"prod\"", 8)]
    public async Task LabelMatchers_UseEmptyAndWholeValueSemantics(string matchers, params int[] expected)
    {
        var now = DateTimeOffset.UtcNow;
        var table = TimeTables.Name(TimeTables.MetricsPrefix, now);
        await _connectionManager.ExecuteWriteAsync($$"""
            INSERT INTO {{table}} (name, ts, value, labels, kind)
            SELECT 'matcher_fixture', $ts, value, labels, 'gauge'
            FROM (VALUES (1, NULL), (2, '{}'), (3, '{"host":null}'), (4, '{"host":""}'),
                         (5, '{"host":"prod"}'), (6, '{"host":"prod-canary"}'), (7, '{"host":"pre-prod"}'),
                         (8, '{"host":"stage"}'), (9, '{"host":"other"}'), (10, '{"host":"prod\ncanary"}'),
                         (11, '{"host":"PROD"}'), (12, '{"host":"prod.canary"}')) AS fixture(value, labels)
            """, [new DuckDB.NET.Data.DuckDBParameter("ts", now.UtcDateTime)]);

        var result = await _executor.ExecuteAsync($"matcher_fixture{{{matchers}}}", now.AddMinutes(-1), now.AddMinutes(1), null);

        Assert.Equal("vector", result.ResultType);
        Assert.Equal(expected.Select(value => (double)value), result.Result.Select(item => item.Value!.Value.Value).Order());
    }

    [Fact]
    public async Task RangeLabelMatchers_ReturnEachNonMatchingValueInItsOwnSeries()
    {
        var now = DateTimeOffset.UtcNow;
        Insert("matcher_fixture", now, 11, "{}");
        Insert("matcher_fixture", now, 22, """{"host":"prod-canary"}""");
        Insert("matcher_fixture", now, 88, """{"host":"prod"}""");
        Insert("matcher_fixture", now.AddMinutes(1), 12, "{}");
        Insert("matcher_fixture", now.AddMinutes(1), 23, """{"host":"prod-canary"}""");

        var result = await _executor.ExecuteAsync("""matcher_fixture{host!~"prod"}""", now.AddSeconds(-1), now.AddSeconds(119), TimeSpan.FromMinutes(1));

        Assert.Equal("matrix", result.ResultType);
        Assert.Equal(2, result.Result.Count);
        Assert.Equal([11d, 12d], Assert.Single(result.Result, item => !item.Metric.ContainsKey("host")).Values.Select(point => point.Value));
        Assert.Equal([22d, 23d], Assert.Single(result.Result, item => item.Metric.GetValueOrDefault("host") == "prod-canary").Values.Select(point => point.Value));
    }

    [Fact]
    public async Task RangeSeries_UseCompleteLabelSetsAndKeepFirstAppearanceOrder()
    {
        var from = DateTimeOffset.UtcNow;
        Insert("series_fixture", from.AddSeconds(1), 1, """{"env":"prod","host":"node"}""");
        Insert("series_fixture", from.AddSeconds(61), 2, """{"host":"node","env":"prod"}""");
        Insert("series_fixture", from.AddSeconds(61), 10, """{"env":"prod","host":"Node"}""");
        Insert("series_fixture", from.AddSeconds(121), 20, """{"host":"node|env=prod"}""");
        Insert("series_fixture", from.AddSeconds(181), 30, """{"host":"node"}""");
        Insert("series_fixture", from.AddSeconds(241), 40, """{"host":"node","env":""}""");

        var result = await _executor.ExecuteAsync("series_fixture", from, from.AddMinutes(5), TimeSpan.FromMinutes(1));

        Assert.Equal("matrix", result.ResultType);
        Assert.Equal(["node", "Node", "node|env=prod", "node", "node"], result.Result.Select(series => series.Metric["host"]));
        Assert.Equal(["prod", "prod", null, null, ""], result.Result.Select(series => series.Metric.GetValueOrDefault("env")));
        Assert.All(result.Result, series => Assert.Equal("series_fixture", series.Metric["__name__"]));
        Assert.Equal(["__name__", "env", "host"], result.Result[0].Metric.Keys);
        Assert.Equal([1d, 2d], result.Result[0].Values.Select(point => point.Value));
        Assert.Equal([10d, 20d, 30d, 40d], result.Result.Skip(1).Select(series => Assert.Single(series.Values).Value));
        Assert.Equal(
            [from.AddMinutes(1).AddMilliseconds(-1), from.AddMinutes(2).AddMilliseconds(-1)],
            result.Result[0].Values.Select(point => point.Time));
        Assert.Equal(
            Enumerable.Range(2, 4).Select(minute => from.AddMinutes(minute).AddMilliseconds(-1)),
            result.Result.Skip(1).Select(series => Assert.Single(series.Values).Time));
    }

    [Fact]
    public async Task LabelMatchers_TreatHistoricalNonObjectsAndInvalidJsonAsAbsent()
    {
        var now = DateTimeOffset.UtcNow;
        Insert("matcher_fixture", now, 1, """["prod"]""");
        Insert("matcher_fixture", now, 2, "invalid-json");
        Insert("matcher_fixture", now, 3, """{"host":"prod"}""");

        var result = await _executor.ExecuteAsync("""matcher_fixture{host=""}""", now.AddMinutes(-1), now.AddMinutes(1), null);

        Assert.Equal([1d, 2d], result.Result.Select(item => item.Value!.Value.Value).Order());
        Assert.All(result.Result, item => Assert.Equal(new KeyValuePair<string, string>("__name__", "matcher_fixture"), Assert.Single(item.Metric)));
    }

    private void Insert(string name, DateTimeOffset ts, double value, string labels)
    {
        var today = TimeTables.Name(TimeTables.MetricsPrefix, ts);
        var sql = $"INSERT INTO {today} (name, ts, value, labels, kind) VALUES ($name, $ts, $value, $labels, 'gauge')";
        _connectionManager.ExecuteWriteAsync(sql,
        [
            new DuckDB.NET.Data.DuckDBParameter("name", name),
            new DuckDB.NET.Data.DuckDBParameter("ts", ts.ToUniversalTime().UtcDateTime),
            new DuckDB.NET.Data.DuckDBParameter("value", value),
            new DuckDB.NET.Data.DuckDBParameter("labels", labels),
        ]).GetAwaiter().GetResult();
    }

    /// <inheritdoc/>
    public void Dispose()
    {
        try
        {
            _connectionManager.DisposeAsync().GetAwaiter().GetResult();
        }
        finally
        {
            try
            {
                Directory.Delete(_tempDirectory, true);
            }
            catch (IOException)
            {
            }
        }
    }

    /// <summary>仅本地天表的桩解析器（PromQL 语义测试不依赖存储基础设施；无冷层、无台账）.</summary>
    private sealed class LocalOnlyResolver(DuckDbConnectionManager manager) : ITableResolver
    {
        public Task<ResolvedTables> ResolveAsync(DataDomain domain, DateTimeOffset from, DateTimeOffset to, string? searchKeyword = null, CancellationToken cancellationToken = default)
        {
            var tables = manager.GetDayTables(TimeTables.MetricsPrefix, from, to);
            return Task.FromResult(new ResolvedTables(tables, Array.Empty<string>()));
        }
    }
}
