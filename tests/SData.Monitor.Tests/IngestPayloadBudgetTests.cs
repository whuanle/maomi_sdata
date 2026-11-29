using System.Text;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;
using SData.Infra.Configuration;
using SData.Infra.Services;
using SData.Rum;
using SData.Rum.Api.Controllers;
using SData.Rum.Services;
using SData.Store;
using SData.Store.Core;
using SData.Store.Models;
using Xunit;

namespace SData.Monitor.Tests;

public class IngestPayloadBudgetTests
{
    [Theory]
    [InlineData(IngestKind.RumEvent, TimeTables.RumEventPrefix)]
    [InlineData(IngestKind.RumSession, TimeTables.RumSessionPrefix)]
    [InlineData(IngestKind.RumReplay, TimeTables.RumReplayPrefix)]
    [InlineData(IngestKind.MqConsumption, TimeTables.MqConsumptionPrefix)]
    public async Task PayloadBudget_RejectsOneByteBelowItsReservationAndClearsAfterCommit(IngestKind kind, string prefix)
    {
        var root = Directory.CreateTempSubdirectory("sdata-payload-budget-");
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        var token = deadline.Token;
        try
        {
            var tuning = new TuningState();
            var buffer = new IngestBuffer(tuning);
            var now = DateTimeOffset.UtcNow;
            var (enqueue, reservation) = Sample(buffer, kind, now);
            var key = kind.ToString().ToLowerInvariant();

            buffer.Resize(8, reservation - 1);
            Assert.False(enqueue());
            var rejected = buffer.GetStats();
            Assert.Equal(0, rejected.TotalBuffered);
            Assert.Equal(0, rejected.BufferedBytes);
            Assert.Equal(1, rejected.Dropped[key]);

            buffer.Resize(8, reservation);
            Assert.True(enqueue());
            var accepted = buffer.GetStats();
            Assert.Equal(1, accepted.Buffered[key]);
            Assert.Equal(reservation, accepted.BufferedBytes);
            Assert.Equal(1, accepted.Dropped[key]);

            var options = new SystemOptions();
            options.DuckDb.Path = Path.Combine(root.FullName, "payload.duckdb");
            await using var manager = new DuckDbConnectionManager(options, NullLogger<DuckDbConnectionManager>.Instance);
            await manager.InitializeAsync(token, threads: 2);
            var ids = new DefaultIdProvider(1);
            using var writer = new IngestWriterService(buffer, manager, tuning, new ResourceInterner(ids), ids,
                NullLogger<IngestWriterService>.Instance);
            await writer.StartAsync(token);
            try
            {
                while (buffer.GetStats().Processed[key] == 0)
                {
                    await Task.Delay(10, token);
                }

                var committed = buffer.GetStats();
                Assert.Equal(1, committed.Processed[key]);
                Assert.Equal(0, committed.TotalBuffered);
                Assert.Equal(0, committed.BufferedBytes);
                Assert.Equal(1, await manager.CountAsync(TimeTables.Name(prefix, now), token));
            }
            finally
            {
                await writer.StopAsync(CancellationToken.None);
            }
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task ReplayBeacon_Returns429WhenLargeAndAcceptsAFollowingSmallChunk()
    {
        var buffer = new IngestBuffer(new TuningState());
        buffer.Resize(8, 512);
        var service = new RumBeaconService(buffer, originPolicy: new TestOriginPolicy());
        var controller = new RumBeaconController(service)
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() },
        };

        Assert.Equal(429, Assert.IsType<StatusCodeResult>(await BeaconAsync(new string('A', 4096))).StatusCode);
        Assert.Equal(0, buffer.GetStats().BufferedBytes);
        Assert.IsType<NoContentResult>(await BeaconAsync("AAAA"));
        Assert.Equal(1, buffer.GetStats().Buffered["rumreplay"]);
        Assert.Equal(1, buffer.GetStats().Dropped["rumreplay"]);

        async Task<IActionResult> BeaconAsync(string blob)
        {
            var body = $$"""
                {"projectKey":"project","sessionId":"session","events":[{"type":"replay-chunk","seq":1,"blobBase64":"{{blob}}"}]}
                """;
            using var stream = new MemoryStream(Encoding.UTF8.GetBytes(body));
            controller.Request.Body = stream;
            return await controller.Beacon();
        }
    }

    private static (Func<bool> Enqueue, long Reservation) Sample(IngestBuffer buffer, IngestKind kind, DateTimeOffset now)
    {
        const string project = "项目";
        const string session = "会话";
        const string eventType = "custom";
        const string eventName = "事件";
        const string pagePath = "/检查";
        const string domain = "例子.test";
        const string rule = "观测.*";
        const string matchMode = "regex";
        const string state = "consuming";
        var userAgent = "设备" + new string('测', 256);
        var json = "{\"详情\":\"🧪" + new string('测', 256) + "\"}";
        var blob = new string('A', 4096);

        return kind switch
        {
            IngestKind.RumEvent => (() => buffer.TryEnqueueRumEvent(new RumEventRecord
            {
                ProjectKey = project, SessionId = session, EventType = eventType, EventName = eventName,
                PagePath = pagePath, PayloadJson = json, Timestamp = now,
            }), Reservation(project, session, eventType, eventName, pagePath, json)),
            IngestKind.RumSession => (() => buffer.TryEnqueueRumSession(new RumSessionRecord
            {
                ProjectKey = project, SessionId = session, Domain = domain, UserAgent = userAgent, Timestamp = now,
            }), Reservation(project, session, domain, userAgent)),
            IngestKind.RumReplay => (() => buffer.TryEnqueueRumReplay(new RumReplayRecord
            {
                ProjectKey = project, SessionId = session, BlobBase64 = blob, Seq = 1, Timestamp = now,
            }), Reservation(project, session, blob)),
            IngestKind.MqConsumption => (() => buffer.TryEnqueueMqConsumption(new MqConsumptionRecord
            {
                InstanceId = 1, SessionId = session, Rule = rule, MatchMode = matchMode, State = state,
                DiagnosticsJson = json, Timestamp = now,
            }), Reservation(session, rule, matchMode, state, json)),
            _ => throw new ArgumentOutOfRangeException(nameof(kind)),
        };
    }

    private static long Reservation(params string[] fields) => 192L + fields.Sum(field => Encoding.UTF8.GetByteCount(field));

    private sealed class TestOriginPolicy : IRumOriginPolicy
    {
        public bool Allows(string projectKey, string? origin) => projectKey == "project";
        public bool AllowsAny(string? origin) => true;
    }
}
