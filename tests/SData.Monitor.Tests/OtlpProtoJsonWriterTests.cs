using Google.Protobuf;
using OpenTelemetry.Proto.Collector.Logs.V1;
using OpenTelemetry.Proto.Collector.Metrics.V1;
using OpenTelemetry.Proto.Collector.Trace.V1;
using OpenTelemetry.Proto.Common.V1;
using OpenTelemetry.Proto.Logs.V1;
using OpenTelemetry.Proto.Metrics.V1;
using OpenTelemetry.Proto.Resource.V1;
using OpenTelemetry.Proto.Trace.V1;
using SData.Ingest.Services;
using Xunit;

namespace SData.Monitor.Tests;

public class OtlpProtoJsonWriterTests
{
    [Fact]
    public void ParseLogs_PreservesIndependentResourceAndAttributeDocuments()
    {
        var request = new ExportLogsServiceRequest();
        var longValue = new string('x', 4096);
        var logs = new ScopeLogs();
        var nested = new AnyValue
        {
            KvlistValue = new KeyValueList { Values = { Pair("bytes", new AnyValue { BytesValue = ByteString.CopyFromUtf8("A") }) } },
        };
        logs.LogRecords.Add(new LogRecord { Attributes = { Text("payload", longValue), Pair("nested", nested) } });
        logs.LogRecords.Add(new LogRecord { Attributes = { Pair("ready", new AnyValue { BoolValue = true }) } });
        logs.LogRecords.Add(new LogRecord());
        request.ResourceLogs.Add(new ResourceLogs
        {
            Resource = new Resource { Attributes = { Text("service.name", "first") } },
            ScopeLogs = { logs },
        });
        request.ResourceLogs.Add(new ResourceLogs
        {
            Resource = new Resource { Attributes = { Text("service.name", "second") } },
            ScopeLogs = { new ScopeLogs { LogRecords = { new LogRecord { Attributes = { Pair("missing", null) } } } } },
        });

        var records = OtlpProtoParser.ParseLogs(request);

        Assert.Equal(4, records.Count);
        Assert.Equal($$$"""{"payload":"{{{longValue}}}","nested":{"bytes":"QQ=="}}""", records[0].AttributesJson);
        Assert.Equal("{\"ready\":true}", records[1].AttributesJson);
        Assert.Null(records[2].AttributesJson);
        Assert.Equal("{\"service.name\":\"first\"}", records[2].ResourceJson);
        Assert.Equal("{\"missing\":null}", records[3].AttributesJson);
        Assert.Equal("{\"service.name\":\"second\"}", records[3].ResourceJson);
        Assert.Equal("second", records[3].Service);
    }

    [Fact]
    public void ParseTraces_WritesObjectsAndEventArraysInOrder()
    {
        var spans = new ScopeSpans();
        var spanEvent = new Span.Types.Event { TimeUnixNano = 42, Name = "retry", Attributes = { Text("queue", "east") } };
        spans.Spans.Add(new Span { Attributes = { Text("span", "first") }, Events = { spanEvent } });
        spans.Spans.Add(new Span { Events = { new Span.Types.Event { TimeUnixNano = 43, Name = "done" } } });
        spans.Spans.Add(new Span { Attributes = { Text("span", "third") } });
        var request = new ExportTraceServiceRequest { ResourceSpans = { new ResourceSpans { ScopeSpans = { spans } } } };

        var records = OtlpProtoParser.ParseTraces(request);

        Assert.Equal(3, records.Count);
        Assert.Equal("{\"span\":\"first\"}", records[0].AttributesJson);
        Assert.Equal("[{\"timeUnixNano\":\"42\",\"name\":\"retry\",\"attributes\":{\"queue\":\"east\"}}]", records[0].EventsJson);
        Assert.Null(records[1].AttributesJson);
        Assert.Equal("[{\"timeUnixNano\":\"43\",\"name\":\"done\"}]", records[1].EventsJson);
        Assert.Equal("{\"span\":\"third\"}", records[2].AttributesJson);
        Assert.Null(records[2].EventsJson);
    }

    [Fact]
    public void ParseMetrics_PreservesGaugeAndHistogramLabels()
    {
        var scope = new ScopeMetrics();
        var gauge = new Gauge();
        gauge.DataPoints.Add(new NumberDataPoint { AsInt = 8, Attributes = { Text("queue", "east") } });
        gauge.DataPoints.Add(new NumberDataPoint { AsInt = 9 });
        var histogram = new Histogram();
        histogram.DataPoints.Add(new HistogramDataPoint { Count = 2, Sum = 3, Attributes = { Text("queue", "west") } });
        histogram.DataPoints.Add(new HistogramDataPoint { Count = 1 });
        scope.Metrics.Add(new Metric { Name = "gauge", Gauge = gauge });
        scope.Metrics.Add(new Metric { Name = "histogram", Histogram = histogram });
        var resource = new Resource { Attributes = { Text("service.name", "bench") } };
        var request = new ExportMetricsServiceRequest
        {
            ResourceMetrics = { new ResourceMetrics { Resource = resource, ScopeMetrics = { scope } } },
        };

        var records = OtlpProtoParser.ParseMetrics(request);

        Assert.Equal(5, records.Count);
        Assert.Equal("{\"service\":\"bench\",\"labels\":{\"queue\":\"east\"}}", records[0].LabelsJson);
        Assert.Equal("{\"service\":\"bench\"}", records[1].LabelsJson);
        Assert.Equal("histogram.count", records[2].Name);
        Assert.Equal("{\"queue\":\"west\"}", records[2].LabelsJson);
        Assert.Equal("histogram.sum", records[3].Name);
        Assert.Equal("{\"queue\":\"west\"}", records[3].LabelsJson);
        Assert.Equal("{}", records[4].LabelsJson);
    }

    private static KeyValue Text(string key, string value) => Pair(key, new AnyValue { StringValue = value });

    private static KeyValue Pair(string key, AnyValue? value) => new() { Key = key, Value = value };
}
