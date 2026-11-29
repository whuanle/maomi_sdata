using Microsoft.Extensions.Logging.Abstractions;
using SData.Infra.Configuration;
using SData.Infra.Services;
using SData.Store.Core;
using SData.Store.Models;
using Xunit;

namespace SData.Store.Tests;

/// <summary>资源字典必须与数据分区和事务一起提交.</summary>
[Collection("content-root-serial")]
public class ResourceDictionaryTests
{
    private const string Resource = """{"service.name":"checkout"}""";

    [Fact]
    public async Task SameResource_IsAvailableInBothDomainsAndDays()
    {
        await using var harness = await Harness.OpenAsync();
        var today = DateTimeOffset.UtcNow;
        var yesterday = today.AddDays(-1);

        await harness.FlushAsync(
            Log(today), Log(today), Log(yesterday),
            new IngestItem(IngestKind.Trace, new SpanRecord
            {
                Timestamp = today,
                TraceId = "00000000000000000000000000000001",
                SpanId = "0000000000000001",
                ResourceJson = Resource,
            }));

        await harness.FlushAsync(Log(today));

        Assert.Equal([Resource, Resource, Resource], await harness.ReadResourcesAsync(TimeTables.Name(TimeTables.LogsPrefix, today)));
        Assert.Equal([Resource], await harness.ReadResourcesAsync(TimeTables.Name(TimeTables.LogsPrefix, yesterday)));
        Assert.Equal([Resource], await harness.ReadResourcesAsync(TimeTables.Name(TimeTables.TracesPrefix, today)));
        Assert.Equal(1, await harness.Manager.CountAsync(TimeTables.ResTableName(TimeTables.LogsPrefix, today)));
    }

    [Fact]
    public async Task FailedAppend_DoesNotLeaveAResourceReferenceWithoutARow()
    {
        await using var harness = await Harness.OpenAsync();
        var now = DateTimeOffset.UtcNow;
        var records = new[] { Log(now) };
        harness.Ids.FailWhenAssigningLogId = true;

        await Assert.ThrowsAsync<InvalidOperationException>(() => harness.FlushAsync(records));
        await harness.FlushAsync(records);

        Assert.Equal([Resource], await harness.ReadResourcesAsync(TimeTables.Name(TimeTables.LogsPrefix, now)));
        Assert.Equal(1, await harness.Manager.CountAsync(TimeTables.ResTableName(TimeTables.LogsPrefix, now)));
    }

    [Fact]
    public async Task FrozenPartition_AndRecreatedHotPartitionRetainTheirResources()
    {
        await using var harness = await Harness.OpenAsync();
        var day = DateTimeOffset.UtcNow.AddDays(-1);
        var view = TimeTables.Name(TimeTables.LogsPrefix, day);

        await harness.FlushAsync(Log(day));
        var snapshot = await harness.Manager.FreezeDayAsync(TimeTables.LogsPrefix, day, default);
        Assert.NotNull(snapshot);
        await harness.FlushAsync(Log(day));

        Assert.Equal([Resource], await harness.ReadResourcesAsync(snapshot));
        Assert.Equal([Resource], await harness.ReadResourcesAsync(view));
    }

    private static IngestItem Log(DateTimeOffset time)
        => new(IngestKind.Log, new LogRecord { Timestamp = time, Body = "sample", ResourceJson = Resource });

    private sealed class FailingIdProvider : IIdProvider
    {
        private long _next;

        public bool FailWhenAssigningLogId { get; set; }

        public long GetLongId()
        {
            // 第一个编号分配给资源字典，第二个分配给已开始追加的日志行。
            if (FailWhenAssigningLogId && _next == 1)
            {
                FailWhenAssigningLogId = false;
                throw new InvalidOperationException("test append failure");
            }

            return ++_next;
        }
    }

    private sealed class Harness(string directory, DuckDbConnectionManager manager, IngestWriterService writer, FailingIdProvider ids) : IAsyncDisposable
    {
        public DuckDbConnectionManager Manager { get; } = manager;

        public FailingIdProvider Ids { get; } = ids;

        public static async Task<Harness> OpenAsync()
        {
            var directory = Directory.CreateTempSubdirectory("sdata-resource-dictionary-").FullName;
            var options = new SystemOptions { DuckDb = { Path = Path.Combine(directory, "store.duckdb") } };
            var tuning = new TuningState();
            var ids = new FailingIdProvider();
            var manager = new DuckDbConnectionManager(options, NullLogger<DuckDbConnectionManager>.Instance);
            try
            {
                await manager.InitializeAsync();
                var writer = new IngestWriterService(new IngestBuffer(tuning), manager, tuning, new ResourceInterner(ids), ids, NullLogger<IngestWriterService>.Instance);
                return new Harness(directory, manager, writer, ids);
            }
            catch
            {
                await manager.DisposeAsync();
                Directory.Delete(directory, recursive: true);
                throw;
            }
        }

        public Task FlushAsync(params IngestItem[] items) => writer.FlushAsync([.. items], default);

        public Task<List<string?>> ReadResourcesAsync(string table)
            => Manager.QueryAsync($"SELECT CAST(resource AS VARCHAR) FROM {table}", null, async reader =>
            {
                var resources = new List<string?>();
                while (await reader.ReadAsync())
                {
                    resources.Add(reader.IsDBNull(0) ? null : reader.GetString(0));
                }

                return resources;
            });

        public async ValueTask DisposeAsync()
        {
            writer.Dispose();
            await Manager.DisposeAsync();
            Directory.Delete(directory, recursive: true);
        }
    }
}
