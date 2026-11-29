using global::Xunit;
using SData.Metrics.Promql;

namespace SData.Metrics.Tests;

/// <summary>
/// PromQL 子集解析测试（T710）：≥20 例（任务卡验收），覆盖选择器/匹配器/函数/聚合/offset/非法拒绝.
/// </summary>
public class PromqlParserTests
{
    private static PromqlNode Parse(string expr) => PromqlParser.Parse(expr);

    // ---------- 合法表达式 ----------

    [Theory]
    [InlineData("http_requests_total")]
    [InlineData("node_cpu_seconds_total")]
    [InlineData("_private:rate5m")]
    [InlineData("up{job=\"node\"}")]
    [InlineData(" up{job=\"node\"} \t\n")]
    [InlineData("up{job=\"node\",instance!=\"localhost:9100\"}")]
    [InlineData("up{job=~\"node|gateway\",env!~\"prod.*\"}")]
    [InlineData("rate(http_requests_total[5m])")]
    [InlineData("rate(up{job=\"api\"}[1h])")]
    [InlineData("rate(http_requests_total[30s] offset 5m)")]
    [InlineData("sum(http_requests_total)")]
    [InlineData("sum by (service) (rate(http_requests_total[5m]))")]
    [InlineData("sum without (instance) (rate(http_requests_total[5m]))")]
    [InlineData("avg by (service, route) (rate(http_requests_total[10m]))")]
    [InlineData("min(rate(node_memory_free_bytes[5m]))")]
    [InlineData("max(rate(node_memory_free_bytes[5m]))")]
    [InlineData("count(up)")]
    [InlineData("topk(3, rate(http_requests_total[5m]))")]
    [InlineData("topk by (service) (5, rate(http_requests_total[5m]))")]
    [InlineData("bottomk(2, rate(http_requests_total[5m]))")]
    [InlineData("count by (job) (up{env=\"prod\"})")]
    [InlineData("sum(rate(http_requests_total[1d] offset 1w))")]
    [InlineData("42")]
    [InlineData("rate(http_requests_total[1.5h])")]
    [InlineData("up{job=\"spaces in \\\"value\\\"\"}")]
    public void Parse_ValidExpressions_ReturnsExpectedShape(string expr)
    {
        var node = Parse(expr); // 不抛即通过

        // 关键形状抽查
        switch (expr)
        {
            case "http_requests_total":
                var selector = Assert.IsType<PromqlVectorSelector>(node);
                Assert.Equal("http_requests_total", selector.MetricName);
                Assert.Null(selector.Range);
                break;
            case "rate(http_requests_total[5m])":
                var call = Assert.IsType<PromqlCall>(node);
                Assert.Equal("rate", call.Function);
                var range = Assert.IsType<PromqlVectorSelector>(call.Argument);
                Assert.Equal(TimeSpan.FromMinutes(5), range.Range);
                break;
            case "topk(3, rate(http_requests_total[5m]))":
                var topk = Assert.IsType<PromqlAggregate>(node);
                Assert.Equal(3, topk.Param);
                Assert.Null(topk.GroupingLabels);
                break;
            case "sum by (service) (rate(http_requests_total[5m]))":
                var agg = Assert.IsType<PromqlAggregate>(node);
                Assert.Equal("sum", agg.Operator);
                Assert.Equal(["service"], agg.GroupingLabels);
                Assert.False(agg.Without);
                break;
            case "sum without (instance) (rate(http_requests_total[5m]))":
                var without = Assert.IsType<PromqlAggregate>(node);
                Assert.True(without.Without);
                Assert.Equal(["instance"], without.GroupingLabels);
                break;
            case "42":
                Assert.Equal(42, Assert.IsType<PromqlNumber>(node).Value);
                break;
        }
    }

    [Fact]
    public void Parse_LabelMatchers_PreserveOperators()
    {
        var node = Assert.IsType<PromqlVectorSelector>(Parse("m{a=\"1\",b!=\"2\",c=~\"r\",d!~\"n\"}"));
        Assert.Equal(4, node.Matchers.Count);
        Assert.Equal("=", node.Matchers[0].Operator);
        Assert.Equal("!=", node.Matchers[1].Operator);
        Assert.Equal("=~", node.Matchers[2].Operator);
        Assert.Equal("!~", node.Matchers[3].Operator);
    }

    [Theory]
    [InlineData("\"plain-é\"", "plain-é")]
    [InlineData("\"\"", "")]
    [InlineData("\"\\a\\b\\f\\n\\r\\t\\v\"", "\a\b\f\n\r\t\v")]
    [InlineData("'a\\'b\"c\\\\d'", "a'b\"c\\d")]
    [InlineData("\"a\\\"b'c\\\\d\"", "a\"b'c\\d")]
    [InlineData("\"\\101\\x42\\u0043\\U0001F600\"", "ABC😀")]
    [InlineData("\"\\xE4\\270\\xAD\\360\\x9F\\230\\x80\"", "中😀")]
    [InlineData("\"a\\000b\"", "a\0b")]
    [InlineData("`a\\n'\"b\r\nc`", "a\\n'\"b\r\nc")]
    public void StringLiteral_DecodesPromqlEscapes(string literal, string expected)
    {
        var selector = Assert.IsType<PromqlVectorSelector>(Parse($"m{{host={literal}}}"));

        Assert.Equal(expected, Assert.Single(selector.Matchers).Value);
    }

