using SData.Ingest.Services;

namespace SData.Ingest;

/// <summary>
/// IOtlpParser 实现（包装静态解析器）.
/// </summary>
public class OtlpParser : IOtlpParser
{
    /// <inheritdoc/>
    public List<SData.Store.Models.LogRecord> ParseLogs(string json) => OtlpLogParser.Parse(json);

    /// <inheritdoc/>
    public List<SData.Store.Models.LogRecord> ParseLogsUtf8(ReadOnlyMemory<byte> utf8) => OtlpLogParser.ParseUtf8(utf8);

    /// <inheritdoc/>
    public List<SData.Store.Models.SpanRecord> ParseTraces(string json) => OtlpTraceParser.Parse(json);

    /// <inheritdoc/>
    public List<SData.Store.Models.SpanRecord> ParseTracesUtf8(ReadOnlyMemory<byte> utf8) => OtlpTraceParser.ParseUtf8(utf8);

    /// <inheritdoc/>
    public List<SData.Store.Models.MetricPointRecord> ParseMetrics(string json) => OtlpMetricParser.Parse(json);

    /// <inheritdoc/>
    public List<SData.Store.Models.MetricPointRecord> ParseMetricsUtf8(ReadOnlyMemory<byte> utf8) => OtlpMetricParser.ParseUtf8(utf8);
}
