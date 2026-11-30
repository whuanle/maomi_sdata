using System.Collections.Concurrent;
using System.Globalization;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using SData.Database;

namespace SData.Store.Core;

/// <summary>
/// 冷存档台账内存镜像（统一查询管线的表解析真相源）：
/// 启动全量加载 ColdArchives，Archive/Retention 写台账后 Refresh，TTL 兜底重载（防外部改库）；
/// 查询路径只读内存，消除每次搜索的 SQLite 往返（表解析固定开销 &lt; 1ms）.
/// 条目按域分组、按 UTC 天升序，查询以二分定位候选区间；冻结批次的可见性使用同一域快照.
/// </summary>
public sealed class ColdLedgerCache
{
    /// <summary>快照过期时间（超龄后下一次读取触发重载）.</summary>
    public static readonly TimeSpan Ttl = TimeSpan.FromMinutes(5);

    /// <summary>单域台账条目（day = 过期桶；shardName = 分片名；rowCount = 归档行数，0 = 空表无对象）.</summary>
    public sealed record ShardEntry(DateTimeOffset Day, string ShardName, string ObjectKey, long RowCount, string? S3EndpointKey = null)
    {
        internal DateTimeOffset? HourStart { get; init; }

        internal bool Overlaps(DateTimeOffset from, DateTimeOffset to)
        {
            var start = HourStart ?? Day;
            var duration = HourStart.HasValue ? TimeSpan.FromHours(1) : TimeSpan.FromDays(1);
            return start < to && from - start < duration;
        }
    }

    private readonly IServiceScopeFactory _scopeFactory;
    private readonly ILogger<ColdLedgerCache> _logger;
    private readonly SemaphoreSlim _loadLock = new(1, 1);
    private readonly ConcurrentDictionary<string, byte> _suppressedObjectKeys = new(StringComparer.Ordinal);
    private volatile Snapshot? _snapshot;

    internal sealed record DomainLedger(ShardEntry[] Entries, Dictionary<string, List<string>> ArchiveKeys);

    private sealed record Snapshot(Dictionary<string, DomainLedger> Domains, DateTimeOffset LoadedAt);

    /// <summary>
    /// Initializes a new instance of the <see cref="ColdLedgerCache"/> class.
    /// </summary>
    /// <param name="scopeFactory">scope 工厂（SQLite 台账）.</param>
    /// <param name="logger">日志.</param>
    public ColdLedgerCache(IServiceScopeFactory scopeFactory, ILogger<ColdLedgerCache> logger)
    {
        _scopeFactory = scopeFactory;
        _logger = logger;
    }

    /// <summary>
    /// 读取某域台账条目（快照过期时自动重载；天升序）.
    /// </summary>
    /// <param name="domainName">域名（logs/traces/metrics/iot）.</param>
    /// <param name="cancellationToken">取消.</param>
    /// <returns>条目列表（可能为空）.</returns>
    public async Task<IReadOnlyList<ShardEntry>> GetAsync(string domainName, CancellationToken cancellationToken = default)
    {
        var ledger = await GetSnapshotAsync(domainName, cancellationToken);
        return ledger is null ? Array.Empty<ShardEntry>() : FilterSuppressed(new ArraySegment<ShardEntry>(ledger.Entries));
    }

    /// <summary>域台账存在性包含暂时隐藏和查询区间外的条目.</summary>
    internal async ValueTask<DomainLedger?> GetSnapshotAsync(string domainName, CancellationToken cancellationToken)
    {
        var snapshot = _snapshot;
        if (IsStale(snapshot))
        {
            await ReloadAsync(cancellationToken);
            snapshot = _snapshot;
        }

        return snapshot?.Domains.GetValueOrDefault(domainName);
    }

    internal ArraySegment<ShardEntry> ReadWindow(DomainLedger ledger, DateTimeOffset from, DateTimeOffset to)
    {
        var first = LowerBound(ledger.Entries, new DateTimeOffset(from.UtcDateTime.Date), 0);
        var end = LowerBound(ledger.Entries, to, first);
        return FilterSuppressed(new ArraySegment<ShardEntry>(ledger.Entries, first, end - first));
    }

    internal bool HasVisibleArchive(DomainLedger ledger, string archiveId)
    {
        if (ledger.ArchiveKeys.TryGetValue(archiveId, out var keys))
        {
            return _suppressedObjectKeys.IsEmpty || keys.Exists(key => !_suppressedObjectKeys.ContainsKey(key));
        }

        if (Guid.TryParseExact(archiveId, "N", out _))
        {
            return false;
        }

        // 兼容早期或手工恢复的非标准冻结表名。
        var marker = "/" + archiveId + "/";
        return Array.Exists(ledger.Entries, entry =>
            !_suppressedObjectKeys.ContainsKey(entry.ObjectKey) &&
            entry.ObjectKey.Replace('\\', '/').Contains(marker, StringComparison.Ordinal));
    }

    /// <summary>保留删除开始前隐藏对象，防止锁外删除时新查询解析到即将过期的对象.</summary>
    /// <param name="objectKeys">需要隐藏的对象键.</param>
    internal void Suppress(IEnumerable<string> objectKeys)
    {
        foreach (var objectKey in objectKeys)
        {
            _suppressedObjectKeys.TryAdd(objectKey, 0);
        }
    }

    /// <summary>对象删除失败时恢复查询可见性；成功对象等待台账刷新后由缺失项自动解除隐藏.</summary>
    /// <param name="objectKey">需要恢复的对象键.</param>
    internal void Restore(string objectKey) => _suppressedObjectKeys.TryRemove(objectKey, out _);

