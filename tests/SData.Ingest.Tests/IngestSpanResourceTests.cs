using System.Text.Json;
using SData.Ingest.Services;
using SData.Store;
using SData.Store.Core;
using SData.Store.Models;
using Xunit;

namespace SData.Ingest.Tests;

/// <summary>简单 JSON 链路接入保留客户端提供的资源.</summary>
public class IngestSpanResourceTests
{
    [Fact]
    public void IngestSpans_PreservesProvidedResourceAndAcceptsMissingResource()
    {
        const string resource = """{"service.name":"checkout","deployment":{"region":"cn"}}""";
        using var document = JsonDocument.Parse(resource);
        var buffer = new IngestBuffer(new TuningState());
        var ingestor = new IngestService(buffer);

        var result = ingestor.IngestSpans(
        [
            new IngestSpanItem { SpanId = "with-resource", Resource = document.RootElement },
            new IngestSpanItem { SpanId = "without-resource" },
        ]);

        Assert.Equal(2, result.Accepted);
        Assert.Equal(0, result.Dropped);
        Assert.True(buffer.Reader.TryRead(out var first));
        Assert.True(buffer.Reader.TryRead(out var second));
        Assert.Equal(resource, Assert.IsType<SpanRecord>(first.Record).ResourceJson);
        Assert.Null(Assert.IsType<SpanRecord>(second.Record).ResourceJson);
    }
}
