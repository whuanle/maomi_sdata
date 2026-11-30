using global::Xunit;
using SData.Store;
using SData.Store.QueryDsl;

namespace SData.Store.Tests;

/// <summary>
/// DSL 缓存保留精确时间范围和响应格式.
/// </summary>
public class CachedQueryDslExecutorTests
{
    [Fact]
    public async Task S3SourceChangeRefreshesCachedResult()
    {
        var inner = new CountingExecutor();
        long generation = 1;
        var cached = new CachedQueryDslExecutor(inner, () => generation);
        var to = DateTimeOffset.UtcNow.AddDays(-1);
        var model = Query(to.AddMinutes(-5), to);

        var before = await cached.ExecuteAsync(model, DataDomain.Logs);
        Assert.Same(before, await cached.ExecuteAsync(model, DataDomain.Logs));
        generation++;
        var after = await cached.ExecuteAsync(model, DataDomain.Logs);

        Assert.NotSame(before, after);
        Assert.Same(after, await cached.ExecuteAsync(model, DataDomain.Logs));
        Assert.Equal(2, inner.Windows.Count);
    }

    [Fact]
    public async Task HistoricalWindow_ReusesOnlyMatchingResponseFormat()
    {
        var inner = new CountingExecutor();
        var cached = new CachedQueryDslExecutor(inner);
        var to = DateTimeOffset.UtcNow.AddDays(-1);
        var from = to.AddMinutes(-5);

        var first = await cached.ExecuteAsync(Query(from, to), DataDomain.Logs);
        var second = await cached.ExecuteAsync(Query(from, to), DataDomain.Logs);
        var columnar = await cached.ExecuteAsync(Query(from, to, columnar: true), DataDomain.Logs);

        Assert.Same(first, second);
        Assert.True(columnar.Columnar);
        Assert.Equal([(from, to), (from, to)], inner.Windows);
    }

    [Fact]
    public async Task RecentWindows_WithSameDuration_KeepTheirOwnBounds()
    {
        var inner = new CountingExecutor();
        var cached = new CachedQueryDslExecutor(inner);
        var to = DateTimeOffset.UtcNow.AddSeconds(10);
        var from = to.AddMinutes(-5);

        await cached.ExecuteAsync(Query(from, to), DataDomain.Logs);
        await cached.ExecuteAsync(Query(from.AddSeconds(1), to.AddSeconds(1)), DataDomain.Logs);

        Assert.Equal([(from, to), (from.AddSeconds(1), to.AddSeconds(1))], inner.Windows);
    }

    private static QueryDslModel Query(DateTimeOffset from, DateTimeOffset to, bool columnar = false)
        => new() { Range = new() { From = from, To = to }, Columnar = columnar };

    private sealed class CountingExecutor : IQueryDslExecutor
    {
        public List<(DateTimeOffset From, DateTimeOffset To)> Windows { get; } = [];

        public Task<SearchDslResponse> ExecuteAsync(QueryDslModel model, DataDomain domain, CancellationToken cancellationToken = default)
        {
            Windows.Add((model.Range!.From, model.Range.To));
            return Task.FromResult(new SearchDslResponse { Columnar = model.Columnar });
        }
    }
}
