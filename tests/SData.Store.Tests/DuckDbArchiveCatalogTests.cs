using DuckDB.NET.Data;
using Microsoft.Extensions.Logging.Abstractions;
using SData.Infra.Configuration;
using SData.Store.Core;
using Xunit;

namespace SData.Store.Tests;

/// <summary>日表及冻结对象在运行时和重启后的查询可见性.</summary>
public sealed class DuckDbArchiveCatalogTests
{
    [Theory]
    [InlineData(TimeTables.MetricsPrefix)]
    [InlineData(TimeTables.LogsPrefix)]
    [InlineData(TimeTables.TracesPrefix)]
    public async Task FrozenObjectsKeepOrderAcrossRestartAndDrop(string prefix)
    {
        using var directory = new TestDirectory();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var token = timeout.Token;
        var day = new DateTimeOffset(2025, 11, 26, 0, 0, 0, TimeSpan.Zero);
        var daily = TimeTables.Name(prefix, day);
        string[] frozen;
        await using (var manager = directory.CreateManager())
        {
            await manager.InitializeAsync(token, threads: 2);
            await manager.EnsureDayTablesAsync(prefix, [day, day.AddDays(-3)], token);
            var first = await manager.FreezeDayAsync(prefix, day, token);
            Assert.NotNull(first);
            await manager.EnsureDayTablesAsync(prefix, [day], token);
            var second = await manager.FreezeDayAsync(prefix, day, token);
            Assert.NotNull(second);
            await manager.EnsureDayTablesAsync(prefix, [day], token);
            frozen = new[] { first, second }.Order(StringComparer.Ordinal).ToArray();
            Assert.Equal(frozen.Prepend(daily), manager.GetDayTables(prefix, day, day.AddDays(1)));
            Assert.Empty(manager.GetDayTables(prefix, day.AddDays(-1), day));
            if (prefix == TimeTables.TracesPrefix)
            {
                var name = TimeTables.DataTableName(prefix, day) + "_tid_idx";
                var indexes = await manager.QueryAsync("SELECT count(*) FROM duckdb_indexes() WHERE index_name = $name",
                    [new DuckDBParameter("name", name)], async reader =>
                    {
                        Assert.True(await reader.ReadAsync(token));
                        return reader.GetInt64(0);
                    }, token);
                Assert.Equal(1, indexes);
            }
        }

        await using var restarted = directory.CreateManager();
        await restarted.InitializeAsync(token, threads: 2);
        Assert.Equal(frozen.Prepend(daily), restarted.GetDayTables(prefix, day.ToOffset(TimeSpan.FromHours(8)), day.AddDays(1)));
        restarted.HidePublishedSnapshot(frozen[0]);
        Assert.Equal([daily, frozen[1]], restarted.GetDayTables(prefix, day, day.AddDays(1)));
        Assert.Contains(frozen[0], restarted.GetManagedTables(prefix));

        await restarted.DropTableAsync(frozen[0], token);
        await restarted.DropTableAsync(frozen[1], token);
        Assert.Equal(daily, Assert.Single(restarted.GetDayTables(prefix, day, day.AddDays(1))));
        Assert.DoesNotContain(restarted.GetManagedTables(prefix), TimeTables.IsArchive);
        if (TimeTables.IsViewBacked(prefix))
        {
            foreach (var name in frozen)
            {
                var (data, resource) = TimeTables.ArchiveCompanions(prefix, name);
                Assert.DoesNotContain(data, restarted.GetManagedTables(data));
                Assert.DoesNotContain(resource, restarted.GetManagedTables(resource));
            }
        }
    }

