using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using SData.Ingest;
using SData.Ingest.Api;
using SData.Ingest.Services;
using SData.Store;
using Xunit;

namespace SData.Monitor.Tests;

public class OtlpStreamingBudgetTests
{
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task OversizedRequest_StopsReadingBeforeEofAndReturns429(bool compressed, bool legacy)
    {
        var bytes = new byte[48 * 1024];
        RandomNumberGenerator.Fill(bytes);
        var json = Logs(Convert.ToBase64String(bytes));
        using var source = new ObservedBody(GetPayload(json, compressed));

        var buffer = new IngestBuffer(new TuningState());
        buffer.Resize(8, 8 * 1024);
        var (result, context) = await SubmitAsync(buffer, source, compressed, legacy);

        Assert.Equal(429, Assert.IsType<ObjectResult>(result).StatusCode);
        Assert.Equal("1", context.Response.Headers["Retry-After"].ToString());
        Assert.InRange(source.Position, 1, source.Length - 1);
        Assert.Equal(0, buffer.GetStats().TotalBuffered);
        Assert.Equal(0, buffer.GetStats().BufferedBytes);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RequestExactlyAtBudget_IsParsedAndAdmitted(bool compressed)
    {
        const string message = "complete message";
        var json = Logs(message);
        using var source = new ObservedBody(GetPayload(json, compressed));
        var buffer = new IngestBuffer(new TuningState());
        buffer.Resize(8, Encoding.UTF8.GetByteCount(json));

        var (result, _) = await SubmitAsync(buffer, source, compressed, legacy: false);

        Assert.IsType<OkObjectResult>(result);
        Assert.True(buffer.Reader.TryRead(out var row));
        Assert.Equal(message, Assert.IsType<SData.Store.Models.LogRecord>(row.Record).Body);
        Assert.False(buffer.Reader.TryRead(out _));
    }

    [Fact]
    public async Task BudgetThatShrinksAtEof_RejectsBeforeParsing()
    {
        var json = Logs("must wait");
        var buffer = new IngestBuffer(new TuningState());
        buffer.Resize(8, Encoding.UTF8.GetByteCount(json));
        using var source = new ObservedBody(Encoding.UTF8.GetBytes(json), () => buffer.Resize(8, 1));

        var (result, context) = await SubmitAsync(buffer, source, compressed: false, legacy: false);

        Assert.Equal(429, Assert.IsType<ObjectResult>(result).StatusCode);
        Assert.Equal("1", context.Response.Headers["Retry-After"].ToString());
        Assert.Equal(0, buffer.GetStats().TotalBuffered);
        Assert.Equal(0, buffer.GetStats().Dropped["log"]);
    }

    [Fact]
    public async Task InvalidGzip_ReturnsBadRequest()
    {
        var buffer = new IngestBuffer(new TuningState());
        using var source = new ObservedBody("invalid gzip"u8.ToArray());

        var (result, _) = await SubmitAsync(buffer, source, compressed: true, legacy: false);

        Assert.IsType<BadRequestObjectResult>(result);
        Assert.Equal(0, buffer.GetStats().TotalBuffered);
    }

    private static async Task<(IActionResult Result, DefaultHttpContext Context)> SubmitAsync(
        IngestBuffer buffer, Stream source, bool compressed, bool legacy)
    {
        var context = new DefaultHttpContext();
        context.Request.ContentType = "application/json";
        context.Request.Body = source;
        if (compressed)
        {
            context.Request.Headers.ContentEncoding = "gzip";
        }

        var controllerContext = new ControllerContext { HttpContext = context };
        var ingestor = new IngestService(buffer);
        var parser = new OtlpParser();
        var proto = new OtlpProtoParserService();
        if (legacy)
        {
            var controller = new IngestController(ingestor, parser, proto) { ControllerContext = controllerContext };
            return (await controller.OtlpLogs(), context);
        }

        var standard = new OtlpV1Controller(ingestor, parser, proto) { ControllerContext = controllerContext };
        return (await standard.Logs(), context);
    }

    private static string Logs(string body) =>
        $$$"""{"resourceLogs":[{"scopeLogs":[{"logRecords":[{"body":{"stringValue":"{{{body}}}"}}]}]}]}""";

    private static byte[] GetPayload(string json, bool compressed)
    {
        var bytes = Encoding.UTF8.GetBytes(json);
        if (!compressed)
        {
            return bytes;
        }

        using var output = new MemoryStream();
        using (var gzip = new GZipStream(output, CompressionLevel.Fastest, leaveOpen: true))
        {
            gzip.Write(bytes);
        }

        return output.ToArray();
    }

    private sealed class ObservedBody(byte[] bytes, Action? onEnd = null) : MemoryStream(bytes, writable: false)
    {
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (Position == Length)
            {
                onEnd?.Invoke();
            }

            return base.ReadAsync(buffer[..Math.Min(buffer.Length, 4096)], cancellationToken);
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
            => base.ReadAsync(buffer, offset, Math.Min(count, 4096), cancellationToken);
    }
}
