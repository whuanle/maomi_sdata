using global::Xunit;
using SData.Store;
using SData.Store.Models;

namespace SData.Store.Tests;

/// <summary>
/// 分析查询缓存按调用方指定的完整时间范围复用结果.
/// </summary>
public class CachedAnalyticsExecutorTests
{
    [Fact]
    public async Task S3SourceChangeRefreshesCachedResult()
    {
        const string sql = "SELECT count(*) FROM {{logs}}";
        var inner = new CountingExecutor();
        long generation = 1;
        var cached = new CachedAnalyticsExecutor(inner, () => generation);
        var to = DateTimeOffset.UtcNow.AddDays(-1);
        var from = to.AddMinutes(-5);

        var before = await cached.ExecuteSearchAsync(sql, from, to);
        Assert.Same(before, await cached.ExecuteSearchAsync(sql, from, to));
        generation++;
        var after = await cached.ExecuteSearchAsync(sql, from, to);

        Assert.NotSame(before, after);
        Assert.Same(after, await cached.ExecuteSearchAsync(sql, from, to));
        Assert.Equal(2, inner.Windows.Count);
    }

    [Fact]
    public async Task HistoricalWindow_ReusesResultWithoutRewritingBounds()
    {
        var inner = new CountingExecutor();
        var cached = new CachedAnalyticsExecutor(inner);
        var to = DateTimeOffset.UtcNow.AddDays(-1);
        var from = to.AddMinutes(-5);

        var first = await cached.ExecuteSearchAsync("SELECT count(*) FROM {{logs}}", from, to);
        var second = await cached.ExecuteSearchAsync("SELECT count(*) FROM {{logs}}", from, to);

        Assert.Same(first, second);
        Assert.Equal((from, to), Assert.Single(inner.Windows));
    }

    [Fact]
    public async Task RecentWindows_WithSameDuration_KeepTheirOwnBounds()
    {
        var inner = new CountingExecutor();
        var cached = new CachedAnalyticsExecutor(inner);
        var to = DateTimeOffset.UtcNow.AddSeconds(10);
        var from = to.AddMinutes(-5);

        await cached.ExecuteSearchAsync("SELECT count(*) FROM {{logs}}", from, to);
        await cached.ExecuteSearchAsync("SELECT count(*) FROM {{logs}}", from.AddSeconds(1), to.AddSeconds(1));

        Assert.Equal([(from, to), (from.AddSeconds(1), to.AddSeconds(1))], inner.Windows);
    }

    [Fact]
    public async Task AlertCount_BypassesCache()
    {
        var inner = new CountingExecutor();
        var cached = new CachedAnalyticsExecutor(inner);
        var query = new AlertCountQuery("logs", "level = 'ERROR'", new Dictionary<string, object?>(), DateTimeOffset.UtcNow.AddMinutes(-5), DateTimeOffset.UtcNow, 100);

        var result = await cached.ExecuteAlertCountAsync(query);

        Assert.Equal(7, result.Count);
        Assert.Empty(inner.Windows);
    }

    private sealed class CountingExecutor : IAnalyticsExecutor
    {
        public List<(DateTimeOffset From, DateTimeOffset To)> Windows { get; } = [];

        public Task<AlertCountResult> ExecuteAlertCountAsync(AlertCountQuery query, CancellationToken cancellationToken = default)
            => Task.FromResult(new AlertCountResult(7, false));

        public Task<AnalyticsQueryResult> ExecuteAsync(string sql, int rowLimit = 1000, CancellationToken cancellationToken = default)
            => Task.FromResult(new AnalyticsQueryResult());

        public Task<AnalyticsQueryResult> ExecuteSearchAsync(string sql, DateTimeOffset from, DateTimeOffset to, int rowLimit = 500, IReadOnlyDictionary<string, object?>? parameters = null, CancellationToken cancellationToken = default)
        {
            Windows.Add((from, to));
            return Task.FromResult(new AnalyticsQueryResult());
        }
    }
}
