using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.Globalization;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using SData.Database;
using SData.Database.Entities;

namespace SData.Store.Core;

/// <summary>
/// 冷存档台账内存镜像（统一查询管线的表解析真相源）：
/// 首次全量加载 ColdArchives，归档与保留按 SQLite 已提交结果更新，TTL 兜底重载（防外部改库）；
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
        internal long LedgerId { get; init; }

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
    private readonly Dictionary<(string Domain, string Batch), string[]> _stagedArchives = new();
    private volatile Snapshot? _snapshot;

    internal sealed record DomainLedger(ShardEntry[] Entries, ImmutableDictionary<string, ImmutableList<string>> ArchiveKeys);
    internal sealed record RetainedObject(long Id, string Domain, string ObjectKey);
    internal sealed record Snapshot(IReadOnlyDictionary<string, DomainLedger> Domains, DateTimeOffset LoadedAt);
    internal sealed record PreparedReconciliation(Snapshot? Original, Snapshot? Updated, string[] KeysToRestore);

    private static readonly DomainLedger EmptyDomain = new([], ImmutableDictionary.Create<string, ImmutableList<string>>(StringComparer.Ordinal));

    internal Snapshot? CurrentSnapshot => _snapshot;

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
    /// <returns>本轮新隐藏的对象键.</returns>
    internal HashSet<string> Suppress(IEnumerable<string> objectKeys)
    {
        var added = new HashSet<string>(StringComparer.Ordinal);
        foreach (var objectKey in objectKeys)
        {
            if (_suppressedObjectKeys.TryAdd(objectKey, 0))
            {
                added.Add(objectKey);
            }
        }

        return added;
    }

    /// <summary>对象删除失败时恢复查询可见性；成功对象等待台账刷新后由缺失项自动解除隐藏.</summary>
    /// <param name="objectKey">需要恢复的对象键.</param>
    internal void Restore(string objectKey) => _suppressedObjectKeys.TryRemove(objectKey, out _);

    internal string[] GetSuppressedKeys() => _suppressedObjectKeys.Keys.ToArray();

    /// <summary>
    /// 强制重载快照，并收敛不存在的隐藏对象.
    /// </summary>
    /// <param name="cancellationToken">取消.</param>
    /// <returns>Task.</returns>
    public async Task RefreshAsync(CancellationToken cancellationToken = default)
    {
        await ReloadAsync(cancellationToken, force: true);
    }

    // 首次读取可能较慢，在获取归档源切换锁之前完成。
    internal Task EnsureLoadedAsync(CancellationToken cancellationToken)
        => _snapshot is null ? ReloadAsync(cancellationToken) : Task.CompletedTask;

    // SQLite 提交前登记。并发重载继续使用冻结表，直到源锁内发布该批次。
    internal async Task StageArchiveAsync(string domainName, string batchId, IReadOnlyList<ColdArchiveEntity> rows, CancellationToken cancellationToken)
    {
        var keys = rows.Select(row => row.ObjectKey).ToArray();
        await _loadLock.WaitAsync(cancellationToken);
        try
        {
            _stagedArchives[(domainName, batchId)] = keys;
        }
        finally
        {
            _loadLock.Release();
        }
    }

    // 调用方持有源切换锁，并且 SQLite 已提交。合入批次不延长全量重载的 TTL。
    internal async Task PublishArchiveAsync(string domainName, string batchId, IReadOnlyList<ColdArchiveEntity> rows, CancellationToken cancellationToken)
    {
        await _loadLock.WaitAsync(cancellationToken);
        try
        {
            var snapshot = _snapshot ?? throw new InvalidOperationException("Cold ledger must be loaded before publishing an archive.");
            var current = snapshot.Domains.GetValueOrDefault(domainName);
            var existing = current?.Entries ?? [];
            var additions = new List<ShardEntry>(rows.Count);
            var addedKeys = new Dictionary<string, List<string>>(StringComparer.Ordinal);
            foreach (var row in rows)
            {
                var entry = CreateEntry(row.Id, row.Day, row.ObjectKey, row.RowCount, row.S3EndpointKey, out var parts);
                if (entry is null || ContainsEntry(existing, entry))
                {
                    continue;
                }

                additions.Add(entry);
                IndexArchiveKeys(addedKeys, parts, row.ObjectKey);
            }

            if (additions.Count == 0)
            {
                _stagedArchives.Remove((domainName, batchId));
                return;
            }

            additions.Sort(static (left, right) => left.Day.CompareTo(right.Day));
            var entries = new ShardEntry[existing.Length + additions.Count];
            var copied = 0;
            for (var i = 0; i < additions.Count; i++)
            {
                var entry = additions[i];
                var index = LowerBound(existing, entry.Day, copied);
                existing.AsSpan(copied, index - copied).CopyTo(entries.AsSpan(copied + i));
                entries[index + i] = entry;
                copied = index;
            }

            existing.AsSpan(copied).CopyTo(entries.AsSpan(copied + additions.Count));
            var keys = current?.ArchiveKeys ?? ImmutableDictionary.Create<string, ImmutableList<string>>(StringComparer.Ordinal);
            foreach (var (id, objects) in addedKeys)
            {
                keys = keys.SetItem(id, (keys.GetValueOrDefault(id) ?? ImmutableList<string>.Empty).AddRange(objects));
            }

            var domains = new Dictionary<string, DomainLedger>(snapshot.Domains, StringComparer.Ordinal)
            {
                [domainName] = new DomainLedger(entries, keys),
            };
            _snapshot = new Snapshot(domains, snapshot.LoadedAt);
            _stagedArchives.Remove((domainName, batchId));
        }
        finally
        {
            _loadLock.Release();
        }
    }

    // 快照发布后只读，扫描和复制可在源切换锁外完成。
    internal static PreparedReconciliation PrepareReconciliation(Snapshot? snapshot, string[] checkedKeys, IReadOnlyList<RetainedObject> retained)
    {
        var keysToRestore = checkedKeys.Except(retained.Select(row => row.ObjectKey), StringComparer.Ordinal).ToArray();
        if (snapshot is null)
        {
            return new PreparedReconciliation(null, null, keysToRestore);
        }

        var keys = checkedKeys.ToHashSet(StringComparer.Ordinal);
        var retainedIds = retained.Select(row => row.Id).ToHashSet();
        var retainedDomains = retained.Select(row => row.Domain).ToHashSet(StringComparer.Ordinal);
        var domains = new Dictionary<string, DomainLedger>(snapshot.Domains, StringComparer.Ordinal);
        foreach (var (name, domain) in snapshot.Domains)
        {
            var first = Array.FindIndex(domain.Entries, IsRemoved);
            var remaining = first < 0 ? domain : RemoveExpiredEntries(domain, first, IsRemoved);
            if (remaining.Entries.Length == 0 && !retainedDomains.Contains(name))
            {
                domains.Remove(name);
            }
            else
            {
                domains[name] = remaining;
            }
        }

        // 外部写入的引用可能尚未加载。其数据域仍有台账，不能回退到通配。
        foreach (var name in retainedDomains)
        {
            domains.TryAdd(name, EmptyDomain);
        }

        return new PreparedReconciliation(snapshot, new Snapshot(domains, snapshot.LoadedAt), keysToRestore);

        bool IsRemoved(ShardEntry entry) => keys.Contains(entry.ObjectKey) && !retainedIds.Contains(entry.LedgerId);
    }

    // 调用方持有源切换锁。加载锁防止校验和赋值之间出现并发重载。
    internal async Task<bool> TryPublishReconciliationAsync(PreparedReconciliation prepared, CancellationToken cancellationToken)
    {
        await _loadLock.WaitAsync(cancellationToken);
        try
        {
            if (!ReferenceEquals(_snapshot, prepared.Original))
            {
                return false;
            }

            _snapshot = prepared.Updated;
            foreach (var key in prepared.KeysToRestore)
            {
                Restore(key);
            }

            return true;
        }
        finally
        {
            _loadLock.Release();
        }
    }

    private static DomainLedger RemoveExpiredEntries(DomainLedger domain, int first, Predicate<ShardEntry> isRemoved)
    {
        var old = domain.Entries;
        var remaining = new List<ShardEntry>(old.Length - 1);
        for (var i = 0; i < first; i++)
        {
            remaining.Add(old[i]);
        }

        var removed = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        for (var i = first; i < old.Length; i++)
        {
            var entry = old[i];
            if (isRemoved(entry))
            {
                IndexArchiveKeys(removed, entry.ObjectKey.Replace('\\', '/').Split('/'), entry.ObjectKey);
            }
            else
            {
                remaining.Add(entry);
            }
        }

        var keys = domain.ArchiveKeys;
        foreach (var (id, paths) in removed)
        {
            var kept = keys[id].RemoveRange(paths);
            keys = kept.IsEmpty ? keys.Remove(id) : keys.SetItem(id, kept);
        }

        return new DomainLedger(remaining.ToArray(), keys);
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
                .Select(x => new { x.Id, x.Domain, x.Day, x.ObjectKey, x.RowCount, x.S3EndpointKey, x.DeletePending })
                .ToListAsync(cancellationToken);

            var stagedKeys = _stagedArchives.Count == 0
                ? null : _stagedArchives.SelectMany(batch => batch.Value.Select(key => (batch.Key.Domain, Key: key))).ToHashSet();
            var domains = new Dictionary<string, (List<ShardEntry> Entries, Dictionary<string, List<string>> Archives)>(StringComparer.Ordinal);
            foreach (var row in rows)
            {
                if (row.DeletePending)
                {
                    _suppressedObjectKeys.TryAdd(row.ObjectKey, 0);
                }

                if (stagedKeys?.Contains((row.Domain, row.ObjectKey)) == true)
                {
                    continue;
                }

                var entry = CreateEntry(row.Id, row.Day, row.ObjectKey, row.RowCount, row.S3EndpointKey, out var parts);
                if (entry is null)
                {
                    continue;
                }

                if (!domains.TryGetValue(row.Domain, out var domain))
                {
                    domain = ([], new Dictionary<string, List<string>>(StringComparer.Ordinal));
                    domains[row.Domain] = domain;
                }

                domain.Entries.Add(entry);
                IndexArchiveKeys(domain.Archives, parts, row.ObjectKey);
            }

            var published = new Dictionary<string, DomainLedger>(domains.Count, StringComparer.Ordinal);
            foreach (var (name, domain) in domains)
            {
                domain.Entries.Sort(static (a, b) => a.Day.CompareTo(b.Day));
                var keys = domain.Archives.ToImmutableDictionary(static pair => pair.Key, static pair => pair.Value.ToImmutableList(), StringComparer.Ordinal);
                published.Add(name, new DomainLedger(domain.Entries.ToArray(), keys));
            }

            _snapshot = new Snapshot(published, DateTimeOffset.UtcNow);
            if (force && !_suppressedObjectKeys.IsEmpty)
            {
                var retainedKeys = published.Values
                    .SelectMany(domain => domain.Entries)
                    .Select(entry => entry.ObjectKey)
                    .ToHashSet(StringComparer.Ordinal);
                if (stagedKeys is not null)
                {
                    retainedKeys.UnionWith(stagedKeys.Select(entry => entry.Key));
                }

                foreach (var objectKey in _suppressedObjectKeys.Keys)
                {
                    if (!retainedKeys.Contains(objectKey))
                    {
                        _suppressedObjectKeys.TryRemove(objectKey, out _);
                    }
                }
            }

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

    private static bool ContainsEntry(ShardEntry[] existing, ShardEntry entry)
    {
        for (var i = LowerBound(existing, entry.Day, 0); i < existing.Length && existing[i].Day == entry.Day; i++)
        {
            if (existing[i].LedgerId == entry.LedgerId)
            {
                return true;
            }
        }

        return false;
    }

    private static ShardEntry? CreateEntry(long id, string dayString, string objectKey, long rowCount, string? s3EndpointKey, out string[] parts)
    {
        parts = [];
        if (string.IsNullOrWhiteSpace(objectKey))
        {
            return null;
        }

        parts = objectKey.Replace('\\', '/').Split('/');
        var shard = ShardFromKey(objectKey);
        if (shard is null || !DateTimeOffset.TryParseExact(dayString, TimeTables.DayFormat, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AssumeUniversal, out var day))
        {
            return null;
        }

        var (shardName, fileStem) = shard.Value;
        return new ShardEntry(day, shardName, objectKey, rowCount, s3EndpointKey) { LedgerId = id, HourStart = ParseHour(fileStem, day) };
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