    [Theory]
    [InlineData("\"x\\q\"", 9, "转义")]
    [InlineData("\"x\\d\"", 9, "转义")]
    [InlineData("\"x\\x4\"", 9, "转义")]
    [InlineData("\"x\\400\"", 9, "转义")]
    [InlineData("\"x\\uD800\"", 9, "转义")]
    [InlineData("\"x\\U00110000\"", 9, "转义")]
    [InlineData("\"x\\UFFFFFFFF\"", 9, "转义")]
    [InlineData("\"x\\xE4\\xB8\"", 9, "UTF-8")]
    [InlineData("\"x\\xFF\"", 9, "UTF-8")]
    [InlineData("'x\\\"'", 9, "转义")]
    [InlineData("\"a\nb\"", 9, "未闭合")]
    [InlineData("`unclosed", 7, "未闭合")]
    public void StringLiteral_InvalidInputReportsLocation(string literal, int position, string message)
    {
        var error = Assert.Throws<PromqlParseException>(() => Parse($"m{{host={literal}}}"));

        Assert.Equal(position, error.Position);
        Assert.Contains(message, error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Parse_Offset_PreservedOnSelector()
    {
        var node = Assert.IsType<PromqlVectorSelector>(Parse("up offset 10m"));
        Assert.Equal(TimeSpan.FromMinutes(10), node.Offset);
        Assert.Null(node.Range);
    }

    [Theory]
    [InlineData("2.5ms", 25_000L)]
    [InlineData("100e-3s", 1_000_000L)]
    [InlineData("1.25d", 1_080_000_000_000L)]
    [InlineData("1y", 315_360_000_000_000L)]
    [InlineData(".0003ms", 3L)]
    [InlineData("0.00009ms", 0L)]
    [InlineData("922337203685477.5807ms", long.MaxValue)]
    public void DurationBoundaries_ConvertsRangeAndOffsetToExactTicks(string duration, long expected)
    {
        var selector = Assert.IsType<PromqlVectorSelector>(Parse($"up[{duration}] offset {duration}"));

        Assert.Equal(expected, selector.Range!.Value.Ticks);
        Assert.Equal(expected, selector.Offset!.Value.Ticks);
    }

    [Theory]
    [InlineData("up[922337203685477.5808ms]", 3)]
    [InlineData("up[1e500s]", 3)]
    [InlineData("up[1..2s]", 3)]
    [InlineData("up offset 100000000000y", 10)]
    [InlineData("up offset 1e45w", 10)]
    public void DurationBoundaries_InvalidValuesReturnLocatedParseError(string expression, int position)
    {
        var error = Assert.Throws<PromqlParseException>(() => Parse(expression));

        Assert.Equal(position, error.Position);
        Assert.Contains("时长", error.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("topk(1.9,up)", 1)]
    [InlineData("bottomk(2e0,up)", 2)]
    [InlineData("topk(2147483647.125,up)", int.MaxValue)]
    [InlineData("bottomk(0,up)", 0)]
    public void Parse_RankingCount_PreservesTruncation(string expression, int expected)
    {
        var aggregate = Assert.IsType<PromqlAggregate>(Parse(expression));

        Assert.Equal(expected, aggregate.Param);
    }

    [Theory]
    [InlineData("up extra", 3, "多余内容")]
    [InlineData("up,other", 2, "多余内容")]
    [InlineData("up)", 2, "多余内容")]
    [InlineData("up offset 1s offset 2s", 13, "多余内容")]
    [InlineData("rate(up[5m]) extra", 13, "多余内容")]
    [InlineData("topk(2147483648,up)", 5, "数量参数无效")]
    [InlineData("bottomk(1e400,up)", 8, "数量参数无效")]
    [InlineData("topk(3..5,up)", 5, "数量参数无效")]
    [InlineData("sum(2,up)", 4, "仅 topk/bottomk 支持数量参数")]
    [InlineData("max by (host)(2,up)", 14, "仅 topk/bottomk 支持数量参数")]
    [InlineData("1..2", 0, "数值无效")]
    [InlineData("1e400", 0, "数值无效")]
    public void Parse_InvalidTailOrNumericArgument_ReturnsLocatedError(string expression, int position, string message)
    {
        var error = Assert.Throws<PromqlParseException>(() => Parse(expression));

        Assert.Equal(position, error.Position);
        Assert.Contains(message, error.Message, StringComparison.Ordinal);
    }

    // ---------- 非法表达式拒绝 ----------

    [Theory]
    [InlineData("", "表达式为空")]
    [InlineData("   ", "表达式为空")]
    [InlineData("sum", "缺少参数括号")]
    [InlineData("sum(", "表达式为空")]
    [InlineData("rate(http_requests_total{job=}[5m])", "带引号字符串")]
    [InlineData("rate(http_requests_total[5m)", "范围向量缺少右方括号")]
    [InlineData("http_requests_total{job=node}", "带引号字符串")]
    [InlineData("topk(rate(x[5m]))", "topk/bottomk 需要数量参数")]
    [InlineData("up offset", "时长必须是数字")]
    [InlineData("up[5x]", "未知时长单位")]
    [InlineData("up + 1", "非法字符")]
    [InlineData("up{job=\"unterminated}", "字符串未闭合")]
    [InlineData("(up", "缺少右括号")]
    [InlineData("\"only a string\"", "意外的符号")]
    [InlineData("sum by (a b) (up)", "标签列表缺少右括号")]
    public void Parse_InvalidExpressions_ThrowsWithChineseMessage(string expr, string expectedFragment)
    {
        var ex = Assert.Throws<PromqlParseException>(() => Parse(expr));
        Assert.Contains(expectedFragment, ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Parse_SumByEmptyLabels_StillParsesLabelList()
    {
        // 空标签列表 by () 是合法 PromQL（按无标签分组）
        var agg = Assert.IsType<PromqlAggregate>(Parse("sum by () (up)"));
        Assert.Empty(agg.GroupingLabels!);
    }
}
