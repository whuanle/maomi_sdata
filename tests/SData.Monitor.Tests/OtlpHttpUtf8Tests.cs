using System.IO.Compression;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using SData.Ingest;
using SData.Ingest.Api;
using SData.Ingest.Services;
using SData.Store;
using SData.Store.Models;
using Xunit;

namespace SData.Monitor.Tests;

public class OtlpHttpUtf8Tests
{
    private const string Events = "[ { \"name\": \"入队🚦\" } ]";
    private const string Logs = """{"resourceLogs":[{"scopeLogs":[{"logRecords":[{"body":{"stringValue":"边缘🚦"}}]}]}]}""";
    private const string Metrics = """
        {"resourceMetrics":[{"scopeMetrics":[{"metrics":[{"name":"深度🚦","gauge":{"dataPoints":[
          {"asInt":"7","attributes":[{"key":"region","value":{"stringValue":"东区🚦"}}]}
        ]}}]}]}]}
        """;

    [Theory]
    [InlineData("logs", false)]
    [InlineData("logs", true)]
    [InlineData("traces", false)]
    [InlineData("traces", true)]
    [InlineData("metrics", false)]
    [InlineData("metrics", true)]
    public async Task Export_PreservesMultibyteValuesAndRawSpanEvents(string signal, bool compressed)
    {
        var traces = $$$"""{"resourceSpans":[{"scopeSpans":[{"spans":[{"name":"操作🚦","events":{{{Events}}}}]}]}]}""";
        var json = signal switch { "logs" => Logs, "traces" => traces, "metrics" => Metrics, _ => throw new ArgumentOutOfRangeException(nameof(signal)) };
        var buffer = new IngestBuffer(new TuningState());

        var result = await SubmitAsync(signal, Encoding.UTF8.GetBytes(json), buffer, compressed, legacy: compressed);

        Assert.IsType<OkObjectResult>(result);
        Assert.True(buffer.Reader.TryRead(out var item));
        Assert.False(buffer.Reader.TryRead(out _));
        switch (item.Record)
        {
            case LogRecord log when signal == "logs":
                Assert.Equal("边缘🚦", log.Body);
                break;
            case SpanRecord span when signal == "traces":
                Assert.Equal("操作🚦", span.Name);
                Assert.Equal(Events, span.EventsJson);
                break;
            case MetricPointRecord metric when signal == "metrics":
                Assert.Equal("深度🚦", metric.Name);
                Assert.Equal(7d, metric.Value);
                using (var labels = JsonDocument.Parse(metric.LabelsJson!))
                {
                    Assert.Equal("东区🚦", labels.RootElement.GetProperty("region").GetString());
                }

                break;
            default:
                throw new InvalidOperationException("Unexpected exported record kind");
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Export_InvalidUtf8InQuotedValueRetainsReplacementBehavior(bool compressed)
    {
        var json = """{"resourceLogs":[{"scopeLogs":[{"logRecords":[{"body":{"stringValue":"A!B"}}]}]}]}""";
        var malformed = Encoding.UTF8.GetBytes(json);
        malformed[Array.IndexOf(malformed, (byte)'!')] = 0xFF;
        var buffer = new IngestBuffer(new TuningState());

        var result = await SubmitAsync("logs", malformed, buffer, compressed, legacy: compressed);

        Assert.IsType<OkObjectResult>(result);
        Assert.True(buffer.Reader.TryRead(out var item));
        Assert.Equal("A\uFFFDB", Assert.IsType<LogRecord>(item.Record).Body);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Export_RejectsJsonWithLeadingBomOrInvalidStructure(bool leadingBom)
    {
        var bytes = Encoding.UTF8.GetBytes(leadingBom ? "\uFEFF" + Logs : "{\"resourceLogs\":[]");
        var buffer = new IngestBuffer(new TuningState());

        var result = await SubmitAsync("logs", bytes, buffer, compressed: false, legacy: false);

        Assert.IsType<BadRequestObjectResult>(result);
        Assert.False(buffer.Reader.TryRead(out _));
    }

    private static async Task<IActionResult> SubmitAsync(string signal, byte[] bytes, IngestBuffer buffer, bool compressed, bool legacy)
    {
        using var source = new MemoryStream(compressed ? Compress(bytes) : bytes, writable: false);
        var context = new DefaultHttpContext();
        context.Request.ContentType = "application/json";
        context.Request.Body = source;
        if (compressed)
        {
            context.Request.Headers.ContentEncoding = "gzip";
        }

        var controllerContext = new ControllerContext { HttpContext = context };
        var ingestor = new IngestService(buffer);
        var parser = new OtlpParser();
        var proto = new OtlpProtoParserService();
        if (legacy)
        {
            var controller = new IngestController(ingestor, parser, proto) { ControllerContext = controllerContext };
            return await (signal switch { "logs" => controller.OtlpLogs(), "traces" => controller.OtlpTraces(), _ => controller.OtlpMetrics() });
        }

        var standard = new OtlpV1Controller(ingestor, parser, proto) { ControllerContext = controllerContext };
        return await (signal switch { "logs" => standard.Logs(), "traces" => standard.Traces(), _ => standard.Metrics() });
    }

    private static byte[] Compress(byte[] bytes)
    {
        using var output = new MemoryStream();
        using (var gzip = new GZipStream(output, CompressionLevel.Fastest, leaveOpen: true))
        {
            gzip.Write(bytes);
        }

        return output.ToArray();
    }
}
