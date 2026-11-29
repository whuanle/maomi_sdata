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
