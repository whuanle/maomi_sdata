using System.Text.Json;
using Microsoft.Extensions.Caching.Memory;
using SData.Store.Models;

namespace SData.Store;

/// <summary>
/// 分析查询结果短 TTL 缓存装饰器，按原始时间窗口和查询参数复用结果.
/// 仅装饰 ExecuteSearchAsync（统一搜索直查）；告警计数与受限 ExecuteAsync 直通。
/// </summary>
public class CachedAnalyticsExecutor : IAnalyticsExecutor
{
    private const int CacheMaxRows = 1000;

    private static readonly TimeSpan CacheTtl = TimeSpan.FromSeconds(5);

    /// <summary>结果缓存最大条目数.</summary>
    private const int CacheMaxEntries = 256;

    private readonly IAnalyticsExecutor _inner;
    private readonly MemoryCache _cache;
    private readonly Func<long> _readS3Generation;

    /// <summary>
    /// Initializes a new instance of the <see cref="CachedAnalyticsExecutor"/> class.
    /// </summary>
    /// <param name="inner">内层执行器.</param>
    public CachedAnalyticsExecutor(IAnalyticsExecutor inner)
        : this(inner, static () => 0)
    {
    }

    internal CachedAnalyticsExecutor(IAnalyticsExecutor inner, Func<long> readS3Generation)
    {
        _inner = inner;
        _readS3Generation = readS3Generation;
        _cache = new MemoryCache(new MemoryCacheOptions
        {
            SizeLimit = CacheMaxEntries,
        });
    }

    /// <inheritdoc/>
    public Task<AlertCountResult> ExecuteAlertCountAsync(AlertCountQuery query, CancellationToken cancellationToken = default)
        => _inner.ExecuteAlertCountAsync(query, cancellationToken);

    /// <inheritdoc/>
    public Task<AnalyticsQueryResult> ExecuteAsync(string sql, int rowLimit = 1000, CancellationToken cancellationToken = default)
        => _inner.ExecuteAsync(sql, rowLimit, cancellationToken);

    /// <inheritdoc/>
    public async Task<AnalyticsQueryResult> ExecuteSearchAsync(string sql, DateTimeOffset from, DateTimeOffset to, int rowLimit = 500, IReadOnlyDictionary<string, object?>? parameters = null, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (from == default || to == default || from >= to)
        {
            return await _inner.ExecuteSearchAsync(sql, from, to, rowLimit, parameters, cancellationToken);
        }

        var generation = _readS3Generation();
        var queryKey = JsonSerializer.Serialize(new
        {
            sql,
            from = from.UtcTicks,
            to = to.UtcTicks,
            rowLimit,
            parameters,
        }, JsonOpts);
        var key = (generation, queryKey);
        if (_cache.TryGetValue(key, out AnalyticsQueryResult? cached) && cached != null && generation == _readS3Generation())
        {
            return cached;
        }

        var result = await _inner.ExecuteSearchAsync(sql, from, to, rowLimit, parameters, cancellationToken);
        if (result.Rows.Count <= CacheMaxRows && generation == _readS3Generation())
        {
            _cache.Set(key, result, new MemoryCacheEntryOptions
            {
                Size = 1,
                AbsoluteExpirationRelativeToNow = CacheTtl,
            });
        }

        return result;
    }

    private static readonly JsonSerializerOptions JsonOpts = new(JsonSerializerDefaults.General);
}
