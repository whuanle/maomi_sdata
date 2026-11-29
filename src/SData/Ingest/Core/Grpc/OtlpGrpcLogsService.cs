using Grpc.Core;
using OpenTelemetry.Proto.Collector.Logs.V1;
using SData.Ingest.Services;

namespace SData.Ingest.OtlpGrpc;

/// <summary>
/// OTLP gRPC logs 服务（/opentelemetry.proto.collector.logs.v1.LogsService/Export）.
/// 直接处理 gRPC 已解码的请求，复用 OTLP/HTTP 的记录映射和接入缓冲.
/// 落位 Core：proto 生成物与 Grpc 包在 Core（T110），且 Api→Shared 单向分层下 Api 无法引用生成类型.
/// </summary>
public class OtlpGrpcLogsService : LogsService.LogsServiceBase
{
    private readonly IIngestIngestor _ingestor;

    /// <summary>
    /// Initializes a new instance of the <see cref="OtlpGrpcLogsService"/> class.
    /// </summary>
    /// <param name="ingestor">接入服务.</param>
    public OtlpGrpcLogsService(IIngestIngestor ingestor)
    {
        _ingestor = ingestor;
    }

    /// <inheritdoc/>
    public override Task<ExportLogsServiceResponse> Export(ExportLogsServiceRequest request, ServerCallContext context)
    {
        var records = OtlpProtoParser.ParseLogs(request);
        var rejected = 0;
        foreach (var record in records)
        {
            if (!_ingestor.EnqueueLog(record))
            {
                rejected++;
            }
        }

        var response = new ExportLogsServiceResponse();
        if (rejected > 0)
        {
            response.PartialSuccess ??= new ExportLogsPartialSuccess();
            response.PartialSuccess.RejectedLogRecords = rejected;
        }

        return Task.FromResult(response);
    }
}
