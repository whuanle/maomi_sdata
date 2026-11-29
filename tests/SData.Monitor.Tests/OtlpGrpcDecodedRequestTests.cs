using System.Net;
using Google.Protobuf;
using Grpc.Net.Client;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using OpenTelemetry.Proto.Collector.Logs.V1;
using OpenTelemetry.Proto.Collector.Metrics.V1;
using OpenTelemetry.Proto.Collector.Trace.V1;
using OpenTelemetry.Proto.Common.V1;
using OpenTelemetry.Proto.Logs.V1;
using OpenTelemetry.Proto.Metrics.V1;
using OpenTelemetry.Proto.Resource.V1;
using OpenTelemetry.Proto.Trace.V1;
using SData.Ingest;
using SData.Ingest.OtlpGrpc;
using SData.Ingest.Services;
using SData.Store;
using SData.Store.Models;
using Xunit;
using StoreLog = SData.Store.Models.LogRecord;
using WireLog = OpenTelemetry.Proto.Logs.V1.LogRecord;

namespace SData.Monitor.Tests;

public class OtlpGrpcDecodedRequestTests
{
    [Fact]
    public async Task Export_PreservesDecodedFieldsAndReportsRejectionsForEachSignal()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var token = deadline.Token;
        var buffer = new IngestBuffer(new TuningState());
        buffer.Resize(1, 1024 * 1024);
        var builder = WebApplication.CreateBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(options => options.Listen(IPAddress.Loopback, 0,
            listener => listener.Protocols = HttpProtocols.Http2));
        builder.Services.AddGrpc();
        builder.Services.AddSingleton<IIngestIngestor>(new IngestService(buffer));
        builder.Services.AddSingleton<IOtlpProtoParser, OtlpProtoParserService>();
        await using var app = builder.Build();
        app.MapGrpcService<OtlpGrpcLogsService>();
        app.MapGrpcService<OtlpGrpcTracesService>();
        app.MapGrpcService<OtlpGrpcMetricsService>();
        await app.StartAsync(token);
        using var channel = GrpcChannel.ForAddress(app.Urls.Single());

        const ulong timestamp = 1_741_998_600_000_000_000;
        var traceId = ByteString.CopyFrom(Convert.FromHexString("00112233445566778899aabbccddeeff"));
        var resource = new Resource
        {
            Attributes = { new KeyValue { Key = "service.name", Value = new AnyValue { StringValue = "grpc-decoded" } } },
        };
        var log = new WireLog
        {
            TimeUnixNano = timestamp,
            SeverityText = "WARN",
            Body = new AnyValue { StringValue = "设备重试" },
            TraceId = traceId,
        };
        var logScope = new ScopeLogs { LogRecords = { log, log.Clone() } };
        var logs = new ExportLogsServiceRequest();
        logs.ResourceLogs.Add(new ResourceLogs { Resource = resource, ScopeLogs = { logScope } });
        var logResponse = await new LogsService.LogsServiceClient(channel).ExportAsync(logs, cancellationToken: token);
        Assert.Equal(1, logResponse.PartialSuccess.RejectedLogRecords);
        var acceptedLog = Take<StoreLog>(IngestKind.Log);
        Assert.Equal("grpc-decoded", acceptedLog.Service);
        Assert.Equal("WARN", acceptedLog.Severity);
        Assert.Equal("设备重试", acceptedLog.Body);
        Assert.Equal("00112233445566778899aabbccddeeff", acceptedLog.TraceId);

        var span = new Span
        {
            TraceId = traceId,
            SpanId = ByteString.CopyFrom(Convert.FromHexString("0011223344556677")),
            Name = "retry",
            StartTimeUnixNano = timestamp,
            EndTimeUnixNano = timestamp + 1_500_000,
            Attributes = { new KeyValue { Key = "retry", Value = new AnyValue { BoolValue = true } } },
        };
        var traceScope = new ScopeSpans { Spans = { span, span.Clone() } };
        var traces = new ExportTraceServiceRequest();
        traces.ResourceSpans.Add(new ResourceSpans { Resource = resource, ScopeSpans = { traceScope } });
        var traceResponse = await new TraceService.TraceServiceClient(channel).ExportAsync(traces, cancellationToken: token);
        Assert.Equal(1, traceResponse.PartialSuccess.RejectedSpans);
        var acceptedSpan = Take<SpanRecord>(IngestKind.Trace);
        Assert.Equal("grpc-decoded", acceptedSpan.Service);
        Assert.Equal("retry", acceptedSpan.Name);
        Assert.Equal("0011223344556677", acceptedSpan.SpanId);
        Assert.Equal(1500, acceptedSpan.DurationUs);
        Assert.Equal("{\"retry\":true}", acceptedSpan.AttributesJson);

        var point = new NumberDataPoint
        {
            TimeUnixNano = timestamp,
            AsDouble = 12.5,
            Attributes = { new KeyValue { Key = "region", Value = new AnyValue { StringValue = "east" } } },
        };
        var gauge = new Gauge { DataPoints = { point, point.Clone() } };
        var metricScope = new ScopeMetrics { Metrics = { new Metric { Name = "queue.depth", Gauge = gauge } } };
        var metrics = new ExportMetricsServiceRequest();
        metrics.ResourceMetrics.Add(new ResourceMetrics { Resource = resource, ScopeMetrics = { metricScope } });
        var metricResponse = await new MetricsService.MetricsServiceClient(channel).ExportAsync(metrics, cancellationToken: token);
        Assert.Equal(1, metricResponse.PartialSuccess.RejectedDataPoints);
        var acceptedMetric = Take<MetricPointRecord>(IngestKind.Metric);
        Assert.Equal("queue.depth", acceptedMetric.Name);
        Assert.Equal(12.5, acceptedMetric.Value);
        Assert.Equal("{\"service\":\"grpc-decoded\",\"labels\":{\"region\":\"east\"}}", acceptedMetric.LabelsJson);
        await app.StopAsync(token);

        T Take<T>(IngestKind expectedKind)
        {
            Assert.True(buffer.Reader.TryRead(out var item));
            Assert.Equal(expectedKind, item.Kind);
            Assert.False(buffer.Reader.TryRead(out _));
            buffer.ReleaseSlots(1);
            return Assert.IsType<T>(item.Record);
        }
    }
}
