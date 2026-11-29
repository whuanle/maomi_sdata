using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using SData.Infra.Configuration;
using SData.Ingest;
using SData.Ingest.Api;
using SData.Ingest.Services;
using SData.Store;
using SData.Store.Models;
using Xunit;

namespace SData.Monitor.Tests;

public class EsBulkBackpressureTests
{
    [Fact]
    public async Task Bulk_ReturnsRetryableItemsInOrderWhenOnlyPartOfTheRequestFits()
    {
        var buffer = new IngestBuffer(new TuningState());
        buffer.Resize(2, 1024 * 1024);
        Assert.True(buffer.TryEnqueueLog(new LogRecord { Body = "existing" }));

        const string payload = """
            {"index":{"_index":"logs","_id":"one"}}
            {"message":"first"}
            {"delete":{"_index":"logs","_id":"bad"}}
            {"create":{"_index":"logs","_id":"two"}}
            {"message":"second"}
            """;
        var (result, _) = await PostAsync(buffer, payload);
        var response = Assert.IsType<OkObjectResult>(result);
        var body = JsonSerializer.SerializeToElement(Assert.IsType<EsBulkResponse>(response.Value),
            JsonSerializerOptions.Web);
        Assert.True(body.GetProperty("errors").GetBoolean());
        var items = body.GetProperty("items");
        Assert.Equal(3, items.GetArrayLength());
        AssertItem(items[0], "index", "one", 201);
        AssertItem(items[1], "delete", "bad", 400, "illegal_argument_exception");
        AssertItem(items[2], "create", "two", 429, "es_rejected_execution_exception");
        Assert.Equal(2, buffer.GetStats().TotalBuffered);
        Assert.Equal(1, buffer.GetStats().Dropped["log"]);

        Assert.True(buffer.Reader.TryRead(out var seed));
        Assert.Equal("existing", Assert.IsType<LogRecord>(seed.Record).Body);
        Assert.True(buffer.Reader.TryRead(out var first));
        Assert.Equal("""{"message":"first"}""", Assert.IsType<LogRecord>(first.Record).Body);
        Assert.False(buffer.Reader.TryRead(out _));
        buffer.ReleaseSlots(2);

        const string retryPayload = """
            {"create":{"_index":"logs","_id":"two"}}
            {"message":"second"}
            """;
        var (retryResult, _) = await PostAsync(buffer, retryPayload);
        var retryResponse = Assert.IsType<EsBulkResponse>(Assert.IsType<OkObjectResult>(retryResult).Value);
        Assert.False(retryResponse.Errors);
        Assert.Single(retryResponse.Items);
        Assert.True(buffer.Reader.TryRead(out var retried));
        Assert.Equal("""{"message":"second"}""", Assert.IsType<LogRecord>(retried.Record).Body);
        Assert.False(buffer.Reader.TryRead(out _));
    }

    [Fact]
    public async Task Bulk_UsesTopLevel429WithRetryAfterWhenNothingWasAdmitted()
    {
        var buffer = new IngestBuffer(new TuningState());
        buffer.Resize(1, 1024 * 1024);
        Assert.True(buffer.TryEnqueueLog(new LogRecord { Body = "existing" }));
        const string payload = """
            {"index":{"_index":"logs","_id":"retry"}}
            {"message":"blocked"}
            """;
        var (result, retryAfter) = await PostAsync(buffer, payload);
        var response = Assert.IsType<ObjectResult>(result);
        Assert.Equal(429, response.StatusCode);
        Assert.Equal("1", retryAfter);
        var body = JsonSerializer.SerializeToElement(response.Value);
        Assert.Equal(429, body.GetProperty("status").GetInt32());
        Assert.Equal("es_rejected_execution_exception", body.GetProperty("error").GetProperty("type").GetString());
        Assert.Equal(1, buffer.GetStats().TotalBuffered);
    }

    [Fact]
    public async Task Bulk_AllowsAFollowingRecordToFitAfterAByteBudgetRejection()
    {
        var largeIndex = new string('x', 128);
        var request = $$$"""
            {"index":{"_index":"{{{largeIndex}}}","_id":"rejected"}}
            {"message":"{{{new string('x', 512)}}}"}
            {"index":{"_index":"logs","_id":"accepted"}}
            {"message":"fits"}
            """;
        var buffer = new IngestBuffer(new TuningState());
        buffer.Resize(8, Encoding.UTF8.GetByteCount(request));

        var (result, _) = await PostAsync(buffer, request);
        var response = Assert.IsType<EsBulkResponse>(Assert.IsType<OkObjectResult>(result).Value);
        var items = JsonSerializer.SerializeToElement(response.Items);
        Assert.Equal(429, items[0].GetProperty("index").GetProperty("status").GetInt32());
        AssertItem(items[1], "index", "accepted", 201);
        Assert.Equal(1, buffer.GetStats().Dropped["log"]);
        Assert.True(buffer.Reader.TryRead(out var accepted));
        Assert.Equal("""{"message":"fits"}""", Assert.IsType<LogRecord>(accepted.Record).Body);
        Assert.False(buffer.Reader.TryRead(out _));
    }

    private static async Task<(IActionResult Result, string RetryAfter)> PostAsync(IngestBuffer buffer, string payload)
    {
        var context = new DefaultHttpContext();
        using var body = new MemoryStream(Encoding.UTF8.GetBytes(payload));
        context.Request.Body = body;
        context.Request.Headers["X-Api-Key"] = "test-ingest";
        var controller = new EsBulkController(new IngestService(buffer), new EsBulkParserService(), new TestValidator(), new SystemOptions())
        {
            ControllerContext = new ControllerContext { HttpContext = context },
        };
        return (await controller.Bulk(null), context.Response.Headers["Retry-After"].ToString());
    }

    private static void AssertItem(JsonElement item, string action, string id, int status, string? errorType = null)
    {
        var result = item.GetProperty(action);
        Assert.Equal(status, result.GetProperty("status").GetInt32());
        Assert.Equal(id, result.GetProperty("_id").GetString());
        Assert.Equal("logs", result.GetProperty("_index").GetString());
        if (errorType is not null)
        {
            Assert.Equal(errorType, result.GetProperty("error").GetProperty("type").GetString());
        }
    }

    private sealed class TestValidator : IIngestKeyValidator
    {
        public Task<bool> ValidateAsync(string apiKey) => Task.FromResult(apiKey == "test-ingest");
    }
}