    /// <summary>
    /// 强制重载快照（Archive/Retention 写台账后调用）.
    /// </summary>
    /// <param name="cancellationToken">取消.</param>
    /// <returns>Task.</returns>
    public async Task RefreshAsync(CancellationToken cancellationToken = default)
    {
        await ReloadAsync(cancellationToken, force: true);
    }

    private static bool IsStale(Snapshot? snapshot) => snapshot is null || DateTimeOffset.UtcNow - snapshot.LoadedAt >= Ttl;

    private async Task ReloadAsync(CancellationToken cancellationToken, bool force = false)
    {
        await _loadLock.WaitAsync(cancellationToken);
        try
        {
            // 双检：等锁期间可能已被并发线程刷新
            if (!force && !IsStale(_snapshot))
            {
                return;
            }

            await using var scope = _scopeFactory.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<DatabaseContext>();
            var rows = await db.ColdArchives
                .Select(x => new { x.Domain, x.Day, x.ObjectKey, x.RowCount, x.S3EndpointKey })
                .ToListAsync(cancellationToken);

            var domains = new Dictionary<string, (List<ShardEntry> Entries, Dictionary<string, List<string>> Archives)>(StringComparer.Ordinal);
            foreach (var row in rows)
            {
                if (string.IsNullOrWhiteSpace(row.ObjectKey))
                {
                    continue;
                }

                var parts = row.ObjectKey.Replace('\\', '/').Split('/');
                var shard = ShardFromKey(row.ObjectKey);
                if (shard is null)
                {
                    continue;
                }

                var (shardName, fileStem) = shard.Value;

                if (!DateTimeOffset.TryParseExact(row.Day, TimeTables.DayFormat, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var day))
                {
                    continue;
                }

                if (!domains.TryGetValue(row.Domain, out var domain))
                {
                    domain = ([], new Dictionary<string, List<string>>(StringComparer.Ordinal));
                    domains[row.Domain] = domain;
                }

                domain.Entries.Add(new ShardEntry(day, shardName, row.ObjectKey, row.RowCount, row.S3EndpointKey)
                {
                    HourStart = ParseHour(fileStem, day),
                });
                IndexArchiveKeys(domain.Archives, parts, row.ObjectKey);
            }

            var published = new Dictionary<string, DomainLedger>(domains.Count, StringComparer.Ordinal);
            foreach (var (name, domain) in domains)
            {
                domain.Entries.Sort(static (a, b) => a.Day.CompareTo(b.Day));
                published.Add(name, new DomainLedger(domain.Entries.ToArray(), domain.Archives));
            }

            if (!_suppressedObjectKeys.IsEmpty)
            {
                var retainedKeys = published.Values
                    .SelectMany(domain => domain.Entries)
                    .Select(entry => entry.ObjectKey)
                    .ToHashSet(StringComparer.Ordinal);
                foreach (var objectKey in _suppressedObjectKeys.Keys)
                {
                    if (!retainedKeys.Contains(objectKey))
                    {
                        _suppressedObjectKeys.TryRemove(objectKey, out _);
                    }
                }
            }

            _snapshot = new Snapshot(published, DateTimeOffset.UtcNow);
            _logger.LogDebug("Cold ledger cache reloaded ({Domains} domains, {Rows} rows)", published.Count, rows.Count);
        }
        finally
        {
            _loadLock.Release();
        }
    }

    private ArraySegment<ShardEntry> FilterSuppressed(ArraySegment<ShardEntry> entries)
    {
        if (entries.Count == 0 || _suppressedObjectKeys.IsEmpty)
        {
            return entries;
        }

        return new ArraySegment<ShardEntry>(entries.Where(entry => !_suppressedObjectKeys.ContainsKey(entry.ObjectKey)).ToArray());
    }

    private static int LowerBound(ShardEntry[] entries, DateTimeOffset bound, int first)
    {
        var end = entries.Length;
        while (first < end)
        {
            var middle = first + ((end - first) / 2);
            if (entries[middle].Day < bound)
            {
                first = middle + 1;
            }
            else
            {
                end = middle;
            }
        }

        return first;
    }

    private static void IndexArchiveKeys(Dictionary<string, List<string>> archives, string[] parts, string objectKey)
    {
        for (var index = 1; index < parts.Length - 1; index++)
        {
            var part = parts[index];
            if (!Guid.TryParseExact(part, "N", out _))
            {
                continue;
            }

            if (!archives.TryGetValue(part, out var keys))
            {
                keys = [];
                archives.Add(part, keys);
            }

            keys.Add(objectKey);
        }
    }

    private static (string ShardName, string FileStem)? ShardFromKey(string objectKey)
    {
        var parts = objectKey.Replace('\\', '/').Split('/');
        var fileName = parts[^1];
        if (!fileName.EndsWith(".parquet", StringComparison.Ordinal))
        {
            return null;
        }

        var stem = fileName[..^".parquet".Length];
        var shardName = parts.Length > 1 && Guid.TryParseExact(parts[^2], "N", out _)
            ? parts[^2] + "_" + stem
            : stem;
        return (shardName, stem);
    }

    private static DateTimeOffset? ParseHour(string fileStem, DateTimeOffset day)
    {
        // 只信任与台账 UTC 日期一致的标准小时对象名；旧对象和自定义名称保留整日候选。
        return fileStem.Length == 10 &&
            DateTimeOffset.TryParseExact(fileStem, "yyyyMMddHH", CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var hour) &&
            hour.Date == day.Date ? hour : null;
    }
}
