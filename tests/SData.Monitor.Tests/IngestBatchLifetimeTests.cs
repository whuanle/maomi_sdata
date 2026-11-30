using System.Runtime.CompilerServices;
using Microsoft.Extensions.Logging.Abstractions;
using SData.Infra.Configuration;
using SData.Infra.Services;
using SData.Store;
using SData.Store.Core;
using SData.Store.Models;
using Xunit;

namespace SData.Monitor.Tests;

public class IngestBatchLifetimeTests
{
    [Fact]
    public async Task IdleWriter_ReleasesCommittedPayloadsBeforeAnotherBatchArrives()
    {
        var root = Directory.CreateTempSubdirectory("sdata-batch-lifetime-");
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var token = deadline.Token;
        try
        {
            var options = new SystemOptions();
            options.DuckDb.Path = Path.Combine(root.FullName, "lifetime.duckdb");
            await using var manager = new DuckDbConnectionManager(options, NullLogger<DuckDbConnectionManager>.Instance);
            await manager.InitializeAsync(token, threads: 2);
            var tuning = new TuningState();
            var buffer = new IngestBuffer(tuning);
            buffer.Resize(8, 1024 * 1024);
            var now = DateTimeOffset.UtcNow;
            var (log, replay) = EnqueuePayloads(buffer, now);

            var ids = new DefaultIdProvider(1);
            using var writer = new IngestWriterService(buffer, manager, tuning, new ResourceInterner(ids), ids,
                NullLogger<IngestWriterService>.Instance);
            await writer.StartAsync(token);
            try
            {
                while (buffer.GetStats() is var stats && (stats.Processed["log"] != 1 || stats.Processed["rumreplay"] != 1))
                {
                    await Task.Delay(10, token);
                }

                Assert.Equal(0, buffer.GetStats().BufferedBytes);
                Assert.Equal(1, await manager.CountAsync(TimeTables.Name(TimeTables.LogsPrefix, now), token));
                Assert.Equal(1, await manager.CountAsync(TimeTables.Name(TimeTables.RumReplayPrefix, now), token));

                for (var attempt = 0; attempt < 20 && (log.IsAlive || replay.IsAlive); attempt++)
                {
                    // 让后台循环完成回执，随后在没有新数据的情况下验证载荷可被回收。
                    await Task.Delay(20, token);
                    GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: true);
                }

                Assert.False(log.IsAlive, "The idle writer still holds the committed log body.");
                Assert.False(replay.IsAlive, "The idle writer still holds the committed replay blob.");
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

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static (WeakReference Log, WeakReference Replay) EnqueuePayloads(IngestBuffer buffer, DateTimeOffset time)
    {
        var body = new string('L', 64 * 1024);
        var blob = new string('A', 64 * 1024);
        Assert.True(buffer.TryEnqueueLog(new LogRecord { Timestamp = time, Body = body }));
        Assert.True(buffer.TryEnqueueRumReplay(new RumReplayRecord
        {
            Timestamp = time, ProjectKey = "test", SessionId = "test", BlobBase64 = blob, Seq = 1,
        }));
        return (new(body), new(blob));
    }
}
