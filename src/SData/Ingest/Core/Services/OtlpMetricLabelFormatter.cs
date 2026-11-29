using System.Text.Json;

namespace SData.Ingest.Services;

/// <summary>同一资源组的 gauge 和 sum 共用服务标签 JSON.</summary>
internal readonly struct OtlpMetricLabelFormatter
{
    private readonly string? _servicePrefix;
    private readonly string? _serviceOnly;

    public OtlpMetricLabelFormatter(string? resourceJson)
    {
        if (resourceJson != null)
        {
            var service = JsonSerializer.Serialize(OtlpJson.ExtractServiceName(resourceJson));
            _servicePrefix = "{\"service\":" + service;
            _serviceOnly = _servicePrefix + "}";
        }
    }

    public string Format(string? pointLabels, bool keepPointLabelsWithoutResource)
    {
        if (_servicePrefix != null && pointLabels != null)
        {
            return string.Concat(_servicePrefix, ",\"labels\":", pointLabels, "}");
        }

        return _serviceOnly ?? (keepPointLabelsWithoutResource ? pointLabels : null) ?? "{}";
    }
}
