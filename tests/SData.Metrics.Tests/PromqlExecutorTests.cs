using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using global::Xunit;
using DuckDB.NET.Data;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using SData.Infra;
using SData.Infra.Api.Conventions;
using SData.Infra.Configuration;
using SData.Metrics.Api.Controllers;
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
    [InlineData("250ms", 0)]
    [InlineData("0.25", 0)]
    [InlineData("250ms", 7891)]
    public async Task QueryRange_HttpKeepsSubsecondPointsDistinct(string step, int offsetTicks)
    {
        var start = new DateTimeOffset(DateTime.UtcNow.Date.AddHours(12), TimeSpan.Zero);
        Insert("wire_metric", start.AddMilliseconds(20), 1.25, """{"Host":"a"}""");
        Insert("wire_metric", start.AddMilliseconds(280), -2.5, """{"Host":"a"}""");
        Insert("wire_metric", start.AddMilliseconds(520), 3.75, """{"Host":"a"}""");
        var from = start.ToUnixTimeSeconds() + offsetTicks / (decimal)TimeSpan.TicksPerSecond;
        var url = FormattableString.Invariant($"/api/v1/query_range?query=wire_metric&start={from}&end={from + 0.7m}&step={step}");

        var response = await QueryHttpAsync(url);

        Assert.Equal("success", response.GetProperty("status").GetString());
        var data = response.GetProperty("data");
        Assert.Equal("matrix", data.GetProperty("resultType").GetString());
        var series = Assert.Single(data.GetProperty("result").EnumerateArray());
        Assert.Equal("a", series.GetProperty("metric").GetProperty("Host").GetString());
        var points = series.GetProperty("values").EnumerateArray().ToArray();
        Assert.Equal([from + 0.249m, from + 0.499m, from + 0.699m], points.Select(point => point[0].GetDecimal()));
        Assert.Equal(["1.25", "-2.5", "3.75"], points.Select(point => point[1].GetString()));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Query_HttpPreservesFractionalUnixSecondsAndStringValue(bool unixSeconds)
    {
        var start = new DateTimeOffset(DateTime.UtcNow.Date.AddHours(12), TimeSpan.Zero);
        Insert("wire_instant", start.AddMilliseconds(100), 794.625, "{}");
        var requested = unixSeconds
            ? FormattableString.Invariant($"{start.ToUnixTimeSeconds() + 0.4567891m}")
            : Uri.EscapeDataString(start.AddTicks(4_567_891).ToString("O", CultureInfo.InvariantCulture));

        var response = await QueryHttpAsync($"/api/v1/query?query=wire_instant&time={requested}");

        Assert.Equal("success", response.GetProperty("status").GetString());
        var data = response.GetProperty("data");
        Assert.Equal("vector", data.GetProperty("resultType").GetString());
        var series = Assert.Single(data.GetProperty("result").EnumerateArray());
        Assert.Equal("wire_instant", series.GetProperty("metric").GetProperty("__name__").GetString());
        var point = series.GetProperty("value");
        Assert.Equal(start.ToUnixTimeSeconds() + 0.4557891m, point[0].GetDecimal());
        Assert.Equal("794.625", point[1].GetString());
    }

    [Theory]
    [InlineData("query?query=wire_metric&time=invalid-date")]
    [InlineData("query?query=wire_metric&time=253402300800")]
    [InlineData("query_range?query=wire_metric&start=1736899200&end=253402300800&step=1")]
    public async Task Query_HttpRejectsInvalidTimesAsBadData(string path)
    {
        var response = await QueryHttpAsync($"/api/v1/{path}");

        Assert.Equal("error", response.GetProperty("status").GetString());
        Assert.Equal("bad_data", response.GetProperty("errorType").GetString());
    }

    private async Task<JsonElement> QueryHttpAsync(string url)
    {
        var builder = WebApplication.CreateBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Services.AddSingleton<IPromqlExecutor>(_executor);
        builder.Services.AddControllers(options => options.Conventions.Add(new ApiRouteConvention("api")))
            .AddApplicationPart(typeof(PromController).Assembly)
            .AddJsonOptions(options => options.JsonSerializerOptions.DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull);
        await using var app = builder.Build();
        app.MapControllers().AllowAnonymous();
        await app.StartAsync();
        using var client = new HttpClient
        {
            BaseAddress = new Uri(app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single()),
        };
        using var response = await client.GetAsync(new Uri(url, UriKind.Relative));
        response.EnsureSuccessStatusCode();
        await using var json = await response.Content.ReadAsStreamAsync();
        using var document = await JsonDocument.ParseAsync(json);
        return document.RootElement.Clone();
    }

    [Theory]
    [InlineData("1e400")]
    [InlineData("922337203685477.5808ms")]
    [InlineData("100000000000w")]
    [InlineData("NaN")]
    [InlineData("Infinity")]
    public async Task DurationBoundaries_InvalidStepReturnsBadDataWithoutQueryingDuckDb(string step)
    {
        var controller = new PromController(_executor);
        var from = new DateTimeOffset(DateTime.UtcNow.Date.AddHours(12), TimeSpan.Zero);
        var to = from.AddSeconds(2);
        var before = QueryCount();

        var result = await controller.QueryRange("duration_fixture", UnixTime(from), UnixTime(to), step, CancellationToken.None);

        var response = JsonSerializer.SerializeToElement(Assert.IsType<OkObjectResult>(result).Value);
        Assert.Equal("error", response.GetProperty("status").GetString());
        Assert.Equal("bad_data", response.GetProperty("errorType").GetString());
        Assert.Contains("step", response.GetProperty("error").GetString(), StringComparison.Ordinal);
        Assert.Equal(before, QueryCount());
    }

    [Theory]
    [InlineData("duration_fixture offset 1e400s", false)]
    [InlineData("rate(duration_fixture[1e30w])", true)]
    public async Task DurationBoundaries_InvalidExpressionDurationReturnsBadData(string expression, bool range)
    {
        var controller = new PromController(_executor);
        var from = new DateTimeOffset(DateTime.UtcNow.Date.AddHours(12), TimeSpan.Zero);
        var to = from.AddSeconds(2);
        var before = QueryCount();

        var result = range
            ? await controller.QueryRange(expression, UnixTime(from), UnixTime(to), "1s", CancellationToken.None)
            : await controller.Query(expression, UnixTime(to), CancellationToken.None);

        var response = JsonSerializer.SerializeToElement(Assert.IsType<OkObjectResult>(result).Value);
        Assert.Equal("error", response.GetProperty("status").GetString());
        Assert.Equal("bad_data", response.GetProperty("errorType").GetString());
        Assert.Contains("时长", response.GetProperty("error").GetString(), StringComparison.Ordinal);
        Assert.Equal(before, QueryCount());
    }

    [Fact]
    public async Task DurationBoundaries_MaximumStepUsesRequestEndForTheOnlyBucket()
    {
        var controller = new PromController(_executor);
        var from = new DateTimeOffset(DateTime.UtcNow.Date.AddHours(12), TimeSpan.Zero);
        var to = from.AddSeconds(2);
        Insert("duration_fixture", from, 2d, "{}");
        Insert("duration_fixture", from.AddSeconds(1), 5d, "{}");
        Insert("duration_fixture", to, 100d, "{}");
        var before = QueryCount();

        var result = await controller.QueryRange(
            "duration_fixture", UnixTime(from), UnixTime(to), "922337203685477.5807ms", CancellationToken.None);

        var response = JsonSerializer.SerializeToElement(Assert.IsType<OkObjectResult>(result).Value);
        Assert.Equal("success", response.GetProperty("status").GetString());
        var series = Assert.Single(response.GetProperty("data").GetProperty("result").EnumerateArray());
        var point = Assert.Single(series.GetProperty("values").EnumerateArray());
        Assert.Equal("5", point[1].GetString());
        Assert.Equal(1, QueryCount() - before);
    }

    [Theory]
    [InlineData("parse_fixture leftover", false)]
    [InlineData("parse_fixture offset 1s offset 2s", true)]
    [InlineData("sum(2,parse_fixture)", false)]
    [InlineData("topk(2147483648,parse_fixture)", true)]
    public async Task InvalidTailOrNumericArgument_ReturnsBadDataBeforeQueryingDuckDb(string expression, bool range)
    {
        var controller = new PromController(_executor);
        var from = new DateTimeOffset(DateTime.UtcNow.Date.AddHours(12), TimeSpan.Zero);
        var to = from.AddSeconds(2);
        Insert("parse_fixture", from, 5d, "{}");
        var before = QueryCount();

        var result = range
            ? await controller.QueryRange(expression, UnixTime(from), UnixTime(to), "1s", CancellationToken.None)
            : await controller.Query(expression, UnixTime(to), CancellationToken.None);

        var response = JsonSerializer.SerializeToElement(Assert.IsType<OkObjectResult>(result).Value);
        Assert.Equal("error", response.GetProperty("status").GetString());
        Assert.Equal("bad_data", response.GetProperty("errorType").GetString());
        Assert.Equal(before, QueryCount());
    }

    private static string UnixTime(DateTimeOffset value) => value.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture);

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
    public async Task LabelMatchers_ReusesSourceNameAcrossMatchersOnTheSameLabel()
    {
        var from = new DateTimeOffset(DateTime.UtcNow.Date.AddHours(12), TimeSpan.Zero);
        var to = from.AddSeconds(1);
        Insert("historical_matcher", from, 1d, """{"host":"a"}""");
        Insert("historical_matcher", from, 2d, """{"host":"b","__name__":17}""");
        Insert("historical_matcher", from, 3d, """{"host":"c","__name__":"stored"}""");
        var fallback = await _executor.ExecuteAsync(
            """historical_matcher{__name__="historical_matcher",__name__=~"historical_.*"}""", from, to, null);
        var stored = await _executor.ExecuteAsync("""historical_matcher{__name__="stored"}""", from, to, null);

        Assert.Equal([1d, 2d], fallback.Result.Select(series => series.Value!.Value.Value).Order());
        Assert.All(fallback.Result, series => Assert.Equal("historical_matcher", series.Metric["__name__"]));
        Assert.Equal((to.AddMilliseconds(-1), 3d), Assert.Single(stored.Result).Value);
    }

    [Theory]
    [InlineData("""role="17" """, 7)]
    [InlineData("""role!="17" """, 1, 2, 3, 4, 5, 6, 8, 9, 10, 11, 12, 13, 14)]
    [InlineData("""role=~"1[7]" """, 7)]
    [InlineData("""role=~"1[7]",role="17" """, 7)]
    [InlineData("""role!~"1[7]",role="true" """, 8)]
    [InlineData("""role=~"17|true" """, 7, 8)]
    [InlineData("""role!~"17|true" """, 1, 2, 3, 4, 5, 6, 9, 10, 11, 12, 13, 14)]
    [InlineData("""role!~".+" """, 1, 2, 3, 4, 5, 6, 11, 12, 13, 14)]
    [InlineData("""role="" """, 1, 2, 3, 4, 5, 6, 11, 12, 13, 14)]
    [InlineData("""role=~".+",role!="17" """, 8, 9, 10)]
    public async Task LabelMatchers_CompareOnlyStringLabels(string matchers, params int[] expected)
    {
        var from = new DateTimeOffset(DateTime.UtcNow.Date.AddHours(12), TimeSpan.Zero);
        string[] labels =
        [
            """{"role":17}""", """{"role":true}""", """{"role":{"site":"a"}}""", """{"role":[1]}""",
            """{"role":null}""", "{}", """{"role":"17"}""", """{"role":"true"}""",
            """{"role":"{\"site\":\"a\"}"}""", """{"role":"[1]"}""", """{"role":""}""",
            "{historical", """[1]""", "\"unstructured\"",
        ];
        for (var i = 0; i < labels.Length; i++)
        {
            Insert("historical_matcher", from, i + 1, labels[i]);
        }

        var result = await _executor.ExecuteAsync($"historical_matcher{{{matchers}}}", from, from.AddSeconds(1), null);

        Assert.Equal(expected.Select(value => (double)value), result.Result.Select(series => series.Value!.Value.Value).Order());
    }

    [Fact]
    public async Task LabelMatchers_ExactComparisonAcceptsEquivalentJsonEscapes()
    {
        var from = new DateTimeOffset(DateTime.UtcNow.Date.AddHours(12), TimeSpan.Zero);
        var to = from.AddSeconds(1);
        Insert("historical_matcher", from, 1d, """{"host":"a","role":"\u0065dge\/api"}""");
        Insert("historical_matcher", from, 2d, """{"host":"b","role":"edge/api"}""");
        Insert("historical_matcher", from, 3d, """{"host":"c","role":[]}""");

        var equal = await _executor.ExecuteAsync(
            """historical_matcher{role="edge/api",host!="d"}""", from, to, null);
        var different = await _executor.ExecuteAsync(
            """historical_matcher{role!="edge/api"}""", from, to, null);

        Assert.Equal([1d, 2d], equal.Result.Select(series => series.Value!.Value.Value).Order());
        Assert.Equal((to.AddMilliseconds(-1), 3d), Assert.Single(different.Result).Value);
    }

    [Theory]
    [InlineData("host=\"edge\\n\\u4E2D\"", 1)]
    [InlineData("host=\"edge\\n\\xE4\\270\\xAD\"", 1)]
    [InlineData("host=\"edge\\x00中\"", 4)]
    [InlineData("host!=\"edge\\x00中\"", 1, 2, 3)]
    [InlineData("host=~\"edge\\x00中|edgen中\"", 2, 4)]
    [InlineData("host!~\"edge\\x00中|edgen中\"", 1, 3)]
    [InlineData("host=~\"edge\\n\\\\p{Han}\"", 1)]
    [InlineData("host=~`edge\\n\\p{Han}`", 1)]
    [InlineData("host!~\"edge\\n\\\\p{Han}\"", 2, 3, 4)]
    public async Task StringLiteral_MatchesDecodedLabelValues(string matcher, params int[] expected)
    {
        var from = new DateTimeOffset(DateTime.UtcNow.Date.AddHours(12), TimeSpan.Zero);
        Insert("quoted_label", from, 1d, """{"host":"edge\n中"}""");
        Insert("quoted_label", from, 2d, """{"host":"edgen中"}""");
        Insert("quoted_label", from, 3d, """{"host":"edge\\n中"}""");
        Insert("quoted_label", from, 4d, """{"host":"edge\u0000中"}""");

        var result = await _executor.ExecuteAsync($"quoted_label{{{matcher}}}", from, from.AddSeconds(1), null);

        Assert.Equal(expected.Select(value => (double)value), result.Result.Select(series => series.Value!.Value.Value).Order());
    }

    [Fact]
    public async Task StringLiteral_InvalidEscapeReturnsBadDataWithoutQuery()
    {
        var controller = new PromController(_executor);
        var from = new DateTimeOffset(DateTime.UtcNow.Date.AddHours(12), TimeSpan.Zero);
        Insert("quoted_label", from, 5d, """{"host":"edged"}""");
        var before = QueryCount();

        var result = await controller.QueryRange(
            """quoted_label{host="edge\d"}""", UnixTime(from), UnixTime(from.AddSeconds(1)), "1s", CancellationToken.None);

        var response = JsonSerializer.SerializeToElement(Assert.IsType<OkObjectResult>(result).Value);
        Assert.Equal("error", response.GetProperty("status").GetString());
        Assert.Equal("bad_data", response.GetProperty("errorType").GetString());
        Assert.Equal(before, QueryCount());
    }

    [Fact]
    public async Task RateRange_MatchersRejectNonStringLabelsInColdAndHotSamples()
    {
        var midnight = new DateTimeOffset(DateTime.UtcNow.Date.AddDays(1), TimeSpan.Zero);
        var from = midnight.AddSeconds(-1);
        var to = midnight.AddMilliseconds(400);
        Insert("historical_matcher", midnight.AddMilliseconds(100), 7d, """{"host":"17","role":"core"}""");
        Insert("historical_matcher", midnight.AddMilliseconds(100), 50d, """{"host":17,"role":"core"}""");
        Insert("historical_matcher", midnight.AddMilliseconds(200), 100d, """{"host":"prod","role":"skip"}""");
        var parquet = Path.Combine(_tempDirectory, "historical-match.parquet");
        var escapedPath = parquet.Replace("'", "''", StringComparison.Ordinal);
        await _connectionManager.ExecuteWriteAsync($$"""
            COPY (SELECT 'historical_matcher' AS name, CAST($ts AS TIMESTAMP) AS ts, value, labels
                  FROM (VALUES (1::DOUBLE, '{"host":"17","role":"core"}'), (20::DOUBLE, '{"host":17,"role":"core"}'))
                    AS fixture(value, labels))
            TO '{{escapedPath}}' (FORMAT PARQUET)
            """, [new DuckDBParameter("ts", from.AddMilliseconds(500).UtcDateTime)]);
        var executor = new PromqlExecutor(_connectionManager, new LocalOnlyResolver(_connectionManager, parquet),
            SystemSettingsProvider.FileOnly(new SystemOptions()));

        var result = await executor.ExecuteAsync(
            """rate(historical_matcher{host=~"17|prod",role!="skip"}[3s])""", from, to, TimeSpan.FromSeconds(1));

        var series = Assert.Single(result.Result);
        Assert.Equal("17", series.Metric["host"]);
        Assert.Equal([(midnight.AddMilliseconds(-1), 0d), (to.AddMilliseconds(-1), 2d)], series.Values);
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
    public async Task OffsetInstant_ReadsTheHistoricalUtcDayAndKeepsTheEvaluationTime()
    {
        var dataFrom = new DateTimeOffset(DateTime.UtcNow.Date.AddHours(12), TimeSpan.Zero);
        var from = dataFrom.AddDays(1).ToOffset(TimeSpan.FromHours(8));
        var to = from.AddMinutes(5);
        Insert("offset_fixture", dataFrom.AddMicroseconds(-1), 99, "{}");
        Insert("offset_fixture", dataFrom.AddMinutes(4), 2, "{}");
        Insert("offset_fixture", dataFrom.AddMinutes(5), 99, "{}");
        Insert("offset_fixture", from.AddMinutes(4), 77, "{}");

        var shifted = await _executor.ExecuteAsync("offset_fixture offset 1d", from, to, null);
        var current = await _executor.ExecuteAsync("offset_fixture offset 0s", from, to, null);

        var point = Assert.Single(shifted.Result).Value!.Value;
        Assert.Equal(2, point.Value);
        Assert.True(point.Time.EqualsExact(to.AddMilliseconds(-1)));
        Assert.Equal((to.AddMilliseconds(-1), 77d), Assert.Single(current.Result).Value);
    }

    [Theory]
    [InlineData("offset_fixture offset 1d", 2)]
    [InlineData("sum by (host) (rate(offset_fixture[1s] offset 1d))", 2)]
    [InlineData("sum(sum by (host) (rate(offset_fixture[1s] offset 1d)))", 2)]
    public async Task OffsetRange_PreservesBatchBoundariesAndThePartialTail(string expression, int expectedQueries)
    {
        var midnight = new DateTimeOffset(DateTime.UtcNow.Date.AddDays(1), TimeSpan.Zero);
        var dataFrom = midnight.AddSeconds(-128);
        var from = dataFrom.AddDays(1);
        var to = from.AddSeconds(129.5);
        var isRate = expression.Contains("rate(", StringComparison.Ordinal);
        const string labels = """{"host":"prod"}""";
        foreach (var second in new[] { 0, 127, 128, 129 })
        {
            Insert("offset_fixture", dataFrom.AddSeconds(second), 1, labels);
            Insert("offset_fixture", dataFrom.AddSeconds(second).AddMilliseconds(250), second + 3, labels);
        }

        Insert("offset_fixture", dataFrom.AddSeconds(129.5), 99, labels);
        var before = QueryCount();

        var result = await _executor.ExecuteAsync(expression, from, to, TimeSpan.FromSeconds(1));

        Assert.Equal(
            [(from.AddSeconds(1).AddMilliseconds(-1), isRate ? 2d : 3d),
             (from.AddSeconds(128).AddMilliseconds(-1), isRate ? 129d : 130d),
             (from.AddSeconds(129).AddMilliseconds(-1), isRate ? 130d : 131d),
             (to.AddMilliseconds(-1), isRate ? 131d : 132d)],
            Assert.Single(result.Result).Values);
        Assert.Equal(expectedQueries, QueryCount() - before);
    }

    [Fact]
    public async Task OffsetRange_UsesShiftedPrecisionToChooseTheExecutionPath()
    {
        var from = new DateTimeOffset(DateTime.UtcNow.Date.AddHours(12), TimeSpan.Zero);
        Insert("offset_fixture", from.AddMilliseconds(100), 1, "{}");
        Insert("offset_fixture", from.AddMilliseconds(1100), 2, "{}");
        var before = QueryCount();

        var result = await _executor.ExecuteAsync("offset_fixture offset 0.0001ms", from, from.AddSeconds(2), TimeSpan.FromSeconds(1));

        Assert.Equal([(from.AddMilliseconds(999), 1d), (from.AddMilliseconds(1999), 2d)], Assert.Single(result.Result).Values);
        Assert.Equal(2, QueryCount() - before);
    }

    [Fact]
    public async Task OffsetBeforeSupportedDates_ReturnsAPromqlError()
    {
        var from = DateTimeOffset.MinValue.AddDays(1);
        var error = await Assert.ThrowsAsync<PromqlParseException>(
            () => _executor.ExecuteAsync("offset_fixture offset 2d", from, from.AddMinutes(5), null));

        Assert.Contains("offset", error.Message);
    }

    [Fact]
    public async Task SelectorRange_KeepsHotAndParquetBucketBoundaries()
    {
        var midnight = new DateTimeOffset(DateTime.UtcNow.Date.AddDays(1), TimeSpan.Zero);
        var from = midnight.AddMilliseconds(-3500).AddTicks(1230);
        var to = from.AddMilliseconds(4500);
        const string labels = """{"host":"prod"}""";
        Insert("range_fixture", from.AddMicroseconds(-1), 99, labels);
        Insert("range_fixture", from, 1, labels);
        Insert("range_fixture", from.AddSeconds(1).AddMicroseconds(-1), 2, labels);
        Insert("range_fixture", from.AddSeconds(1), 3, labels);
        Insert("range_fixture", from.AddMilliseconds(3400), 4, labels);
        Insert("range_fixture", midnight, 5, labels);
        Insert("range_fixture", from.AddSeconds(4), 7, labels);
        Insert("range_fixture", to.AddMicroseconds(-1), 8, labels);
        Insert("range_fixture", to, 99, labels);
        Insert("range_fixture", from.AddSeconds(2), 99, """{"host":"dev"}""");
        var parquet = Path.Combine(_tempDirectory, "range.parquet");
        var escapedPath = parquet.Replace("'", "''", StringComparison.Ordinal);
        await _connectionManager.ExecuteWriteAsync($$"""
            COPY (SELECT 'range_fixture' AS name, CAST($ts AS TIMESTAMP) AS ts,
                         6::DOUBLE AS value, '{"host":"prod"}' AS labels)
            TO '{{escapedPath}}' (FORMAT PARQUET)
            """, [new DuckDB.NET.Data.DuckDBParameter("ts", midnight.AddMilliseconds(100).UtcDateTime)]);
        var executor = new PromqlExecutor(_connectionManager, new LocalOnlyResolver(_connectionManager, parquet),
            SystemSettingsProvider.FileOnly(new SystemOptions()));

        var result = await executor.ExecuteAsync("""range_fixture{host="prod"}""", from, to, TimeSpan.FromSeconds(1));

        var series = Assert.Single(result.Result);
        Assert.Equal("range_fixture", series.Metric["__name__"]);
        Assert.Equal("prod", series.Metric["host"]);
        Assert.Equal(
            [(from.AddSeconds(1).AddMilliseconds(-1), 2d), (from.AddSeconds(2).AddMilliseconds(-1), 3d),
             (from.AddSeconds(4).AddMilliseconds(-1), 6d), (to.AddMilliseconds(-1), 8d)],
            series.Values);
    }

    [Fact]
    public async Task SelectorRange_PreservesPointsAcrossQueryBatches()
    {
        var from = DateTimeOffset.FromUnixTimeMilliseconds(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        var to = from.AddMilliseconds(130500);
        Insert("batch_fixture", from, 1, "{}");
        Insert("batch_fixture", from.AddSeconds(128).AddMicroseconds(-1), 2, "{}");
        Insert("batch_fixture", from.AddSeconds(128), 3, "{}");
        Insert("batch_fixture", to.AddMicroseconds(-1), 4, "{}");
        var before = QueryCount();

        var result = await _executor.ExecuteAsync("batch_fixture", from, to, TimeSpan.FromSeconds(1));

        Assert.Equal(
            [(from.AddSeconds(1).AddMilliseconds(-1), 1d), (from.AddSeconds(128).AddMilliseconds(-1), 2d),
             (from.AddSeconds(129).AddMilliseconds(-1), 3d), (to.AddMilliseconds(-1), 4d)],
            Assert.Single(result.Result).Values);
        Assert.Equal(2, QueryCount() - before);
    }

    [Fact]
    public async Task SelectorRange_PreservesSubMicrosecondBounds()
    {
        var from = DateTimeOffset.FromUnixTimeMilliseconds(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()).AddTicks(1);
        var step = TimeSpan.FromSeconds(1).Add(TimeSpan.FromTicks(1));
        Insert("precision_fixture", from.AddMilliseconds(500), 1, "{}");
        Insert("precision_fixture", from.AddMilliseconds(1500), 2, "{}");
        var before = QueryCount();

        var result = await _executor.ExecuteAsync("precision_fixture", from, from.Add(step).Add(step), step);

        Assert.Equal([(from.Add(step).AddMilliseconds(-1), 1d), (from.Add(step).Add(step).AddMilliseconds(-1), 2d)],
            Assert.Single(result.Result).Values);
        Assert.Equal(2, QueryCount() - before);
    }

    [Fact]
    public async Task RangeRateAndTopk_PreserveLookbackAndPerBucketTopResults()
    {
        var from = DateTimeOffset.FromUnixTimeMilliseconds(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        var to = from.AddSeconds(2);
        const string a = """{"host":"a"}""";
        const string b = """{"host":"b"}""";
        Insert("range_fixture", from.AddMilliseconds(250), 10, a);
        Insert("range_fixture", from.AddMilliseconds(750), 14, a);
        Insert("range_fixture", from.AddMilliseconds(1250), 22, a);
        Insert("range_fixture", from.AddMilliseconds(1750), 26, a);
        Insert("range_fixture", from.AddMilliseconds(500), 100, b);
        Insert("range_fixture", from.AddMilliseconds(1500), 5, b);
        var step = TimeSpan.FromSeconds(1);

        var rate = await _executor.ExecuteAsync("""rate(range_fixture{host="a"}[2s])""", from, to, step);
        var topk = await _executor.ExecuteAsync("topk(1, range_fixture)", from, to, step);

        Assert.Equal([2d, 8d], Assert.Single(rate.Result).Values.Select(point => point.Value));
        Assert.Equal(["b", "a"], topk.Result.Select(series => series.Metric["host"]));
        Assert.Equal([100d, 26d], topk.Result.Select(series => Assert.Single(series.Values).Value));
    }

    [Theory]
    [InlineData("topk", "bca")]
    [InlineData("bottomk", "acb")]
    public async Task RankedRange_TakesKPerBucketAcrossMidnight(string op, string expectedOrder)
    {
        var midnight = new DateTimeOffset(DateTime.UtcNow.Date.AddDays(1), TimeSpan.Zero);
        var from = midnight.AddSeconds(-2);
        var to = from.AddMilliseconds(3500);
        const string a = """{"host":"a"}""";
        const string b = """{"host":"b"}""";
        const string c = """{"host":"c"}""";
        Insert("rank_fixture", from, 99, a);
        Insert("rank_fixture", from.AddMilliseconds(500), 2, a);
        Insert("rank_fixture", from, 10, b);
        Insert("rank_fixture", from, 5, c);
        Insert("rank_fixture", from.AddSeconds(1), 6, a);
        Insert("rank_fixture", from.AddSeconds(1), 3, b);
        Insert("rank_fixture", from.AddSeconds(1), 20, c);
        Insert("rank_fixture", from.AddSeconds(3), 50, a);
        Insert("rank_fixture", from.AddSeconds(3), 9, b);
        Insert("rank_fixture", from.AddSeconds(3), 20, c);
        Insert("rank_fixture", to, 1000, a);
        var before = QueryCount();

        var result = await _executor.ExecuteAsync($"{op}(2, rank_fixture)", from, to, TimeSpan.FromSeconds(1));

        Assert.Equal(expectedOrder.Select(host => host.ToString()), result.Result.Select(series => series.Metric["host"]));
        (string Host, int Bucket, double Value)[] expected = op == "topk"
            ? [("b", 0, 10), ("c", 0, 5), ("c", 1, 20), ("a", 1, 6), ("a", 3, 50), ("c", 3, 20)]
            : [("a", 0, 2), ("c", 0, 5), ("b", 1, 3), ("a", 1, 6), ("b", 3, 9), ("c", 3, 20)];
        foreach (var series in result.Result)
        {
            var host = series.Metric["host"];
            Assert.Equal(expected.Where(point => point.Host == host)
                    .Select(point => ((point.Bucket == 3 ? to : from.AddSeconds(point.Bucket + 1)).AddMilliseconds(-1), point.Value)),
                series.Values);
        }

        Assert.Equal(1, QueryCount() - before);
    }

    [Theory]
    [InlineData("bucket", "right")]
    [InlineData("value", "a")]
    public async Task RankedQueries_SortBySamplesWhenGroupLabelSharesAColumnName(string label, string expected)
    {
        var from = DateTimeOffset.FromUnixTimeMilliseconds(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        const string low = """{"bucket":"left","value":"z","host":"low"}""";
        const string high = """{"bucket":"right","value":"a","host":"high"}""";
        const string weaker = """{"bucket":"right","value":"a","host":"weaker"}""";
        Insert("project_fixture", from, 10, low);
        Insert("project_fixture", from, 20, high);
        Insert("project_fixture", from.AddSeconds(1), 11, low);
        Insert("project_fixture", from.AddSeconds(1), 21, high);
        Insert("project_fixture", from, 2, weaker);
        Insert("project_fixture", from.AddSeconds(1), 3, weaker);
        var expression = $"topk by ({label})(1, project_fixture)";

        var instant = await _executor.ExecuteAsync(expression, from, from.AddSeconds(2), null);
        var matrix = await _executor.ExecuteAsync(expression, from, from.AddSeconds(2), TimeSpan.FromSeconds(1));

        Assert.Equal(2, instant.Result.Count);
        Assert.Equal(2, matrix.Result.Count);
        var instantSeries = Assert.Single(instant.Result, item => item.Metric[label] == expected);
        Assert.Equal("high", instantSeries.Metric["host"]);
        Assert.Equal(21d, instantSeries.Value!.Value.Value);
        var matrixSeries = Assert.Single(matrix.Result, item => item.Metric[label] == expected);
        Assert.Equal("high", matrixSeries.Metric["host"]);
        Assert.Equal("project_fixture", matrixSeries.Metric["__name__"]);
        Assert.Equal([20d, 21d], matrixSeries.Values.Select(point => point.Value));
    }

    [Theory]
    [InlineData("topk", 2)]
    [InlineData("bottomk", 2)]
    [InlineData("topk", 0)]
    public async Task RankedRange_RespectsKWithTiedSamples(string op, int count)
    {
        var from = DateTimeOffset.FromUnixTimeMilliseconds(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        string[] labels = ["""{"host":"a"}""", """{"host":"b"}""", """{"host":"c"}"""];
        foreach (var set in labels)
        {
            Insert("ties_fixture", from, 5, set);
            Insert("ties_fixture", from.AddSeconds(1), 5, set);
        }

        var result = await _executor.ExecuteAsync($"{op} without (host)({count}, ties_fixture)", from, from.AddSeconds(2), TimeSpan.FromSeconds(1));

        Assert.All(result.Result, series => Assert.Contains(series.Metric["host"], new[] { "a", "b", "c" }));
        var points = result.Result.SelectMany(series => series.Values).ToArray();
        for (var bucket = 1; bucket <= 2; bucket++)
        {
            var stamp = from.AddSeconds(bucket).AddMilliseconds(-1);
            Assert.Equal(count, points.Count(point => point.Time == stamp));
        }

        Assert.Equal(count * 2, points.Length);
        Assert.All(points, point => Assert.Equal(5d, point.Value));
    }

    [Theory]
    [InlineData("3s", 3000)]
    [InlineData("1500ms", 1500)]
    [InlineData("600ms", 600)]
    public async Task RateRange_BatchesOverlappingAndGappedWindowsAcrossColdData(string duration, int milliseconds)
    {
        var midnight = new DateTimeOffset(DateTime.UtcNow.Date.AddDays(1), TimeSpan.Zero);
        var from = midnight.AddMilliseconds(-2500);
        var to = from.AddMilliseconds(5250);
        var step = TimeSpan.FromSeconds(1);
        (DateTimeOffset Time, double Value)[] hot =
        [
            (from.AddMicroseconds(-1), 999), (from, 10), (from.AddMilliseconds(500), 5),
            (from.AddSeconds(1), 20), (from.AddMilliseconds(1499).AddMicroseconds(999), 35),
            (from.AddMilliseconds(1500), 40), (from.AddMilliseconds(2440), 50),
            (from.AddMilliseconds(3900), 2), (from.AddSeconds(4), 22),
            (to.AddMicroseconds(-1), 19), (to, 1000),
        ];
        foreach (var (time, value) in hot)
        {
            Insert("rate_fixture", time, value, """{"host":"prod"}""");
        }

        Insert("rate_fixture", midnight, 1000, """{"host":"dev"}""");
        var parquet = Path.Combine(_tempDirectory, "rate.parquet");
        var escapedPath = parquet.Replace("'", "''", StringComparison.Ordinal);
        await _connectionManager.ExecuteWriteAsync($$"""
            COPY (SELECT 'rate_fixture' AS name, CAST($ts AS TIMESTAMP) AS ts,
                         65::DOUBLE AS value, '{"host":"prod"}' AS labels)
            TO '{{escapedPath}}' (FORMAT PARQUET)
            """, [new DuckDB.NET.Data.DuckDBParameter("ts", midnight.UtcDateTime)]);
        var executor = new PromqlExecutor(_connectionManager, new LocalOnlyResolver(_connectionManager, parquet),
            SystemSettingsProvider.FileOnly(new SystemOptions()));
        var before = QueryCount();

        var result = await executor.ExecuteAsync($"rate(rate_fixture{{host=\"prod\"}}[{duration}])", from, to, step);

        var series = Assert.Single(result.Result);
        Assert.Equal("prod", series.Metric["host"]);
        Assert.Equal(ExpectedRates([.. hot, (midnight, 65)], from, to, step, TimeSpan.FromMilliseconds(milliseconds)), series.Values);
        Assert.Equal(1, QueryCount() - before);
    }

    [Fact]
    public async Task RateRange_RetainsSamplesFromThePreviousBatch()
    {
        var from = DateTimeOffset.FromUnixTimeMilliseconds(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        var to = from.AddMilliseconds(130500);
        var step = TimeSpan.FromSeconds(1);
        (DateTimeOffset Time, double Value)[] samples =
        [
            (from, 20), (from.AddMilliseconds(125499).AddMicroseconds(999), 999),
            (from.AddMilliseconds(125500), 2), (from.AddSeconds(127), 40),
            (from.AddSeconds(128), 10), (from.AddSeconds(129), 60),
            (from.AddSeconds(130), 15), (to, 999),
        ];
        foreach (var (time, value) in samples)
        {
            Insert("rate_batch", time, value, "{}");
        }

        var before = QueryCount();
        var result = await _executor.ExecuteAsync("rate(rate_batch[3500ms])", from, to, step);

        Assert.Equal(ExpectedRates(samples, from, to, step, TimeSpan.FromMilliseconds(3500)), Assert.Single(result.Result).Values);
        Assert.Equal(2, QueryCount() - before);
    }

    [Theory]
    [InlineData("sum", 14d, 24d, 42d, 6d)]
    [InlineData("avg", 7d, 12d, 21d, 6d)]
    [InlineData("min", 4d, 8d, 20d, 6d)]
    [InlineData("max", 10d, 16d, 22d, 6d)]
    [InlineData("count", 2d, 2d, 2d, 1d)]
    public async Task AggregateRange_GroupsLatestSamplesAcrossColdData(
        string operation, double first, double cold, double last, double other)
    {
        var midnight = new DateTimeOffset(DateTime.UtcNow.Date.AddDays(1), TimeSpan.Zero);
        var from = midnight.AddSeconds(-2);
        var to = from.AddMilliseconds(4500);
        const string hostA = """{"bucket":"alpha","value":"api","host":"a"}""";
        const string hostB = """{"bucket":"alpha","value":"api","host":"b"}""";
        Insert("aggregate_fixture", from, 1, hostA);
        Insert("aggregate_fixture", from.AddMilliseconds(800), 4, hostA);
        Insert("aggregate_fixture", from.AddMilliseconds(500), 10, hostB);
        Insert("aggregate_fixture", from.AddMilliseconds(1250), 6, """{"bucket":"beta","value":"worker"}""");
        Insert("aggregate_fixture", midnight.AddMilliseconds(500), 16, hostB);
        Insert("aggregate_fixture", from.AddMilliseconds(4100), 20, hostA);
        Insert("aggregate_fixture", to.AddMicroseconds(-1), 22, hostB);
        Insert("aggregate_fixture", to, 999, hostB);

        var parquet = Path.Combine(_tempDirectory, "aggregate.parquet");
        var escapedPath = parquet.Replace("'", "''", StringComparison.Ordinal);
        await _connectionManager.ExecuteWriteAsync($$"""
            COPY (SELECT 'aggregate_fixture' AS name, CAST($ts AS TIMESTAMP) AS ts,
                         8::DOUBLE AS value, $labels::VARCHAR AS labels)
            TO '{{escapedPath}}' (FORMAT PARQUET)
            """, [new DuckDBParameter("ts", midnight.UtcDateTime), new DuckDBParameter("labels", hostA)]);
        var executor = new PromqlExecutor(_connectionManager, new LocalOnlyResolver(_connectionManager, parquet),
            SystemSettingsProvider.FileOnly(new SystemOptions()));
        var before = QueryCount();

        var result = await executor.ExecuteAsync($"{operation} by (bucket, value)(aggregate_fixture)", from, to, TimeSpan.FromSeconds(1));

        Assert.Equal(2, result.Result.Count);
        var alpha = Assert.Single(result.Result, series => series.Metric["bucket"] == "alpha");
        var beta = Assert.Single(result.Result, series => series.Metric["bucket"] == "beta");
        Assert.Equal("api", alpha.Metric["value"]);
        Assert.Equal("worker", beta.Metric["value"]);
        Assert.Equal([(from.AddMilliseconds(999), first), (midnight.AddMilliseconds(999), cold), (to.AddMilliseconds(-1), last)], alpha.Values);
        Assert.Equal((midnight.AddMilliseconds(-1), other), Assert.Single(beta.Values));
        Assert.Equal(1, QueryCount() - before);
    }

    [Theory]
    [InlineData("sum", 7d)]
    [InlineData("avg", 3.5d)]
    [InlineData("min", 2d)]
    [InlineData("max", 5d)]
    [InlineData("count", 2d)]
    public async Task AggregateWithoutGrouping_CombinesSeriesAndKeepsEmptyWindows(string operation, double expected)
    {
        var from = new DateTimeOffset(DateTime.UtcNow.Date.AddHours(12), TimeSpan.Zero);
        Insert("global_fixture", from, 100, """{"host":"a"}""");
        Insert("global_fixture", from.AddMilliseconds(500), 2, """{"host":"a"}""");
        Insert("global_fixture", from.AddMilliseconds(800), 5, """{"host":"b"}""");
        Insert("global_fixture", from.AddSeconds(2), 9, """{"host":"a"}""");

        var vector = await _executor.ExecuteAsync($"{operation}(global_fixture)", from, from.AddSeconds(1), null);
        var empty = await _executor.ExecuteAsync($"{operation}(global_fixture)", from.AddSeconds(1), from.AddSeconds(2), null);
        var matrix = await _executor.ExecuteAsync($"{operation}(global_fixture)", from, from.AddSeconds(3), TimeSpan.FromSeconds(1));

        var point = Assert.Single(vector.Result);
        Assert.Empty(point.Metric);
        Assert.Equal((from.AddMilliseconds(999), expected), point.Value);
        var series = Assert.Single(matrix.Result);
        Assert.Empty(series.Metric);
        Assert.Equal([(from.AddMilliseconds(999), expected), (from.AddMilliseconds(2999), operation == "count" ? 1d : 9d)], series.Values);
        Assert.Empty(empty.Result);
    }

    [Theory]
    [InlineData("sum by (service)(rate(aggregate_rate[3s]))", 7d, 10d)]
    [InlineData("topk(1,rate(aggregate_rate[3s]))", 4d, 6d)]
    public async Task AggregateRange_ReusesRateWindowsAcrossBatches(string expression, double overlap, double fullRate)
    {
        var from = new DateTimeOffset(DateTime.UtcNow.Date.AddHours(12), TimeSpan.Zero);
        var table = TimeTables.Name(TimeTables.MetricsPrefix, from);
        await _connectionManager.ExecuteWriteAsync($$"""
            INSERT INTO {{table}} (name, ts, value, labels, kind)
            SELECT 'aggregate_rate', CAST($ts AS TIMESTAMP) + slot * INTERVAL '1 second', slot * scale, labels, 'counter'
            FROM range(131) AS samples(slot), (VALUES
                (0, 6, '{"service":"api","host":"a"}'),
                (1, 9, '{"service":"api","host":"b"}')
            ) AS series(first_slot, scale, labels)
            WHERE slot >= first_slot
            """, [new DuckDBParameter("ts", from.UtcDateTime)]);
        var before = QueryCount();
        var end = from.AddMilliseconds(130500);
        var result = await _executor.ExecuteAsync(expression, from, end, TimeSpan.FromSeconds(1));

        var points = result.Result.SelectMany(series => series.Values).OrderBy(sample => sample.Time).ToArray();
        Assert.Equal(131, points.Length);
        Assert.Equal((from.AddMilliseconds(999), 0d), points[0]);
        Assert.Equal((from.AddMilliseconds(1999), 2d), points[1]);
        Assert.Equal((from.AddMilliseconds(2999), overlap), points[2]);
        Assert.Equal((from.AddMilliseconds(3999), fullRate), points[3]);
        Assert.Equal((from.AddMilliseconds(128999), fullRate), points[128]);
        Assert.Equal((end.AddMilliseconds(-1), fullRate), points[^1]);
        Assert.Equal(2, QueryCount() - before);
    }

    [Theory]
    [InlineData("sum by (name, labels, __name__)(projected_metric)")]
    [InlineData("topk by (name, labels, __name__)(2, projected_metric)")]
    public async Task AggregateProjection_PreservesLabelsWithPhysicalColumnNames(string expression)
    {
        var from = new DateTimeOffset(DateTime.UtcNow.Date.AddHours(12), TimeSpan.Zero);
        const string tagA = """{"name":"edge-a","labels":"plain-text","__name__":"source-a"}""";
        const string tagB = """{"name":"edge-b","labels":"{\"region\":\"west\"}","__name__":"source-b"}""";
        Insert("projected_metric", from, 2, tagA);
        Insert("projected_metric", from, 4, tagB);
        Insert("projected_metric", from.AddSeconds(1), 3, tagA);
        Insert("projected_metric", from.AddSeconds(1), 5, tagB);

        var to = from.AddSeconds(2);
        var vector = await _executor.ExecuteAsync(expression, from, to, null);
        var matrix = await _executor.ExecuteAsync(expression, from, to, TimeSpan.FromSeconds(1));

        Assert.Equal(2, vector.Result.Count);
        Assert.Equal(2, matrix.Result.Count);
        foreach (var (name, labels, metricName, first, last) in new[]
        {
            ("edge-a", "plain-text", "source-a", 2d, 3d),
            ("edge-b", """{"region":"west"}""", "source-b", 4d, 5d),
        })
        {
            var point = Assert.Single(vector.Result, item => item.Metric.GetValueOrDefault("name") == name);
            var series = Assert.Single(matrix.Result, item => item.Metric.GetValueOrDefault("name") == name);
            Assert.Equal(3, point.Metric.Count);
            Assert.Equal(3, series.Metric.Count);
            Assert.Equal(labels, point.Metric["labels"]);
            Assert.Equal(labels, series.Metric["labels"]);
            Assert.Equal(metricName, point.Metric["__name__"]);
            Assert.Equal(metricName, series.Metric["__name__"]);
            Assert.Equal((to.AddMilliseconds(-1), last), point.Value);
            Assert.Equal([(from.AddMilliseconds(999), first), (to.AddMilliseconds(-1), last)], series.Values);
        }
    }

    [Theory]
    [InlineData("sum", 7d, 20d, 11d)]
    [InlineData("avg", 3.5d, 10d, 11d)]
    [InlineData("min", 2d, 8d, 11d)]
    [InlineData("max", 5d, 12d, 11d)]
    [InlineData("count", 2d, 2d, 1d)]
    public async Task WithoutAggregate_GroupsRemainingLabelsAcrossColdData(string op, double first, double last, double worker)
    {
        var midnight = new DateTimeOffset(DateTime.UtcNow.Date.AddDays(1), TimeSpan.Zero);
        var from = midnight.AddSeconds(-2);
        const string hostA = """{"service":"api","host":"a","region":"east","__name__":"stored-a"}""";
        const string hostB = """{"region":"east","service":"api","host":"b","__name__":"stored-b"}""";
        Insert("without_fixture", from, 99, hostA);
        Insert("without_fixture", from.AddMilliseconds(600), 2, hostA);
        Insert("without_fixture", from.AddMilliseconds(200), 5, hostB);
        Insert("without_fixture", from.AddMilliseconds(300), 11, """{"service":"worker","region":"east","host":"b"}""");
        Insert("without_fixture", midnight.AddMilliseconds(200), 12, hostB);
        Insert("without_fixture", midnight.AddMilliseconds(500), 999, hostB);

        var parquet = Path.Combine(_tempDirectory, "without.parquet");
        var escapedPath = parquet.Replace("'", "''", StringComparison.Ordinal);
        await _connectionManager.ExecuteWriteAsync($$"""
            COPY (SELECT 'without_fixture' AS name, CAST($ts AS TIMESTAMP) AS ts,
                         8::DOUBLE AS value, $labels::VARCHAR AS labels)
            TO '{{escapedPath}}' (FORMAT PARQUET)
            """, [new DuckDBParameter("ts", midnight.UtcDateTime), new DuckDBParameter("labels", hostA)]);
        var executor = new PromqlExecutor(_connectionManager, new LocalOnlyResolver(_connectionManager, parquet),
            SystemSettingsProvider.FileOnly(new SystemOptions()));
        var expression = $"{op} without (host)(without_fixture)";
        var vector = await executor.ExecuteAsync(expression, from, from.AddSeconds(1), null);
        var before = QueryCount();
        var to = midnight.AddMilliseconds(500);
        var matrix = await executor.ExecuteAsync(expression, from, to, TimeSpan.FromSeconds(1));

        Assert.Equal(2, vector.Result.Count);
        Assert.Equal((from.AddMilliseconds(999), first), Assert.Single(vector.Result, series => series.Metric["service"] == "api").Value);
        Assert.Equal(2, matrix.Result.Count);
        var api = Assert.Single(matrix.Result, series => series.Metric["service"] == "api");
        var workerSeries = Assert.Single(matrix.Result, series => series.Metric["service"] == "worker");
        Assert.All(matrix.Result, series =>
        {
            Assert.Equal("east", series.Metric["region"]);
            Assert.Equal(2, series.Metric.Count);
        });
        Assert.Equal([(from.AddMilliseconds(999), first), (to.AddMilliseconds(-1), last)], api.Values);
        Assert.Equal((from.AddMilliseconds(999), worker), Assert.Single(workerSeries.Values));
        Assert.Equal(1, QueryCount() - before);
    }

    [Fact]
    public async Task WithoutAggregate_NormalizesHistoricalLabelObjects()
    {
        var from = new DateTimeOffset(DateTime.UtcNow.Date.AddHours(12), TimeSpan.Zero);
        Insert("metric_history", from, 2, """{"a.b":"literal","service":"old","service":"api","host":"a"}""");
        Insert("metric_history", from, 3, """{"service":"api","host":"b","service":42,"a.b":"literal"}""");
        Insert("metric_history", from, 5, """{"service":"","host":"c"}""");
        Insert("metric_history", from, 7, """["not", "an", "object"]""");
        Insert("metric_history", from, 11, "malformed");
        Insert("metric_history", from, 13, """{"service":null,"host":"d"}""");
        Insert("metric_history", from, 17, """{"service":{"nested":true},"host":"e"}""");
        Insert("metric_history", from, 19, "{}");
        var result = await _executor.ExecuteAsync("sum without (host, absent)(metric_history)", from, from.AddSeconds(1), null);

        Assert.Equal(3, result.Result.Count);
        var empty = Assert.Single(result.Result, series => series.Metric.Count == 0);
        var blank = Assert.Single(result.Result, series => series.Metric.GetValueOrDefault("service") == string.Empty);
        var api = Assert.Single(result.Result, series => series.Metric.GetValueOrDefault("service") == "api");
        Assert.Equal("literal", api.Metric["a.b"]);
        Assert.Equal(2, api.Metric.Count);
        Assert.Equal(5d, api.Value!.Value.Value);
        Assert.Equal(5d, blank.Value!.Value.Value);
        Assert.Equal(67d, empty.Value!.Value.Value);
    }

    [Theory]
    [InlineData("topk", "api-b", "worker-b", 7d, 9d)]
    [InlineData("bottomk", "api-a", "worker-a", 2d, 4d)]
    public async Task RankedWithout_SelectsKPerGroupAndKeepsInputLabels(string op, string apiHost, string workerHost, double apiValue, double workerValue)
    {
        var from = new DateTimeOffset(DateTime.UtcNow.Date.AddHours(12), TimeSpan.Zero);
        (string Service, string Host, double Value)[] data = [("api", "api-a", 2), ("api", "api-b", 7), ("worker", "worker-a", 4), ("worker", "worker-b", 9)];
        foreach (var (service, host, value) in data)
        {
            var labels = $$"""{"service":"{{service}}","host":"{{host}}"}""";
            Insert("ranked_without", from, value, labels);
            Insert("ranked_without", from.AddSeconds(1), value + 1, labels);
        }

        var expression = $"{op} without (host)(1, ranked_without)";
        var instant = await _executor.ExecuteAsync(expression, from, from.AddSeconds(1), null);
        var before = QueryCount();
        var range = await _executor.ExecuteAsync(expression, from, from.AddSeconds(2), TimeSpan.FromSeconds(1));

        Assert.Equal(2, instant.Result.Count);
        Assert.Equal(2, range.Result.Count);
        foreach (var (service, host, value) in new[] { ("api", apiHost, apiValue), ("worker", workerHost, workerValue) })
        {
            var point = Assert.Single(instant.Result, series => series.Metric["service"] == service);
            var series = Assert.Single(range.Result, item => item.Metric["service"] == service);
            Assert.Equal(value, point.Value!.Value.Value);
            Assert.Equal([value, value + 1], series.Values.Select(sample => sample.Value));
            Assert.Equal(host, point.Metric["host"]);
            Assert.Equal(host, series.Metric["host"]);
            Assert.Equal("ranked_without", point.Metric["__name__"]);
            Assert.Equal("ranked_without", series.Metric["__name__"]);
        }

        Assert.Equal(1, QueryCount() - before);
    }

    [Fact]
    public async Task WithoutAggregate_ReusesProjectedLabelsAndSupportsEmptyExclusions()
    {
        var from = new DateTimeOffset(DateTime.UtcNow.Date.AddHours(12), TimeSpan.Zero);
        Insert("nested_without", from, 3, """{"service":"api","host":"a","value":"tag"}""");
        Insert("nested_without", from, 5, """{"host":"b","service":"api","value":"tag"}""");

        var vector = await _executor.ExecuteAsync(
            "sum without (host)(sum by (service, host, value)(nested_without))", from, from.AddSeconds(1), null);
        var point = Assert.Single(vector.Result);
        Assert.Equal(8d, point.Value!.Value.Value);
        Assert.Equal("api", point.Metric["service"]);
        Assert.Equal("tag", point.Metric["value"]);
        Assert.Equal(2, point.Metric.Count);

        var distinct = await _executor.ExecuteAsync("sum without ()(nested_without)", from, from.AddSeconds(1), null);
        Assert.Equal(new[] { "a", "b" }, distinct.Result.Select(series => series.Metric["host"]).Order());
        Assert.All(distinct.Result, series => Assert.Equal(3, series.Metric.Count));
    }

    [Theory]
    [InlineData("topk", "api-b", 7d, "worker-b", 9d, "api-a", 11d)]
    [InlineData("bottomk", "api-a", 2d, "worker-a", 4d, "api-b", 3d)]
    public async Task RankedBy_SelectsKPerLabelGroupAcrossColdData(
        string op, string firstApiHost, double firstApi, string workerHost, double worker, string lastApiHost, double lastApi)
    {
        var midnight = new DateTimeOffset(DateTime.UtcNow.Date.AddDays(1), TimeSpan.Zero);
        var from = midnight.AddSeconds(-2);
        var to = midnight.AddMilliseconds(500);
        const string apiA = """{"service":"api","region":"east","host":"api-a"}""";
        const string apiB = """{"region":"east","host":"api-b","service":"api"}""";
        Insert("ranked_by", from, 99, apiA);
        Insert("ranked_by", from.AddMilliseconds(200), 2, apiA);
        Insert("ranked_by", from, 7, apiB);
        Insert("ranked_by", from, 4, """{"service":"worker","region":"east","host":"worker-a"}""");
        Insert("ranked_by", from, 9, """{"service":"worker","region":"east","host":"worker-b"}""");
        Insert("ranked_by", from, 5, """{"service":"api","region":"west","host":"api-west"}""");
        Insert("ranked_by", midnight.AddMilliseconds(300), 3, apiB);
        Insert("ranked_by", to, 999, apiB);
        var parquet = Path.Combine(_tempDirectory, "ranked-by.parquet");
        var escapedPath = parquet.Replace("'", "''", StringComparison.Ordinal);
        await _connectionManager.ExecuteWriteAsync($$"""
            COPY (SELECT 'ranked_by' AS name, CAST($ts AS TIMESTAMP) AS ts,
                         11::DOUBLE AS value, $labels::VARCHAR AS labels)
            TO '{{escapedPath}}' (FORMAT PARQUET)
            """, [new DuckDBParameter("ts", midnight.UtcDateTime), new DuckDBParameter("labels", apiA)]);
        var executor = new PromqlExecutor(_connectionManager, new LocalOnlyResolver(_connectionManager, parquet),
            SystemSettingsProvider.FileOnly(new SystemOptions()));
        var query = $"{op} by (service, region)(1, ranked_by)";
        var vector = await executor.ExecuteAsync(query, from, from.AddSeconds(1), null);
        var before = QueryCount();
        var matrix = await executor.ExecuteAsync(query, from, to, TimeSpan.FromSeconds(1));

        Assert.Equal(3, vector.Result.Count);
        Assert.All(vector.Result.Concat(matrix.Result), item => Assert.Equal("ranked_by", item.Metric["__name__"]));
        Assert.Equal(new[] { (firstApiHost, firstApi), ("api-west", 5d), (workerHost, worker) }.OrderBy(point => point.Item1),
            vector.Result.Select(item => (item.Metric["host"], item.Value!.Value.Value)).OrderBy(point => point.Item1));
        var completed = from.AddMilliseconds(999);
        var expected = new[] { (completed, firstApiHost, firstApi), (completed, "api-west", 5d), (completed, workerHost, worker),
            (to.AddMilliseconds(-1), lastApiHost, lastApi) };
        Assert.Equal(expected.OrderBy(point => point.Item1).ThenBy(point => point.Item2), matrix.Result
            .SelectMany(item => item.Values.Select(point => (point.Time, item.Metric["host"], point.Value)))
            .OrderBy(point => point.Time).ThenBy(point => point.Item2));
        Assert.Equal(1, QueryCount() - before);
    }

    [Fact]
    public async Task RankedBy_BatchesRateAcrossWindowsAndRanksEachService()
    {
        var from = new DateTimeOffset(DateTime.UtcNow.Date.AddHours(12), TimeSpan.Zero);
        var table = TimeTables.Name(TimeTables.MetricsPrefix, from);
        await _connectionManager.ExecuteWriteAsync($$"""
            INSERT INTO {{table}} (name, ts, value, labels, kind)
            SELECT 'ranked_by_rate', CAST($ts AS TIMESTAMP) + slot * INTERVAL '1 second', slot * scale, labels, 'counter'
            FROM range(131) AS samples(slot), (VALUES
                (0, 6,  '{"service":"api","host":"a"}'),
                (1, 9,  '{"service":"api","host":"b"}'),
                (0, 3,  '{"service":"worker","host":"c"}'),
                (1, 12, '{"service":"worker","host":"d"}')
            ) AS series(first_slot, scale, labels)
            WHERE slot >= first_slot
            """, [new DuckDBParameter("ts", from.UtcDateTime)]);
        var end = from.AddMilliseconds(130500);
        var before = QueryCount();
        var matrix = await _executor.ExecuteAsync("topk by (service)(1, rate(ranked_by_rate[3s]))", from, end, TimeSpan.FromSeconds(1));

        Assert.Equal(4, matrix.Result.Count);
        foreach (var (service, first, second, switchAt, earlyValue, fullValue) in new[]
        {
            ("api", "a", "b", 3, 2d, 6d),
            ("worker", "c", "d", 2, 1d, 8d),
        })
        {
            var points = matrix.Result.Where(item => item.Metric["service"] == service)
                .SelectMany(item => item.Values.Select(point => (point.Time, item.Metric["host"], point.Value))).OrderBy(point => point.Time).ToArray();
            Assert.Equal(131, points.Length);
            for (var i = 0; i < points.Length; i++)
            {
                var stamp = (i == 130 ? end : from.AddSeconds(i + 1)).AddMilliseconds(-1);
                var value = i < switchAt ? i * earlyValue : fullValue;
                if (service == "worker" && i == 2)
                {
                    value = 4d;
                }

                Assert.Equal((stamp, i < switchAt ? first : second, value), points[i]);
            }
        }

        Assert.Equal(2, QueryCount() - before);
    }

    [Theory]
    [InlineData("topk", double.PositiveInfinity, double.NegativeInfinity)]
    [InlineData("bottomk", double.NegativeInfinity, double.PositiveInfinity)]
    public async Task Rankings_PlaceNanAfterComparableSamples(string op, double first, double second)
    {
        var from = new DateTimeOffset(DateTime.UtcNow.Date.AddHours(12), TimeSpan.Zero);
        Insert("rank_special", from, double.NaN, """{"host":"nan","service":"api"}""");
        Insert("rank_special", from, double.NegativeInfinity, """{"host":"low","service":"api"}""");
        Insert("rank_special", from, double.PositiveInfinity, """{"host":"high","service":"api"}""");
        foreach (var grouping in new[] { string.Empty, " by (service)", " without (host)" })
        {
            var vector = await _executor.ExecuteAsync($"{op}{grouping}(3, rank_special)", from, from.AddSeconds(1), null);
            Assert.Equal(3, vector.Result.Count);
            Assert.Equal(first, vector.Result[0].Value!.Value.Value);
            Assert.Equal(second, vector.Result[1].Value!.Value.Value);
            Assert.Equal("nan", vector.Result[2].Metric["host"]);
            Assert.True(double.IsNaN(vector.Result[2].Value!.Value.Value));
            var matrix = await _executor.ExecuteAsync($"{op}{grouping}(2, rank_special)", from, from.AddSeconds(2), TimeSpan.FromSeconds(1));
            Assert.Equal([first, second], matrix.Result.Select(series => Assert.Single(series.Values).Value));
        }
    }

    [Fact]
    public async Task RankedBy_UsesMetricNameAndHandlesMissingGroupKeys()
    {
        var from = new DateTimeOffset(DateTime.UtcNow.Date.AddHours(12), TimeSpan.Zero);
        Insert("rank_metric_a", from, 10, """{"host":"a","service":1}""");
        Insert("rank_metric_a", from, 9, """{"host":"a-missing"}""");
        Insert("rank_metric_a", from, 8, """{"host":"a-malformed","service":{""");
        Insert("rank_metric_a", from, 7, """{"host":"a-empty","service":""}""");
        Insert("rank_metric_a", from, 20, """{"host":"b","__name__":"stored_other"}""");
        Insert("rank_metric_a", from, 6, """{"host":"same-name","__name__":"rank_metric_a"}""");
        var query = """topk by (__name__, service)(1, rank_metric_a{host=~".*"})""";
        var vector = await _executor.ExecuteAsync(query, from, from.AddSeconds(1), null);

        Assert.Equal(3, vector.Result.Count);
        Assert.Equal(["a", "a-empty", "b"], vector.Result.Select(item => item.Metric["host"]).Order());
        Assert.Equal(2, vector.Result.Count(item => item.Metric["__name__"] == "rank_metric_a"));
        Assert.Single(vector.Result, item => item.Metric["__name__"] == "stored_other");
    }

    [Fact]
    public async Task NestedBy_KeepsExactLabelsEvenWhenTheirNamesMatchSqlColumns()
    {
        var from = new DateTimeOffset(DateTime.UtcNow.Date.AddHours(12), TimeSpan.Zero);
        const string labels = """{"name":"named","labels":"{\"region\":\"west\"}","value":"tag","bucket":"west","Host":"Upper","host":"lower"}""";
        Insert("nested_by", from, 2, labels);
        Insert("nested_by", from.AddSeconds(1), 5, labels);
        const string expression =
            "max by (host, Host, bucket, value, labels, name)(sum by (name, labels, value, bucket, Host, host)(nested_by))";

        var vector = await _executor.ExecuteAsync(expression, from, from.AddSeconds(2), null);
        var matrix = await _executor.ExecuteAsync(expression, from, from.AddSeconds(2), TimeSpan.FromSeconds(1));

        Assert.Equal((from.AddMilliseconds(1999), 5d), Assert.Single(vector.Result).Value);
        var series = Assert.Single(matrix.Result);
        Assert.Equal([(from.AddMilliseconds(999), 2d), (from.AddMilliseconds(1999), 5d)], series.Values);
        foreach (var projected in new[] { Assert.Single(vector.Result), series })
        {
            Assert.Equal(6, projected.Metric.Count);
            Assert.Equal("named", projected.Metric["name"]);
            Assert.Equal("""{"region":"west"}""", projected.Metric["labels"]);
            Assert.Equal("tag", projected.Metric["value"]);
            Assert.Equal("west", projected.Metric["bucket"]);
            Assert.Equal("Upper", projected.Metric["Host"]);
            Assert.Equal("lower", projected.Metric["host"]);
        }
    }

    [Theory]
    [InlineData("sum", 10d, 14d)]
    [InlineData("avg", 5d, 7d)]
    [InlineData("min", 3d, 5d)]
    [InlineData("max", 7d, 9d)]
    [InlineData("count", 2d, 2d)]
    public async Task NestedBy_AggregatesOnlyLabelsRetainedByTheInnerExpression(string operation, double first, double last)
    {
        var from = new DateTimeOffset(DateTime.UtcNow.Date.AddHours(12), TimeSpan.Zero);
        Insert("nested_by", from, 3, """{"service":"edge","host":"a","discarded":"red"}""");
        Insert("nested_by", from, 7, """{"service":"edge","host":"b","discarded":"green"}""");
        Insert("nested_by", from.AddSeconds(1), 5, """{"service":"edge","host":"a","discarded":"red"}""");
        Insert("nested_by", from.AddSeconds(1), 9, """{"service":"edge","host":"b","discarded":"green"}""");
        Insert("nested_by", from.AddSeconds(1), 21, """{"host":"c","discarded":"blue"}""");
        var to = from.AddMilliseconds(1500);
        var expression = $"{operation} by (discarded, service)(sum by (host, service)(nested_by))";

        var result = await _executor.ExecuteAsync(expression, from, to, TimeSpan.FromSeconds(1));

        Assert.Equal(2, result.Result.Count);
        var edge = Assert.Single(result.Result, item => item.Metric.ContainsKey("service"));
        Assert.Equal("edge", edge.Metric["service"]);
        Assert.Single(edge.Metric);
        Assert.Equal([(from.AddMilliseconds(999), first), (to.AddMilliseconds(-1), last)], edge.Values);
        var missing = Assert.Single(result.Result, item => item.Metric.Count == 0);
        Assert.Equal((to.AddMilliseconds(-1), operation == "count" ? 1d : 21d), Assert.Single(missing.Values));
    }

    [Theory]
    [InlineData("max by (service)(sum without (host)(sum by (service, host)(nested_by)))", "service", 8d)]
    [InlineData("max by (service)(topk by (service)(1, sum by (service, host)(nested_by)))", "service", 5d)]
    [InlineData("count by (discarded)(max by (service)(sum by (service, host)(nested_by)))", null, 1d)]
    public async Task NestedBy_ComposesAcrossProjectedAndRawLabelPlans(string expression, string? outputLabel, double value)
    {
        var from = new DateTimeOffset(DateTime.UtcNow.Date.AddHours(12), TimeSpan.Zero);
        Insert("nested_by", from, 3, """{"service":"edge","host":"a","discarded":"red"}""");
        Insert("nested_by", from, 5, """{"service":"edge","host":"b","discarded":"green"}""");
        var to = from.AddSeconds(1);

        var result = await _executor.ExecuteAsync(expression, from, to, null);
        var empty = await _executor.ExecuteAsync(expression, to, to.AddSeconds(1), null);

        var point = Assert.Single(result.Result);
        Assert.Equal((to.AddMilliseconds(-1), value), point.Value);
        if (outputLabel == null)
        {
            Assert.Empty(point.Metric);
        }
        else
        {
            Assert.Equal("edge", point.Metric[outputLabel]);
            Assert.Single(point.Metric);
        }

        Assert.Empty(empty.Result);
    }

    [Theory]
    [InlineData("sum", "value", 18d, 24d)]
    [InlineData("sum by ()", "VALUE", 18d, 24d)]
    [InlineData("avg", "Value", 6d, 8d)]
    [InlineData("min", "value", 2d, 4d)]
    [InlineData("max", "Value", 10d, 12d)]
    [InlineData("count", "value", 3d, 3d)]
    public async Task UngroupedAggregate_UsesNumericColumnWhenInnerProjectsAValueLabel(
        string operation, string labelName, double first, double last)
    {
        var from = new DateTimeOffset(DateTime.UtcNow.Date.AddHours(12), TimeSpan.Zero);
        var to = from.AddSeconds(129.5);
        string[] labels =
        [
            $$"""{"host":"a","{{labelName}}":"300","bucket":"edge","tag0":"first"}""",
            $$"""{"host":"b","{{labelName}}":"500","bucket":"api","tag0":"second"}""",
            """{"host":"c","bucket":"edge","tag0":"third"}""",
        ];
        for (var i = 0; i < labels.Length; i++)
        {
            Insert("outer_numeric", from.AddMilliseconds(100), 2 + i * 4, labels[i]);
            Insert("outer_numeric", from.AddSeconds(129.1), 4 + i * 4, labels[i]);
        }

        var expression = $"{operation}(max by (bucket,{labelName},host,tag0)(outer_numeric))";
        var vector = await _executor.ExecuteAsync(expression, from, to, null);
        var before = QueryCount();
        var matrix = await _executor.ExecuteAsync(expression, from, to, TimeSpan.FromSeconds(1));

        var instant = Assert.Single(vector.Result);
        Assert.Empty(instant.Metric);
        Assert.Equal((to.AddMilliseconds(-1), last), instant.Value);
        var range = Assert.Single(matrix.Result);
        Assert.Empty(range.Metric);
        Assert.Equal([(from.AddMilliseconds(999), first), (to.AddMilliseconds(-1), last)], range.Values);
        Assert.Equal(2, QueryCount() - before);
    }

    [Fact]
    public async Task UngroupedAggregate_UsesNumericRateValuesAcrossColdAndHotSamples()
    {
        var midnight = new DateTimeOffset(DateTime.UtcNow.Date.AddDays(1), TimeSpan.Zero);
        var from = midnight.AddSeconds(-1);
        var to = midnight.AddMilliseconds(400);
        Insert("outer_rate", midnight.AddMilliseconds(100), 4d, """{"host":"a","value":"label","bucket":"edge"}""");
        Insert("outer_rate", midnight.AddMilliseconds(200), 8d, """{"host":"b","value":"label","bucket":"edge"}""");
        var parquet = Path.Combine(_tempDirectory, "outer-rate.parquet");
        var escapedPath = parquet.Replace("'", "''", StringComparison.Ordinal);
        await _connectionManager.ExecuteWriteAsync($$"""
            COPY (SELECT 'outer_rate' AS name, CAST($ts AS TIMESTAMP) AS ts, value, labels
                  FROM (VALUES (1::DOUBLE, '{"host":"a","value":"label","bucket":"edge"}'),
                               (2::DOUBLE, '{"host":"b","value":"label","bucket":"edge"}')) AS fixture(value, labels))
            TO '{{escapedPath}}' (FORMAT PARQUET)
            """, [new DuckDBParameter("ts", from.AddMilliseconds(500).UtcDateTime)]);
        var executor = new PromqlExecutor(_connectionManager, new LocalOnlyResolver(_connectionManager, parquet),
            SystemSettingsProvider.FileOnly(new SystemOptions()));

        var result = await executor.ExecuteAsync(
            "sum(max by (value,host,bucket)(rate(outer_rate[3s])))", from, to, TimeSpan.FromSeconds(1));

        var series = Assert.Single(result.Result);
        Assert.Empty(series.Metric);
        Assert.Equal([(midnight.AddMilliseconds(-1), 0d), (to.AddMilliseconds(-1), 3d)], series.Values);
    }

    [Fact]
    public async Task NestedAggregate_ReturnsWideIntegerValuesAsPromqlSamples()
    {
        var from = new DateTimeOffset(DateTime.UtcNow.Date.AddHours(12), TimeSpan.Zero);
        var to = from.AddSeconds(2);
        Insert("integer_fixture", from, 3, """{"region":"east","host":"a"}""");
        Insert("integer_fixture", from, 1, """{"region":"east","host":"b"}""");
        Insert("integer_fixture", from.AddSeconds(1), 4, """{"region":"east","host":"a"}""");
        const string expression = "sum by (region)(count by (region,host)(integer_fixture))";

        var vector = await _executor.ExecuteAsync(expression, from, to, null);
        var matrix = await _executor.ExecuteAsync(expression, from, to, TimeSpan.FromSeconds(1));

        var point = Assert.Single(vector.Result);
        Assert.Equal("east", point.Metric["region"]);
        Assert.Equal((to.AddMilliseconds(-1), 2d), point.Value);
        var series = Assert.Single(matrix.Result);
        Assert.Equal("east", series.Metric["region"]);
        Assert.Equal([(from.AddMilliseconds(999), 2d), (to.AddMilliseconds(-1), 1d)], series.Values);
    }

    [Fact]
    public async Task NestedRange_LeavesRateWithoutAnExplicitWindowOnThePerBucketPath()
    {
        var from = new DateTimeOffset(DateTime.UtcNow.Date.AddHours(12), TimeSpan.Zero);
        Insert("nested_fallback", from, 1, """{"host":"a"}""");
        Insert("nested_fallback", from.AddMilliseconds(500), 5, """{"host":"a"}""");
        Insert("nested_fallback", from.AddSeconds(1), 6, """{"host":"a"}""");
        Insert("nested_fallback", from.AddMilliseconds(1500), 9, """{"host":"a"}""");
        var before = QueryCount();

        var result = await _executor.ExecuteAsync(
            "sum(sum by (host)(rate(nested_fallback)))", from, from.AddSeconds(2), TimeSpan.FromSeconds(1));

        Assert.Equal([(from.AddMilliseconds(999), 4d), (from.AddMilliseconds(1999), 3d)], Assert.Single(result.Result).Values);
        Assert.Equal(2, QueryCount() - before);
    }

    [Theory]
    [InlineData("sum by (bucket)(topk by (bucket)(1, max by (bucket, host, value)(nested_batch offset 1d)))")]
    [InlineData("bottomk without (host, value)(1, max by (bucket, host, value)(nested_batch offset 1d))")]
    [InlineData("max by (bucket)(sum without (host, value)(sum by (bucket, host, value)(rate(nested_batch[3s] offset 1d))))")]
    [InlineData("sum(count by (bucket)(max by (bucket, host, value)(nested_batch offset 1d)))")]
    [InlineData("topk(1, max by (bucket, host)(nested_batch offset 1d))")]
    public async Task NestedRange_BatchesAllLevelsAcrossColdDataAndPreservesPerBucketResults(string expression)
    {
        var midnight = new DateTimeOffset(DateTime.UtcNow.Date.AddDays(1), TimeSpan.Zero);
        var dataFrom = midnight.AddSeconds(-128);
        var from = dataFrom.AddDays(1);
        var to = from.AddSeconds(130.5);
        var step = TimeSpan.FromSeconds(1);
        foreach (var second in new[] { 0, 126, 127, 128, 130 })
        {
            Insert("nested_batch", dataFrom.AddSeconds(second).AddMilliseconds(150), 3d * second, """{"bucket":"edge","host":"a","value":"tag"}""");
            Insert("nested_batch", dataFrom.AddSeconds(second).AddMilliseconds(200), 3d * second + 3, """{"bucket":"edge","host":"b","value":"tag"}""");
            Insert("nested_batch", dataFrom.AddSeconds(second).AddMilliseconds(100), 3d * second + 9, """{"bucket":"cloud","host":"c","value":"tag"}""");
        }

        Insert("nested_batch", dataFrom.AddSeconds(130.6), 999d, """{"bucket":"outside","host":"x","value":"tag"}""");
        var parquet = Path.Combine(_tempDirectory, "nested-batch.parquet");
        var escapedPath = parquet.Replace("'", "''", StringComparison.Ordinal);
        await _connectionManager.ExecuteWriteAsync($$"""
            COPY (SELECT 'nested_batch' AS name, CAST($ts AS TIMESTAMP) AS ts,
                         399::DOUBLE AS value, '{"bucket":"edge","host":"a","value":"tag"}' AS labels)
            TO '{{escapedPath}}' (FORMAT PARQUET)
            """, [new DuckDBParameter("ts", dataFrom.AddSeconds(127.6).UtcDateTime)]);
        var executor = new PromqlExecutor(_connectionManager, new LocalOnlyResolver(_connectionManager, parquet),
            SystemSettingsProvider.FileOnly(new SystemOptions()));

        var before = QueryCount();
        var actual = await executor.ExecuteAsync(expression, from, to, step);
        var actualQueries = QueryCount() - before;
        before = QueryCount();
        // 亚微秒请求走逐桶路径，样本均离边界足够远。
        var expected = await executor.ExecuteAsync(expression, from.AddTicks(1), to.AddTicks(1), step);

        Assert.NotEmpty(expected.Result);
        Assert.Equal(expected.Result.Count, actual.Result.Count);
        foreach (var series in expected.Result)
        {
            var match = Assert.Single(actual.Result, candidate => candidate.Metric.Count == series.Metric.Count
                && series.Metric.All(label => candidate.Metric.GetValueOrDefault(label.Key) == label.Value));
            Assert.Equal(series.Values.Select(point => (point.Time.AddTicks(-1), point.Value)), match.Values);
        }

        Assert.Equal(131, QueryCount() - before);
        Assert.Equal(2, actualQueries);
    }

    [Fact]
    public async Task RankedBy_KeepsNestedProjectedLabels()
    {
        var from = new DateTimeOffset(DateTime.UtcNow.Date.AddHours(12), TimeSpan.Zero);
        Insert("rank_projected", from, 4, """{"host":"a","service":"api","value":"first"}""");
        Insert("rank_projected", from, 7, """{"host":"b","service":"api","value":"second"}""");
        var query = "topk by (service)(1, sum by (service, host, value)(rank_projected))";
        var result = await _executor.ExecuteAsync(query, from, from.AddSeconds(1), null);

        var point = Assert.Single(result.Result);
        Assert.Equal(7d, point.Value!.Value.Value);
        Assert.Equal("b", point.Metric["host"]);
        Assert.Equal("api", point.Metric["service"]);
        Assert.Equal("second", point.Metric["value"]);
        Assert.Equal(3, point.Metric.Count);
    }

    [Fact]
    public async Task CanonicalSeries_PicksOneLatestSampleFromHotAndColdData()
    {
        var midnight = new DateTimeOffset(DateTime.UtcNow.Date.AddDays(1), TimeSpan.Zero);
        var from = midnight.AddMilliseconds(-750);
        var to = midnight.AddMilliseconds(900);
        const string rawA = """{"host":"a","region":"east"}""";
        const string rawB = """{"region":"east","host":"a"}""";
        Insert("canonical_fixture", from.AddMilliseconds(50), 50, rawA);
        Insert("canonical_fixture", midnight.AddMilliseconds(100), 18, rawA);
        Insert("canonical_fixture", midnight.AddMilliseconds(500), 1, rawB);
        var parquet = Path.Combine(_tempDirectory, "canonical-labels.parquet");
        var escapedPath = parquet.Replace("'", "''", StringComparison.Ordinal);
        await _connectionManager.ExecuteWriteAsync($$"""
            COPY (
                SELECT 'canonical_fixture' AS name, CAST($ts AS TIMESTAMP) + offset_ms * INTERVAL '1 millisecond' AS ts,
                       sample::DOUBLE AS value, labels
                FROM (VALUES (0, 10, $labels_b), (200, NULL, $labels_b), (600, 2, $labels_a)) v(offset_ms, sample, labels)
            ) TO '{{escapedPath}}' (FORMAT PARQUET)
            """, [new DuckDBParameter("ts", midnight.UtcDateTime), new DuckDBParameter("labels_a", rawA), new DuckDBParameter("labels_b", rawB)]);
        var executor = new PromqlExecutor(_connectionManager, new LocalOnlyResolver(_connectionManager, parquet),
            SystemSettingsProvider.FileOnly(new SystemOptions()));

        var instant = await executor.ExecuteAsync("canonical_fixture", from, to, null);
        var point = Assert.Single(instant.Result);
        Assert.Equal((to.AddMilliseconds(-1), 2d), point.Value);
        var before = QueryCount();
        var matrix = await executor.ExecuteAsync("canonical_fixture", from, to, TimeSpan.FromSeconds(1));

        var series = Assert.Single(matrix.Result);
        Assert.Equal("a", series.Metric["host"]);
        Assert.Equal("east", series.Metric["region"]);
        Assert.Equal([(from.AddMilliseconds(999), 18d), (to.AddMilliseconds(-1), 2d)], series.Values);
        Assert.Equal(1, QueryCount() - before);
    }

    [Fact]
    public async Task CanonicalSeries_MergesRateExtremaAcrossRawLabelsAndBatches()
    {
        var from = new DateTimeOffset(DateTime.UtcNow.Date.AddHours(12), TimeSpan.Zero);
        var to = from.AddMilliseconds(130500);
        var step = TimeSpan.FromSeconds(1);
        var window = TimeSpan.FromMilliseconds(2500);
        var input = new (int Offset, double Value, string Labels)[]
        {
            (0, 10d, """{"host":"a","region":"east"}"""),
            (500, 18d, """{"region":"east","host":"a"}"""),
            (1700, 15d, """{"host":"a","region":"east"}"""),
            (127200, 2d, """{"region":"east","host":"a"}"""),
            (128100, 24d, """{"host":"a","region":"east"}"""),
            (129200, 4d, """{"region":"east","host":"a"}"""),
            (130300, 60d, """{"host":"a","region":"east"}"""),
            (130500, 999d, """{"region":"east","host":"a"}"""),
        };
        foreach (var (offset, value, labels) in input)
        {
            Insert("canonical_rate", from.AddMilliseconds(offset), value, labels);
        }

        var instant = await _executor.ExecuteAsync("rate(canonical_rate[2500ms])", from, from.AddSeconds(1), null);
        Assert.Equal(4d, Assert.Single(instant.Result).Value!.Value.Value);
        var before = QueryCount();
        var matrix = await _executor.ExecuteAsync("rate(canonical_rate[2500ms])", from, to, step);
        var item = Assert.Single(matrix.Result);
        Assert.Equal("east", item.Metric["region"]);
        Assert.Equal(ExpectedRates(input.Select(sample => (from.AddMilliseconds(sample.Offset), sample.Value)).ToArray(), from, to, step, window), item.Values);
        Assert.Equal(2, QueryCount() - before);
    }

    [Theory]
    [InlineData("count(canonical_aggregate)", 2d)]
    [InlineData("sum(canonical_aggregate)", 48d)]
    [InlineData("topk(1, canonical_aggregate)", 30d)]
    public async Task CanonicalSeries_AggregatesLogicalSeriesAfterSelection(string expression, double expected)
    {
        var from = new DateTimeOffset(DateTime.UtcNow.Date.AddHours(12), TimeSpan.Zero);
        Insert("canonical_aggregate", from, 50, """{"region":"east","host":"a"}""");
        Insert("canonical_aggregate", from.AddMilliseconds(500), 18, """{"host":"a","region":"east"}""");
        Insert("canonical_aggregate", from.AddMilliseconds(600), 30, """{"host":"b","region":"east"}""");

        var vector = await _executor.ExecuteAsync(expression, from, from.AddSeconds(1), null);
        var matrix = await _executor.ExecuteAsync(expression, from, from.AddSeconds(2), TimeSpan.FromSeconds(1));

        Assert.Equal(expected, Assert.Single(vector.Result).Value!.Value.Value);
        Assert.Equal((from.AddMilliseconds(999), expected), Assert.Single(Assert.Single(matrix.Result).Values));
    }

    [Fact]
    public async Task CanonicalSeries_KeepsHistoricalDuplicateKeysDistinct()
    {
        var from = new DateTimeOffset(DateTime.UtcNow.Date.AddHours(12), TimeSpan.Zero);
        Insert("canonical_legacy", from, 2, """{"host":"old","host":"a","region":"east"}""");
        Insert("canonical_legacy", from.AddMilliseconds(300), 8, """{"region":"east","host":"a"}""");
        var instant = await _executor.ExecuteAsync("canonical_legacy", from, from.AddSeconds(1), null);

        Assert.Equal([2d, 8d], instant.Result.Select(series => series.Value!.Value.Value).Order());
        Assert.All(instant.Result, series => Assert.Equal("a", series.Metric["host"]));
    }

    [Theory]
    [InlineData("""host="a" """, 8, 10, 12)]
    [InlineData("""host!="old" """, 8, 10, 12)]
    [InlineData("""host=~"^a$",region="east" """, 8, 10, 12)]
    [InlineData("""host!~"(old|other)",region!="west" """, 8, 10, 12)]
    public async Task DuplicateLabels_MatchTheLastStringReturnedInTheResponse(string matchers, params int[] expected)
    {
        var from = new DateTimeOffset(DateTime.UtcNow.Date.AddHours(12), TimeSpan.Zero);
        Insert("duplicate_match", from, 10,
            """{"Host":"upper","host":"old","host":false,"ho\u0073t":"a","host":null,"region":"east"}""");
        Insert("duplicate_match", from, 12, """{"host":"old","host":"a","host":17,"region":"east"}""");
        Insert("duplicate_match", from, 8, """{"host":"a","region":"east"}""");
        Insert("duplicate_match", from, 5, """{"host":"old","region":"east"}""");
        Insert("duplicate_match", from, 6, """{"host":"old","role":"a","region":"east"}""");

        var result = await _executor.ExecuteAsync($"duplicate_match{{{matchers}}}", from, from.AddSeconds(1), null);

        Assert.Equal(expected.Select(value => (double)value), result.Result.Select(series => series.Value!.Value.Value).Order());
        Assert.All(result.Result, series => Assert.Equal("a", series.Metric["host"]));
    }

    [Theory]
    [InlineData("sum by (host)(duplicate_group)", 18d)]
    [InlineData("topk by (host)(1, duplicate_group)", 10d)]
    [InlineData("sum without (region)(duplicate_group)", 18d)]
    public async Task DuplicateLabels_UseTheSameGroupingKeyForByRankingAndWithout(string expression, double expected)
    {
        var from = new DateTimeOffset(DateTime.UtcNow.Date.AddHours(12), TimeSpan.Zero);
        var to = from.AddSeconds(2);
        const string duplicated = """{"host":"old","host":"a","host":null,"region":"east"}""";
        foreach (var time in new[] { from, from.AddSeconds(1) })
        {
            Insert("duplicate_group", time, 10, duplicated);
            Insert("duplicate_group", time, 8, """{"host":"a","region":"east"}""");
            Insert("duplicate_group", time, 5, """{"host":"old","region":"east"}""");
        }

        var result = await _executor.ExecuteAsync(expression, from, to, TimeSpan.FromSeconds(1));

        Assert.Equal(2, result.Result.Count);
        var actual = Assert.Single(result.Result, series => series.Metric.GetValueOrDefault("host") == "a");
        var old = Assert.Single(result.Result, series => series.Metric.GetValueOrDefault("host") == "old");
        Assert.Equal([(from.AddMilliseconds(999), expected), (to.AddMilliseconds(-1), expected)], actual.Values);
        Assert.Equal([5d, 5d], old.Values.Select(point => point.Value));
    }

    [Fact]
    public async Task DuplicateLabels_MatchMetricNameUsingTheLastString()
    {
        var from = new DateTimeOffset(DateTime.UtcNow.Date.AddHours(12), TimeSpan.Zero);
        var to = from.AddSeconds(1);
        Insert("duplicate_name", from, 2d, """{"__name__":7,"__name__":"alias","__name__":false}""");
        Insert("duplicate_name", from, 3d, """{"__name__":7,"__name__":false}""");

        var alias = await _executor.ExecuteAsync("""duplicate_name{__name__="alias"}""", from, to, null);
        var source = await _executor.ExecuteAsync("""duplicate_name{__name__="duplicate_name"}""", from, to, null);

        Assert.Equal(2d, Assert.Single(alias.Result).Value!.Value.Value);
        Assert.Equal(3d, Assert.Single(source.Result).Value!.Value.Value);
    }

    [Fact]
    public async Task DuplicateLabels_SelectColdAndHotRateSamplesUsingTheLastString()
    {
        var midnight = new DateTimeOffset(DateTime.UtcNow.Date.AddDays(1), TimeSpan.Zero);
        var from = midnight.AddSeconds(-1);
        var to = midnight.AddMilliseconds(400);
        const string labels = """{"host":"old","host":"a","host":null,"role":"core"}""";
        Insert("duplicate_rate", midnight.AddMilliseconds(100), 7d, labels);
        var parquet = Path.Combine(_tempDirectory, "duplicate-rate.parquet");
        var escapedPath = parquet.Replace("'", "''", StringComparison.Ordinal);
        await _connectionManager.ExecuteWriteAsync($$"""
            COPY (SELECT 'duplicate_rate' AS name, CAST($ts AS TIMESTAMP) AS ts, 1::DOUBLE AS value, $labels AS labels)
            TO '{{escapedPath}}' (FORMAT PARQUET)
            """, [new DuckDBParameter("ts", from.AddMilliseconds(500).UtcDateTime), new DuckDBParameter("labels", labels)]);
        var executor = new PromqlExecutor(_connectionManager, new LocalOnlyResolver(_connectionManager, parquet),
            SystemSettingsProvider.FileOnly(new SystemOptions()));

        var result = await executor.ExecuteAsync(
            """rate(duplicate_rate{host=~"a|b",role="core"}[3s])""", from, to, TimeSpan.FromSeconds(1));

        var series = Assert.Single(result.Result);
        Assert.Equal("a", series.Metric["host"]);
        Assert.Equal([(midnight.AddMilliseconds(-1), 0d), (to.AddMilliseconds(-1), 2d)], series.Values);
    }

    [Theory]
    [InlineData("cache_fixture")]
    [InlineData("topk(3, cache_fixture)")]
    public async Task RangeSeries_ReusesIdentityAcrossRawAliasesAndBatches(string expression)
    {
        var from = new DateTimeOffset(DateTime.UtcNow.Date.AddHours(12), TimeSpan.Zero);
        var to = from.AddMilliseconds(130500);
        Insert("cache_fixture", from, 1, "invalid-a");
        Insert("cache_fixture", from.AddSeconds(1), 2, "[]");
        Insert("cache_fixture", from.AddSeconds(128), 3, "invalid-a");
        Insert("cache_fixture", from.AddSeconds(129), 4, """{"host":"a"}""");
        Insert("cache_fixture", from.AddSeconds(130), 5, """{"host":"A"}""");
        var before = QueryCount();
        var result = await _executor.ExecuteAsync(expression, from, to, TimeSpan.FromSeconds(1));

        Assert.Equal(3, result.Result.Count);
        Assert.Equal(2, QueryCount() - before);
        var historical = result.Result[0];
        Assert.Equal(new KeyValuePair<string, string>("__name__", "cache_fixture"), Assert.Single(historical.Metric));
        Assert.Equal([(from.AddMilliseconds(999), 1d), (from.AddMilliseconds(1999), 2d), (from.AddMilliseconds(128999), 3d)], historical.Values);
        Assert.Equal(["a", "A"], result.Result.Skip(1).Select(series => series.Metric["host"]));
        Assert.Equal((to.AddMilliseconds(-1), 5d), Assert.Single(result.Result[^1].Values));

        var again = await _executor.ExecuteAsync(expression, from, to, TimeSpan.FromSeconds(1));
        Assert.NotSame(historical.Metric, again.Result[0].Metric);
        Assert.Equal(historical.Values, again.Result[0].Values);
    }

    private static List<(DateTimeOffset Time, double Value)> ExpectedRates(
        (DateTimeOffset Time, double Value)[] samples, DateTimeOffset from, DateTimeOffset to, TimeSpan step, TimeSpan window)
    {
        var values = new List<(DateTimeOffset Time, double Value)>();
        for (var bucket = from; bucket < to; bucket += step)
        {
            var end = bucket + step < to ? bucket + step : to;
            var start = end - window < from ? from : end - window;
            var matches = samples.Where(sample => sample.Time >= start && sample.Time < end).ToArray();
            if (matches.Length > 0)
            {
                values.Add((end.AddMilliseconds(-1), (matches.Max(sample => sample.Value) - matches.Min(sample => sample.Value))
                    / Math.Max(1, (long)window.TotalSeconds)));
            }
        }

        return values;
    }

    private long QueryCount() => _connectionManager.Snapshot.Histograms
        .Single(histogram => histogram.Name == "sdata_store_query_lock_wait_seconds").Count;

    [Theory]
    [InlineData("sum by (Host, host, bucket, value, optional)(projected_reuse)")]
    [InlineData("sum by (Host, host, bucket, value, optional)(max by (Host, host, bucket, value, optional)(projected_reuse))")]
    public async Task RangeSeries_ReusesProjectedLabelsWithoutChangingTheirIdentity(string expression)
    {
        var from = new DateTimeOffset(DateTime.UtcNow.Date.AddHours(12), TimeSpan.Zero);
        var to = from.AddSeconds(129.5);
        var step = TimeSpan.FromSeconds(1);
        const string missing = """{"Host":"EDGE","host":"edge","bucket":"west","value":"entry"}""";
        const string empty = """{"Host":"EDGE","host":"edge","bucket":"west","value":"entry","optional":""}""";
        const string lowercase = """{"Host":"edge","host":"edge","bucket":"west","value":"entry"}""";
        Insert("projected_reuse", from, 1, missing);
        Insert("projected_reuse", from.AddSeconds(1), 2, empty);
        Insert("projected_reuse", from.AddSeconds(2), 3, lowercase);
        Insert("projected_reuse", from.AddSeconds(3), 4, missing);
        Insert("projected_reuse", from.AddSeconds(127), 5, empty);
        Insert("projected_reuse", from.AddSeconds(128), 6, missing);
        Insert("projected_reuse", from.AddSeconds(129), 7, lowercase);
        var before = QueryCount();

        var result = await _executor.ExecuteAsync(expression, from, to, step);

        Assert.Equal(2, QueryCount() - before);
        Assert.Equal(3, result.Result.Count);
        Assert.Equal(["EDGE", "EDGE", "edge"], result.Result.Select(series => series.Metric["Host"]));
        Assert.Equal([null, "", null], result.Result.Select(series => series.Metric.GetValueOrDefault("optional")));
        Assert.All(result.Result, series =>
        {
            Assert.Equal("edge", series.Metric["host"]);
            Assert.Equal("west", series.Metric["bucket"]);
            Assert.Equal("entry", series.Metric["value"]);
        });
        Assert.Equal([(from.AddMilliseconds(999), 1d), (from.AddMilliseconds(3999), 4d), (from.AddMilliseconds(128999), 6d)], result.Result[0].Values);
        Assert.Equal([(from.AddMilliseconds(1999), 2d), (from.AddMilliseconds(127999), 5d)], result.Result[1].Values);
        Assert.Equal([(from.AddMilliseconds(2999), 3d), (to.AddMilliseconds(-1), 7d)], result.Result[2].Values);

        result.Result[0].Metric["Host"] = "changed";
        var repeated = await _executor.ExecuteAsync(expression, from, to, step);
        Assert.Equal("EDGE", repeated.Result[0].Metric["Host"]);
        Assert.Equal(result.Result[0].Values, repeated.Result[0].Values);
    }

    [Theory]
    [InlineData("sum by (role)(historical_group)")]
    [InlineData("sum by (role)(max by (host, role)(historical_group))")]
    public async Task ByGrouping_TreatsNonStringValuesAsMissing(string expression)
    {
        var from = new DateTimeOffset(DateTime.UtcNow.Date.AddHours(12), TimeSpan.Zero);
        var inputs = new[]
        {
            ("""{"host":"a","role":17}""", 1d),
            ("""{"host":"b","role":true}""", 2d),
            ("""{"host":"c","role":{"site":"a"}}""", 4d),
            ("""{"host":"d","role":[1]}""", 8d),
            ("""{"host":"e","role":null}""", 16d),
            ("""{"host":"f"}""", 32d),
            ("""{"host":"g","role":"17"}""", 64d),
            ("""{"host":"h","role":"true"}""", 128d),
            ("""{"host":"i","role":"{\"site\":\"a\"}"}""", 256d),
            ("""{"host":"j","role":"[1]"}""", 512d),
            ("""{"host":"k","role":""}""", 1024d),
        };
        foreach (var (labels, value) in inputs)
        {
            Insert("historical_group", from, value, labels);
            Insert("historical_group", from.AddSeconds(1), value * 2, labels);
        }

        var to = from.AddSeconds(2);
        var vector = await _executor.ExecuteAsync(expression, from, to, null);
        var matrix = await _executor.ExecuteAsync(expression, from, to, TimeSpan.FromSeconds(1));

        Assert.Equal(6, vector.Result.Count);
        Assert.Equal(6, matrix.Result.Count);
        foreach (var (role, expected) in new[] { (null, 63d), ("17", 64d), ("true", 128d), ("""{"site":"a"}""", 256d), ("[1]", 512d), ("", 1024d) })
        {
            var instant = Assert.Single(vector.Result, series => series.Metric.GetValueOrDefault("role") == role);
            var range = Assert.Single(matrix.Result, series => series.Metric.GetValueOrDefault("role") == role);
            Assert.Equal((to.AddMilliseconds(-1), expected * 2), instant.Value);
            Assert.Equal([(from.AddMilliseconds(999), expected), (to.AddMilliseconds(-1), expected * 2)], range.Values);
        }
    }

    [Fact]
    public async Task ByGrouping_KeepsColdMalformedAndHotNonObjectSamples()
    {
        var midnight = new DateTimeOffset(DateTime.UtcNow.Date.AddDays(1), TimeSpan.Zero);
        var from = midnight.AddSeconds(-1);
        var to = midnight.AddMilliseconds(400);
        Insert("historical_group", midnight.AddMilliseconds(100), 8d, """[1,"x"]""");
        Insert("historical_group", midnight.AddMilliseconds(150), 16d, """{"service":"edge"}""");
        Insert("historical_group", midnight.AddMilliseconds(200), 32d, """{"service":null}""");
        var parquet = Path.Combine(_tempDirectory, "broken-group.parquet");
        var escapedPath = parquet.Replace("'", "''", StringComparison.Ordinal);
        await _connectionManager.ExecuteWriteAsync($$"""
            COPY (SELECT 'historical_group' AS name, CAST($ts AS TIMESTAMP) AS ts,
                         4::DOUBLE AS value, '{broken' AS labels)
            TO '{{escapedPath}}' (FORMAT PARQUET)
            """, [new DuckDBParameter("ts", from.AddMilliseconds(500).UtcDateTime)]);
        var executor = new PromqlExecutor(_connectionManager, new LocalOnlyResolver(_connectionManager, parquet),
            SystemSettingsProvider.FileOnly(new SystemOptions()));

        var vector = await executor.ExecuteAsync("sum by (service)(historical_group)", from, to, null);
        var matrix = await executor.ExecuteAsync("sum by (service)(historical_group)", from, to, TimeSpan.FromSeconds(1));

        Assert.Equal((to.AddMilliseconds(-1), 44d), Assert.Single(vector.Result, series => series.Metric.Count == 0).Value);
        Assert.Equal(2, matrix.Result.Count);
        var missing = Assert.Single(matrix.Result, series => series.Metric.Count == 0);
        Assert.Equal([(midnight.AddMilliseconds(-1), 4d), (to.AddMilliseconds(-1), 40d)], missing.Values);
        var edge = Assert.Single(matrix.Result, series => series.Metric.GetValueOrDefault("service") == "edge");
        Assert.Equal((to.AddMilliseconds(-1), 16d), Assert.Single(edge.Values));
    }

    [Fact]
    public async Task ByGrouping_UsesSourceMetricNameUnlessAStringLabelOverridesIt()
    {
        var from = new DateTimeOffset(DateTime.UtcNow.Date.AddHours(12), TimeSpan.Zero);
        var to = from.AddSeconds(1);
        Insert("historical_group", from, 2d, "{}");
        Insert("historical_group", from.AddMilliseconds(200), 3d, """{"__name__":17}""");
        Insert("historical_group", from, 5d, """{"__name__":"stored"}""");
        Insert("historical_group", from, 7d, """{"__name__":"\u0068istorical_group"}""");

        var result = await _executor.ExecuteAsync("sum by (__name__)(historical_group)", from, to, null);

        Assert.Equal(2, result.Result.Count);
        var original = Assert.Single(result.Result, series => series.Metric.GetValueOrDefault("__name__") == "historical_group");
        var stored = Assert.Single(result.Result, series => series.Metric.GetValueOrDefault("__name__") == "stored");
        Assert.Equal((to.AddMilliseconds(-1), 12d), original.Value);
        Assert.Equal((to.AddMilliseconds(-1), 5d), stored.Value);
    }

    [Fact]
    public async Task ByGrouping_MergesEquivalentJsonStringEscapes()
    {
        var from = new DateTimeOffset(DateTime.UtcNow.Date.AddHours(12), TimeSpan.Zero);
        var to = from.AddSeconds(2);
        Insert("historical_group", from, 2d, """{"host":"a","role":"\u0065dge\/api"}""");
        Insert("historical_group", from, 3d, """{"host":"b","role":"edge/api"}""");
        Insert("historical_group", from.AddSeconds(1), 8d, """{"host":"a","role":"\u0065dge\/api"}""");
        Insert("historical_group", from.AddSeconds(1), 13d, """{"host":"b","role":"edge/api"}""");

        var range = await _executor.ExecuteAsync("sum by (role)(historical_group)", from, to, TimeSpan.FromSeconds(1));

        var group = Assert.Single(range.Result);
        Assert.Equal("edge/api", group.Metric["role"]);
        Assert.Equal([(from.AddMilliseconds(999), 5d), (to.AddMilliseconds(-1), 21d)], group.Values);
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
    private sealed class LocalOnlyResolver(DuckDbConnectionManager manager, string? coldFile = null) : ITableResolver
    {
        public Task<ResolvedTables> ResolveAsync(DataDomain domain, DateTimeOffset from, DateTimeOffset to, string? searchKeyword = null, CancellationToken cancellationToken = default)
        {
            var tables = manager.GetDayTables(TimeTables.MetricsPrefix, from, to);
            return Task.FromResult(new ResolvedTables(tables, []) { ColdFiles = coldFile == null ? [] : [coldFile] });
        }
    }
}
