using System.Text.Json;
using Microsoft.Extensions.Caching.Memory;
using SData.Store.QueryDsl;

namespace SData.Store;

/// <summary>
/// DSL 查询结果短 TTL 缓存装饰器，按数据域和包含原始时间窗口的查询模型复用结果.
/// </summary>
public class CachedQueryDslExecutor : IQueryDslExecutor
{
    private const int CacheMaxRows = 1000;

    private static readonly TimeSpan CacheTtl = TimeSpan.FromSeconds(5);

    /// <summary>结果缓存最大条目数.</summary>
    private const int CacheMaxEntries = 256;

    private readonly IQueryDslExecutor _inner;
    private readonly MemoryCache _cache;
    private readonly Func<long> _readS3Generation;

    /// <summary>
    /// Initializes a new instance of the <see cref="CachedQueryDslExecutor"/> class.
    /// </summary>
    /// <param name="inner">内层执行器.</param>
    public CachedQueryDslExecutor(IQueryDslExecutor inner)
        : this(inner, static () => 0)
    {
    }

    internal CachedQueryDslExecutor(IQueryDslExecutor inner, Func<long> readS3Generation)
    {
        _inner = inner;
        _readS3Generation = readS3Generation;
        _cache = new MemoryCache(new MemoryCacheOptions
        {
            SizeLimit = CacheMaxEntries,
        });
    }

    /// <inheritdoc/>
    public async Task<SearchDslResponse> ExecuteAsync(QueryDslModel model, DataDomain domain, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(model);
        cancellationToken.ThrowIfCancellationRequested();
        if (model.Range == null || model.Range.From >= model.Range.To)
        {
            return await _inner.ExecuteAsync(model, domain, cancellationToken);
        }

        var generation = _readS3Generation();
        var queryKey = JsonSerializer.Serialize(new { domain, model }, JsonOpts);
        var key = (generation, queryKey);
        if (_cache.TryGetValue(key, out SearchDslResponse? cached) && cached != null && generation == _readS3Generation())
        {
            return cached;
        }

        var response = await _inner.ExecuteAsync(model, domain, cancellationToken);
        if (TotalRows(response) <= CacheMaxRows && generation == _readS3Generation())
        {
            _cache.Set(key, response, new MemoryCacheEntryOptions
            {
                Size = 1,
                AbsoluteExpirationRelativeToNow = CacheTtl,
            });
        }

        return response;
    }

    private static long TotalRows(SearchDslResponse response) => response.Rows.Count + (response.RowsArrays?.Count ?? 0);

    private static readonly JsonSerializerOptions JsonOpts = new(JsonSerializerDefaults.General);
}
