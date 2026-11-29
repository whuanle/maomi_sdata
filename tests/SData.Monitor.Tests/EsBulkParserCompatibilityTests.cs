using System.Text.Json;
using SData.Ingest.Services;
using Xunit;

namespace SData.Monitor.Tests;

public class EsBulkParserCompatibilityTests
{
    [Theory]
    [InlineData("\n")]
    [InlineData("\r\n")]
    public void Parse_PreservesRawDocumentAndMetadataAcrossLineEndings(string separator)
    {
        const string firstBody = """{"message":"中文","nested":{"value": 2}}""";
        const string secondBody = """{"message":"escaped \" quote and \u2028"}""";
        var ndjson = string.Join(separator, new[]
        {
            " \t\u3000",
            """{"CrEaTe":{"_index":"站点-日志","_id":"id\"1"}}""",
            " \t",
            " " + firstBody + " ",
            """{"ind\u0065x":{"_id":"two"}}""",
            secondBody,
            """{"delete":{"_id":"unsupported"}}""",
            """{"create":{"_id":"missing-document"}}""",
        });

        var result = EsBulkParser.Parse(ndjson, "fallback-logs");

        Assert.Collection(result.Items,
            first =>
            {
                Assert.Equal("create", first.Action);
                Assert.Equal("id\"1", first.DocumentId);
                Assert.True(first.Success);
                Assert.Equal(firstBody, first.Record!.Body);
                Assert.Equal("站点-日志", first.Record.Source);
                using var metadata = JsonDocument.Parse(first.Record.AttributesJson!);
                Assert.Equal("站点-日志", metadata.RootElement.GetProperty("_index").GetString());
                Assert.Equal("id\"1", metadata.RootElement.GetProperty("_id").GetString());
            },
            second =>
            {
                Assert.Equal("index", second.Action);
                Assert.True(second.Success);
                Assert.Equal(secondBody, second.Record!.Body);
                Assert.Equal("fallback-logs", second.Record.Service);
                Assert.Equal("two", second.DocumentId);
            },
            unsupported =>
            {
                Assert.Equal("delete", unsupported.Action);
                Assert.False(unsupported.Success);
                Assert.Equal("illegal_argument_exception", unsupported.ErrorType);
            },
            missing =>
            {
                Assert.Equal("missing-document", missing.DocumentId);
                Assert.False(missing.Success);
                Assert.Equal("动作行缺少文档行", missing.ErrorReason);
            });
    }

    [Fact]
    public void Parse_ConsumesMalformedDocumentsAndHandlesTheLastRecordWithoutNewline()
    {
        const string ndjson = "{\"index\":{\"_id\":\"broken\"}}\r\n{broken\r\n"
            + "{\"create\":{}}\r\n{\"message\":\"valid\"}";

        var result = EsBulkParser.Parse(ndjson, "fallback");

        Assert.Equal(2, result.Items.Count);
        Assert.True(result.HasFailure);
        Assert.Equal("parse_exception", result.Items[0].ErrorType);
        Assert.True(result.Items[1].Success);
        using var attributes = JsonDocument.Parse(result.Items[1].Record!.AttributesJson!);
        Assert.Equal(string.Empty, attributes.RootElement.GetProperty("_id").GetString());
    }
}
