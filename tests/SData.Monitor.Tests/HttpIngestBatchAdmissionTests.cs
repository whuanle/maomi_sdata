using System.Text;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using SData.Ingest;
using SData.Ingest.Api;
using SData.Ingest.Services;
using SData.Store;
using SData.Store.Models;
using Xunit;

namespace SData.Monitor.Tests;

public class HttpIngestBatchAdmissionTests
{
    [Theory]
    [InlineData(false, 3)]
    [InlineData(true, 3)]
    [InlineData(false, 4)]
    [InlineData(true, 4)]
    public async Task WholeBatch429_LeavesNoPrefixWhenTheSlotBudgetIsInsufficient(bool otlp, int count)
    {
        var buffer = new IngestBuffer(new TuningState());
        buffer.Resize(3, 1024 * 1024);
        Assert.True(buffer.TryEnqueueLog(new LogRecord { Body = "existing" }));

        var before = buffer.GetStats();
        var (result, context) = await SubmitAsync(buffer, otlp, count);
        AssertRejected(result, context, count, otlp);
        Assert.Equal(before.BufferedBytes, buffer.GetStats().BufferedBytes);
        Assert.Equal(1, buffer.ApproximateBufferedCount);
        Assert.Equal(1, buffer.GetStats().TotalBuffered);
        Assert.Equal(count, buffer.GetStats().Dropped["log"]);

        Assert.True(buffer.Reader.TryRead(out var seed));
        Assert.Equal("existing", Assert.IsType<LogRecord>(seed.Record).Body);
        buffer.ReleaseSlots(1);
        buffer.Resize(count, 1024 * 1024);

        var (retry, _) = await SubmitAsync(buffer, otlp, count);
        if (otlp)
        {
            Assert.IsType<OkObjectResult>(retry);
        }
        else
        {
            Assert.Equal(count, Assert.IsType<IngestResponse>(retry).Accepted);
        }
        Assert.Equal(count, buffer.GetStats().TotalBuffered);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task WholeBatch429_LeavesNoPrefixWhenMqOccupiesThePhysicalChannel(bool otlp)
    {
        const int occupied = 1_023;
        var buffer = new IngestBuffer(new SmallTuning());
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var mq = buffer.PersistLogsAsync(Enumerable.Repeat(new LogRecord(), occupied).ToArray(), stop.Token);
        try
        {
            var before = buffer.GetStats();
            Assert.Equal(occupied, before.TotalBuffered);
            Assert.Equal(0, buffer.ApproximateBufferedCount);

            var (result, context) = await SubmitAsync(buffer, otlp, 2);
            AssertRejected(result, context, 2, otlp);
            var after = buffer.GetStats();
            Assert.Equal(0, buffer.ApproximateBufferedCount);
            Assert.Equal(occupied, after.TotalBuffered);
            Assert.Equal(before.BufferedBytes, after.BufferedBytes);
            Assert.Equal(2, after.Dropped["log"]);
            Assert.False(mq.IsCompleted);
        }
        finally
        {
            await stop.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => mq);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task WholeBatch429_ReleasesTheSlotReservationWhenEstimatedBytesDoNotFit(bool otlp)
    {
        var buffer = new IngestBuffer(new TuningState());
        buffer.Resize(8, 220);
        Assert.True(buffer.TryEnqueueLog(new LogRecord()));
        var before = buffer.GetStats();

        var (result, context) = await SubmitAsync(buffer, otlp, 2);
        AssertRejected(result, context, 2, otlp);
        Assert.Equal(before.BufferedBytes, buffer.GetStats().BufferedBytes);
        Assert.Equal(1, buffer.ApproximateBufferedCount);
        Assert.Equal(1, buffer.GetStats().TotalBuffered);
        Assert.Equal(2, buffer.GetStats().Dropped["log"]);
    }

    private static async Task<(object? Result, DefaultHttpContext Context)> SubmitAsync(IngestBuffer buffer, bool otlp, int count)
    {
        var context = new DefaultHttpContext();
        var controllerContext = new ControllerContext { HttpContext = context };
        var ingestor = new IngestService(buffer);
        var parser = new OtlpParser();
        var proto = new OtlpProtoParserService();
        if (otlp)
        {
            var records = string.Join(',', Enumerable.Range(0, count)
                .Select(i => $$$"""{"body":{"stringValue":"item-{{{i}}}"}}"""));
            var json = "{\"resourceLogs\":[{\"scopeLogs\":[{\"logRecords\":[" + records + "]}]}]}";
            using var stream = new MemoryStream(Encoding.UTF8.GetBytes(json));
            context.Request.Body = stream;
            context.Request.ContentType = "application/json";
            var controller = new OtlpV1Controller(ingestor, parser, proto) { ControllerContext = controllerContext };
            return (await controller.Logs(), context);
        }

        var simple = new IngestController(ingestor, parser, proto) { ControllerContext = controllerContext };
        var payload = Enumerable.Range(0, count).Select(i => new IngestLogItem { Body = $"item-{i}" }).ToArray();
        var result = simple.Logs(payload);
        return ((object?)result.Result ?? result.Value, context);
    }

    private static void AssertRejected(object? result, DefaultHttpContext context, int count, bool otlp)
    {
        var rejection = Assert.IsType<ObjectResult>(result);
        Assert.Equal(429, rejection.StatusCode);
        Assert.Equal("1", context.Response.Headers["Retry-After"].ToString());
        if (!otlp)
        {
            var response = Assert.IsType<IngestResponse>(rejection.Value);
            Assert.Equal(0, response.Accepted);
            Assert.Equal(count, response.Dropped);
        }
    }

    private sealed class SmallTuning : ITuningState
    {
        public TuningSnapshot Snapshot => new();

        public int EffectiveCores => 1;

        public long MemoryLimitBytes => 100_000_000;

        public string DuckDbMemoryLimit => "50MB";

        public long DuckDbMemoryLimitBytes => 50_000_000;

        public int DuckDbThreads => 1;

        public int DuckDbMaxConcurrentQueries => 1;

        public int AgentsGlobalConcurrency => 1;

        public int AgentsPerKeyConcurrency => 1;

        public long ColdCacheMaxBytes => 1_000_000;

        public long AlertMaxPendingDeliveries => 1;

        public long BufferByteBudgetCeilingBytes => BufferByteBudgetBytes;

        public int BufferCapacityCeiling => BufferCapacity;

        public int BufferCapacity => 8;

        public long BufferByteBudgetBytes => 1_000_000;

        public int BatchSize => 8;

        public int FlushIntervalMs => 50;

        public void ApplyBufferAdjustment(BufferAdjustment adjustment) => throw new NotSupportedException();
    }
}
