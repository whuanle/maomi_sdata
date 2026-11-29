using SData.Ingest.Services;
using Xunit;

namespace SData.Monitor.Tests;

public class OtlpJsonAttributeOutputTests
{
    private static readonly string LongValue = new('x', 4096);
    private static readonly string LongAttributes = $$$$"""
        [
          {"key":"payload","value":{"stringValue":"{{{{LongValue}}}}"}},
          {"key":"nested","value":{"kvlistValue":{"values":[
            {"key":"items","value":{"arrayValue":{"values":[{"intValue":"9007199254740993"},{"boolValue":true}]}}},
            {"key":"missing"}
          ]}}},
          {"value":{"intValue":7}}
        ]
        """;

    private static readonly string ExpectedLong = $$$$"""{"payload":"{{{{LongValue}}}}","nested":{"items":["9007199254740993",true],"missing":null}}""";

    [Fact]
    public void Logs_KeepLargeShortAndEmptyAttributesSeparate()
    {
        var records = OtlpLogParser.Parse($$$$"""
            {"resourceLogs":[
              {"resource":{"attributes":[{"key":"service.name","value":{"stringValue":"first"}}]},
               "scopeLogs":[{"logRecords":[{"attributes":{{{{LongAttributes}}}}}, {"attributes":[]}]}]},
              {"resource":{"attributes":[{"key":"service.name","value":{"stringValue":"second"}}]},
               "scopeLogs":[{"logRecords":[{"attributes":[{"key":"ready","value":{"boolValue":true}}]}]}]}
            ]}
            """);

        Assert.Equal(3, records.Count);
        Assert.Equal(ExpectedLong, records[0].AttributesJson);
        Assert.Null(records[1].AttributesJson);
        Assert.Equal("{\"service.name\":\"first\"}", records[1].ResourceJson);
        Assert.Equal("{\"ready\":true}", records[2].AttributesJson);
        Assert.Equal("{\"service.name\":\"second\"}", records[2].ResourceJson);
        Assert.Equal("second", records[2].Service);
    }

    [Fact]
    public void Traces_KeepRawEventsAndIndependentAttributeDocuments()
    {
        const string events = "[ { \"name\": \"retry\", \"timeUnixNano\": \"42\" } ]";
        var records = OtlpTraceParser.Parse($$$$"""
            {"resourceSpans":[{"scopeSpans":[{"spans":[
              {"name":"first","attributes":{{{{LongAttributes}}}},"events":{{{{events}}}}},
              {"name":"second","attributes":[{"key":"ok","value":{"intValue":7}}],"events":[]}
            ]}]}]}
            """);

        Assert.Equal(2, records.Count);
        Assert.Equal(ExpectedLong, records[0].AttributesJson);
        Assert.Equal(events, records[0].EventsJson);
        Assert.Equal("{\"ok\":7}", records[1].AttributesJson);
        Assert.Null(records[1].EventsJson);
    }

    [Fact]
    public void Metrics_KeepPointAndHistogramLabelsIndependent()
    {
        var records = OtlpMetricParser.Parse($$$$"""
            {"resourceMetrics":[{"scopeMetrics":[{"metrics":[
              {"name":"depth","gauge":{"dataPoints":[{"asInt":5,"attributes":{{{{LongAttributes}}}}},{"asInt":6}]}},
              {"name":"latency","histogram":{"dataPoints":[{"count":2,"sum":7,"attributes":[{"key":"zone","value":{"stringValue":"east"}}]}]}}
            ]}]}]}
            """);

        Assert.Equal(4, records.Count);
        Assert.Equal(ExpectedLong, records[0].LabelsJson);
        Assert.Equal("{}", records[1].LabelsJson);
        Assert.Equal("latency.count", records[2].Name);
        Assert.Equal("{\"zone\":\"east\"}", records[2].LabelsJson);
        Assert.Equal("latency.sum", records[3].Name);
        Assert.Equal("{\"zone\":\"east\"}", records[3].LabelsJson);
    }
}
