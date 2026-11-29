using System.Text.Json;
using OpenTelemetry.Proto.Collector.Metrics.V1;
using OpenTelemetry.Proto.Common.V1;
using OpenTelemetry.Proto.Metrics.V1;
using OpenTelemetry.Proto.Resource.V1;
using SData.Ingest.Services;
using SData.Store.Models;
using Xunit;

namespace SData.Monitor.Tests;

public class OtlpMetricResourceLabelTests
{
    private const string ServiceName = "边缘\"+<&\\服务";

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Parse_PreservesLabelsAcrossResourcesAndMetricKinds(bool protobuf)
    {
        var records = protobuf ? ParseProto() : ParseJson();
        var service = JsonSerializer.Serialize(ServiceName);

        Assert.Collection(
            records,
            record => AssertLabels(record, "gauge", "gauge", 1, $"{{\"service\":{service},\"labels\":{{\"region\":\"east\"}}}}"),
            record => AssertLabels(record, "gauge", "gauge", 2, $"{{\"service\":{service}}}"),
            record => AssertLabels(record, "sum", "sum", 3, $"{{\"service\":{service}}}"),
            record => AssertLabels(record, "latency.count", "histogram", 2, "{\"region\":\"west\"}"),
            record => AssertLabels(record, "latency.sum", "histogram", 8, "{\"region\":\"west\"}"),
            record => AssertLabels(record, "unknown", "gauge", 4, "{\"service\":\"unknown\"}"),
            record => AssertLabels(record, "unscoped", "gauge", 5, protobuf ? "{}" : "{\"region\":\"other\"}"),
            record => AssertLabels(record, "unscoped", "gauge", 6, "{}"));
    }

    private static List<MetricPointRecord> ParseJson()
    {
        return OtlpMetricParser.Parse($$$"""
            {
              "resourceMetrics": [
                {
                  "resource": {"attributes": [{"key":"service.name","value":{"stringValue":{{{JsonSerializer.Serialize(ServiceName)}}}}}]},
                  "scopeMetrics": [{"metrics": [
                    {"name":"gauge","gauge":{"dataPoints":[{"asInt":1,"attributes":[{"key":"region","value":{"stringValue":"east"}}]},{"asInt":2}]}},
                    {"name":"sum","sum":{"dataPoints":[{"asInt":3}]}},
                    {"name":"latency","histogram":{"dataPoints":[{"count":2,"sum":8,"attributes":[{"key":"region","value":{"stringValue":"west"}}]}]}}
                  ]}]
                },
                {
                  "resource":{"attributes":[{"key":"service.name","value":{"intValue":4}}]},
                  "scopeMetrics":[{"metrics":[{"name":"unknown","gauge":{"dataPoints":[{"asInt":4}]}}]}]
                },
                {"scopeMetrics":[{"metrics":[{"name":"unscoped","gauge":{"dataPoints":[
                  {"asInt":5,"attributes":[{"key":"region","value":{"stringValue":"other"}}]},{"asInt":6}
                ]}}]}]}
              ]
            }
            """);
    }

    private static List<MetricPointRecord> ParseProto()
    {
        var request = new ExportMetricsServiceRequest();
        var resource = new Resource { Attributes = { Text("service.name", ServiceName) } };
        var namedScope = new ScopeMetrics();
        var gauge = new Gauge();
        gauge.DataPoints.Add(new NumberDataPoint { AsInt = 1, Attributes = { Text("region", "east") } });
        gauge.DataPoints.Add(new NumberDataPoint { AsInt = 2 });
        namedScope.Metrics.Add(new Metric { Name = "gauge", Gauge = gauge });
        namedScope.Metrics.Add(new Metric { Name = "sum", Sum = new Sum { DataPoints = { new NumberDataPoint { AsInt = 3 } } } });
        var histogram = new Histogram();
        histogram.DataPoints.Add(new HistogramDataPoint { Count = 2, Sum = 8, Attributes = { Text("region", "west") } });
        namedScope.Metrics.Add(new Metric { Name = "latency", Histogram = histogram });
        request.ResourceMetrics.Add(new ResourceMetrics { Resource = resource, ScopeMetrics = { namedScope } });

        var unknownResource = new Resource { Attributes = { new KeyValue { Key = "service.name", Value = new AnyValue { IntValue = 4 } } } };
        var unknownGauge = new Gauge { DataPoints = { new NumberDataPoint { AsInt = 4 } } };
        var unknownScope = new ScopeMetrics { Metrics = { new Metric { Name = "unknown", Gauge = unknownGauge } } };
        request.ResourceMetrics.Add(new ResourceMetrics { Resource = unknownResource, ScopeMetrics = { unknownScope } });

        var unscopedGauge = new Gauge();
        unscopedGauge.DataPoints.Add(new NumberDataPoint { AsInt = 5, Attributes = { Text("region", "other") } });
        unscopedGauge.DataPoints.Add(new NumberDataPoint { AsInt = 6 });
        var unscoped = new ScopeMetrics { Metrics = { new Metric { Name = "unscoped", Gauge = unscopedGauge } } };
        request.ResourceMetrics.Add(new ResourceMetrics { ScopeMetrics = { unscoped } });
        return OtlpProtoParser.ParseMetrics(request);
    }

    private static KeyValue Text(string key, string value) => new() { Key = key, Value = new AnyValue { StringValue = value } };

    private static void AssertLabels(MetricPointRecord record, string name, string kind, double value, string labels)
    {
        Assert.Equal(name, record.Name);
        Assert.Equal(kind, record.Kind);
        Assert.Equal(value, record.Value);
        Assert.Equal(labels, record.LabelsJson);
    }
}
