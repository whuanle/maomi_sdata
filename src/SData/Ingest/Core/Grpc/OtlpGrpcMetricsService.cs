using Grpc.Core;
using OpenTelemetry.Proto.Collector.Metrics.V1;
using SData.Ingest.Services;

namespace SData.Ingest.OtlpGrpc;

/// <summary>
/// OTLP gRPC metrics 服务（/opentelemetry.proto.collector.metrics.v1.MetricsService/Export）.
/// 直接处理 gRPC 已解码的请求，复用 OTLP/HTTP 的记录映射和接入缓冲.
/// 落位 Core：proto 生成物与 Grpc 包在 Core（T110），且 Api→Shared 单向分层下 Api 无法引用生成类型.
/// </summary>
public class OtlpGrpcMetricsService : MetricsService.MetricsServiceBase
{
    private readonly IIngestIngestor _ingestor;

    /// <summary>
    /// Initializes a new instance of the <see cref="OtlpGrpcMetricsService"/> class.
    /// </summary>
    /// <param name="ingestor">接入服务.</param>
    public OtlpGrpcMetricsService(IIngestIngestor ingestor)
    {
        _ingestor = ingestor;
    }

    /// <inheritdoc/>
    public override Task<ExportMetricsServiceResponse> Export(ExportMetricsServiceRequest request, ServerCallContext context)
    {
        var records = OtlpProtoParser.ParseMetrics(request);
        var rejected = 0;
        foreach (var record in records)
        {
            if (!_ingestor.EnqueueMetric(record))
            {
                rejected++;
            }
        }

        var response = new ExportMetricsServiceResponse();
        if (rejected > 0)
        {
            response.PartialSuccess ??= new ExportMetricsPartialSuccess();
            response.PartialSuccess.RejectedDataPoints = rejected;
        }

        return Task.FromResult(response);
    }
}