    [Fact]
    public async Task CancelledViewDropKeepsFrozenObjectRetryable()
    {
        using var directory = new TestDirectory();
        await using var manager = directory.CreateManager();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var token = timeout.Token;
        const string prefix = TimeTables.LogsPrefix;
        var day = new DateTimeOffset(2025, 11, 26, 0, 0, 0, TimeSpan.Zero);
        await manager.InitializeAsync(token, threads: 2);
        await manager.EnsureDayTablesAsync(prefix, [day], token);
        var frozen = await manager.FreezeDayAsync(prefix, day, token);
        Assert.NotNull(frozen);

        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => manager.DropTableAsync(frozen, cancelled.Token));
        Assert.Equal(frozen, Assert.Single(manager.GetDayTables(prefix, day, day.AddDays(1))));
        Assert.Equal(0, await manager.CountAsync(frozen, token));

        await manager.DropTableAsync(frozen, token);
        Assert.Empty(manager.GetDayTables(prefix, day, day.AddDays(1)));
        Assert.Empty(manager.GetManagedTables(prefix));
    }

    [Fact]
    public async Task FailedCompanionDropRollsBackFrozenViewDeletion()
    {
        using var directory = new TestDirectory();
        await using var manager = directory.CreateManager();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var token = timeout.Token;
        const string prefix = TimeTables.LogsPrefix;
        var day = new DateTimeOffset(2025, 11, 26, 0, 0, 0, TimeSpan.Zero);
        await manager.InitializeAsync(token, threads: 2);
        await manager.EnsureDayTablesAsync(prefix, [day], token);
        var frozen = await manager.FreezeDayAsync(prefix, day, token);
        Assert.NotNull(frozen);
        var (data, resource) = TimeTables.ArchiveCompanions(prefix, frozen);

        // 用同名视图模拟伴生表删除报错，触发冻结视图清理事务回滚。
        const string backup = "fixture_resource_backup";
        await manager.ExecuteWriteAsync($"ALTER TABLE {resource} RENAME TO {backup}", cancellationToken: token);
        await manager.ExecuteWriteAsync($"CREATE VIEW {resource} AS SELECT * FROM {backup}", cancellationToken: token);
        await Assert.ThrowsAsync<DuckDBException>(() => manager.DropTableAsync(frozen, token));
        Assert.Equal(frozen, Assert.Single(manager.GetDayTables(prefix, day, day.AddDays(1))));
        Assert.Equal(0, await manager.CountAsync(data, token));

        await manager.ExecuteWriteAsync($"DROP VIEW {resource}", cancellationToken: token);
        await manager.ExecuteWriteAsync($"ALTER TABLE {backup} RENAME TO {resource}", cancellationToken: token);
        Assert.Equal(0, await manager.CountAsync(frozen, token));
        await manager.DropTableAsync(frozen, token);
        Assert.Empty(manager.GetDayTables(prefix, day, day.AddDays(1)));
    }

    [Fact]
    public async Task BlockedLegacyTraceFreezePreservesIndexesAndAllowsRetryAfterRestart()
    {
        using var directory = new TestDirectory();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var token = timeout.Token;
        const string prefix = TimeTables.TracesPrefix;
        const string extraIndex = "fixture_extra_span_idx";
        var day = new DateTimeOffset(2025, 11, 26, 0, 0, 0, TimeSpan.Zero);
        var table = TimeTables.Name(prefix, day);
        var standardIndex = table + "_tid_idx";
        await SeedLegacyTraceAsync(directory, table, withIndex: true, extraIndex: extraIndex, token: token);

        await using (var manager = directory.CreateManager())
        {
            await manager.InitializeAsync(token, threads: 2);
            var error = await Assert.ThrowsAsync<DuckDBException>(() => manager.FreezeDayAsync(prefix, day, token));
            Assert.Contains("depend", error.Message, StringComparison.OrdinalIgnoreCase);
            Assert.Equal([extraIndex, standardIndex], await ReadIndexesAsync(manager, table, token));
            Assert.Equal(table, Assert.Single(manager.GetDayTables(prefix, day, day.AddDays(1))));
            Assert.Equal(1, await manager.CountAsync(table, token));

            using (await manager.LockWriteAsync(token))
            using (var cancelled = CancellationTokenSource.CreateLinkedTokenSource(token))
            {
                var freezing = manager.FreezeDayAsync(prefix, day, cancelled.Token);
                Assert.False(freezing.IsCompleted);
                await cancelled.CancelAsync();
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => freezing);
            }

            Assert.Equal([extraIndex, standardIndex], await ReadIndexesAsync(manager, table, token));
        }

        await using var restarted = directory.CreateManager();
        await restarted.InitializeAsync(token, threads: 2);
        Assert.Equal([extraIndex, standardIndex], await ReadIndexesAsync(restarted, table, token));
        await restarted.ExecuteWriteAsync($"DROP INDEX {extraIndex}", cancellationToken: token);
        var frozen = await restarted.FreezeDayAsync(prefix, day, token);
        Assert.NotNull(frozen);
        Assert.Equal(frozen, Assert.Single(restarted.GetDayTables(prefix, day, day.AddDays(1))));
        Assert.Equal(1, await restarted.CountAsync(frozen, token));
        Assert.Empty(await ReadIndexesAsync(restarted, frozen, token));
        Assert.DoesNotContain(table, restarted.GetManagedTables(prefix));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task LegacyTraceFreezeKeepsArchivedRowsAndReleasesHotIndexName(bool withIndex)
    {
        using var directory = new TestDirectory();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var token = timeout.Token;
        const string prefix = TimeTables.TracesPrefix;
        var day = new DateTimeOffset(2025, 11, 26, 0, 0, 0, TimeSpan.Zero);
        var table = TimeTables.Name(prefix, day);
        await SeedLegacyTraceAsync(directory, table, withIndex, extraIndex: null, token: token);
        await using var manager = directory.CreateManager();
        await manager.InitializeAsync(token, threads: 2);
        var frozen = await manager.FreezeDayAsync(prefix, day, token);
        Assert.NotNull(frozen);
        Assert.Equal(1, await manager.CountAsync(frozen, token));
        Assert.Empty(await ReadIndexesAsync(manager, frozen, token));

        await manager.EnsureDayTablesAsync(prefix, [day], token);
        Assert.Equal([table, frozen], manager.GetDayTables(prefix, day, day.AddDays(1)));
        var dataTable = TimeTables.DataTableName(prefix, day);
        Assert.Equal([dataTable + "_tid_idx"], await ReadIndexesAsync(manager, dataTable, token));
    }

    private static async Task SeedLegacyTraceAsync(TestDirectory directory, string table, bool withIndex, string? extraIndex, CancellationToken token)
    {
        await using var initial = directory.CreateManager();
        await initial.InitializeAsync(token, threads: 2);
        await initial.ExecuteWriteAsync($"CREATE TABLE {table} AS SELECT 'trace-fixture' AS trace_id, 'span-fixture' AS span_id",
            cancellationToken: token);
        if (withIndex)
        {
            await initial.ExecuteWriteAsync($"CREATE INDEX {table}_tid_idx ON {table}(trace_id)", cancellationToken: token);
        }

        if (extraIndex is not null)
        {
            await initial.ExecuteWriteAsync($"CREATE INDEX {extraIndex} ON {table}(span_id)", cancellationToken: token);
        }
    }

    private static Task<List<string>> ReadIndexesAsync(DuckDbConnectionManager manager, string table, CancellationToken token) =>
        manager.QueryAsync("SELECT index_name FROM duckdb_indexes() WHERE table_name = $table ORDER BY index_name",
            [new DuckDBParameter("table", table)], async reader =>
            {
                var names = new List<string>();
                while (await reader.ReadAsync(token))
                {
                    names.Add(reader.GetString(0));
                }

                return names;
            }, token);

    private sealed class TestDirectory : IDisposable
    {
        private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("sdata-archive-catalog-");

        public DuckDbConnectionManager CreateManager()
        {
            var options = new SystemOptions();
            options.DuckDb.Path = Path.Combine(_root.FullName, "archive-catalog.duckdb");
            options.Ingest.TraceIndexEnabled = true;
            return new DuckDbConnectionManager(options, NullLogger<DuckDbConnectionManager>.Instance);
        }

        public void Dispose() => _root.Delete(recursive: true);
    }
}
