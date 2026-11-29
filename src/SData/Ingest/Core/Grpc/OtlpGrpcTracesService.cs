using Grpc.Core;
using OpenTelemetry.Proto.Collector.Trace.V1;
using SData.Ingest.Services;

namespace SData.Ingest.OtlpGrpc;

/// <summary>
/// OTLP gRPC traces 服务（/opentelemetry.proto.collector.trace.v1.TraceService/Export）.
/// 直接处理 gRPC 已解码的请求，复用 OTLP/HTTP 的记录映射和接入缓冲.
/// 落位 Core：proto 生成物与 Grpc 包在 Core（T110），且 Api→Shared 单向分层下 Api 无法引用生成类型.
/// </summary>
public class OtlpGrpcTracesService : TraceService.TraceServiceBase
{
    private readonly IIngestIngestor _ingestor;

    /// <summary>
    /// Initializes a new instance of the <see cref="OtlpGrpcTracesService"/> class.
    /// </summary>
    /// <param name="ingestor">接入服务.</param>
    public OtlpGrpcTracesService(IIngestIngestor ingestor)
    {
        _ingestor = ingestor;
    }

    /// <inheritdoc/>
    public override Task<ExportTraceServiceResponse> Export(ExportTraceServiceRequest request, ServerCallContext context)
    {
        var records = OtlpProtoParser.ParseTraces(request);
        var rejected = 0;
        foreach (var record in records)
        {
            if (!_ingestor.EnqueueSpan(record))
            {
                rejected++;
            }
        }

        var response = new ExportTraceServiceResponse();
        if (rejected > 0)
        {
            response.PartialSuccess ??= new ExportTracePartialSuccess();
            response.PartialSuccess.RejectedSpans = rejected;
        }

        return Task.FromResult(response);
    }
}
