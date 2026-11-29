using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using SData.Database;
using SData.Database.Entities;
using SData.Infra;
using SData.Infra.Configuration;
using SData.Settings;
using SData.Store.QueryDsl;

namespace SData.Store;

/// <summary>
/// 保留策略后台服务（T512 三段保留）：热（原始表）→ 冷（归档后保留至 hot+cold）→ 过期 DROP.
/// 冷层开启（ColdDays&gt;0）时只 DROP「已落冷存档台账且超过 hot+cold」的天表——先归档后删除，绝不丢数据；
/// 冷层关闭时保持旧行为（超 hot 天数直接 DROP）.
/// </summary>
public class RetentionService : BackgroundService
{
    private const int DeleteBatchSize = 32;
    private const int S3DeleteConcurrency = 4;
    private const int LedgerWriteChunkSize = 512;

    private readonly DuckDbConnectionManager _connectionManager;
    private readonly SystemOptions _systemOptions;
    private readonly ISystemSettingsProvider _settingsProvider;
    private readonly IObjectStore _objectStore;
    private readonly ColdCacheService _coldCache;
    private readonly ColdLedgerCache _ledgerCache;
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly ILogger<RetentionService> _logger;

    /// <summary>
    /// Initializes a new instance of the <see cref="RetentionService"/> class.
    /// </summary>
    /// <param name="connectionManager">连接管理器.</param>
    /// <param name="systemOptions">系统配置（旧形态保留回退）.</param>
    /// <param name="settingsProvider">运行时系统设置（DB 覆盖 &gt; 文件回退）.</param>
    /// <param name="objectStore">对象存储（S3/本地冷存删除通道）.</param>
    /// <param name="coldCache">冷数据本地缓存（对象过期后失效对应缓存文件）.</param>
    /// <param name="ledgerCache">台账内存镜像（删除台账后刷新）.</param>
    /// <param name="scopeFactory">scope 工厂（SQLite 冷存档台账）.</param>
    /// <param name="logger">日志.</param>
    public RetentionService(DuckDbConnectionManager connectionManager, SystemOptions systemOptions, ISystemSettingsProvider settingsProvider, IObjectStore objectStore, ColdCacheService coldCache, ColdLedgerCache ledgerCache, IServiceScopeFactory scopeFactory, ILogger<RetentionService> logger)
    {
        _connectionManager = connectionManager;
        _systemOptions = systemOptions;
        _settingsProvider = settingsProvider;
        _objectStore = objectStore;
        _coldCache = coldCache;
        _ledgerCache = ledgerCache;
        _scopeFactory = scopeFactory;
        _logger = logger;
    }

    /// <inheritdoc/>
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            // 启动后先等 1 分钟，让建库流程完成
            await Task.Delay(TimeSpan.FromMinutes(1), stoppingToken);
        }
        catch (OperationCanceledException)
        {
            return;
        }

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await ApplyRetentionAsync(stoppingToken);
            }
            catch (OperationCanceledException)
            {
                break;
            }

            catch (Exception exception)
            {
                _logger.LogError(exception, "Retention cleanup failed");
            }

            try
            {
                await Task.Delay(TimeSpan.FromHours(1), stoppingToken);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }

    /// <summary>
    /// 单轮清理（内部方法，测试直调）.
    /// </summary>
    /// <param name="cancellationToken">取消.</param>
    /// <returns>Task.</returns>
    internal async Task RunOnceAsync(CancellationToken cancellationToken)
    {
        await ApplyRetentionAsync(cancellationToken);
    }

    private async Task ApplyRetentionAsync(CancellationToken cancellationToken)
    {
        var started = Stopwatch.GetTimestamp();
        try
        {
            using var maintenanceLease = await _connectionManager.LockMaintenanceAsync(cancellationToken);
            await DropAndExpireAsync(cancellationToken);

            // 汇总表清理与 CHECKPOINT 不改变数据源目录，移出交接锁，避免等待并阻塞在途查询
            var (metricHotDays, metricColdDays) = ArchiveService.ResolveRetention(DataDomain.Metrics, _settingsProvider.GetRetention(), _systemOptions.DuckDb);
            var rollupDays = metricHotDays <= 0 ? 0 : metricHotDays + Math.Max(0, metricColdDays);
            await PruneRollupsAsync(_connectionManager, DateTimeOffset.UtcNow, rollupDays, cancellationToken);

            // CHECKPOINT 收缩 WAL
            await _connectionManager.ExecuteMaintenanceAsync("CHECKPOINT", cancellationToken: cancellationToken);
        }
        finally
        {
            _connectionManager.RecordRetentionDuration(started);
        }
    }

    private async Task DropAndExpireAsync(CancellationToken cancellationToken)
    {
        var expired = await LoadExpiredColdObjectsAsync(cancellationToken);
        var shared = new HashSet<string>(StringComparer.Ordinal);
        if (expired.Count != 0)
        {
            var candidates = expired.Select(row => row.Id).ToHashSet();
            var keys = expired.Select(row => row.ObjectKey).Distinct(StringComparer.Ordinal).ToArray();
            var references = await ReadReferencesAsync(keys, cancellationToken);
            shared.UnionWith(references.Where(row => !candidates.Contains(row.Id)).Select(row => row.ObjectKey));
        }

        var metadataOnly = new HashSet<string>(StringComparer.Ordinal);
        HashSet<string> newlyHidden;
        using (await _connectionManager.ChangeSourcesAsync(cancellationToken))
        {
            var (mqDays, _) = ArchiveService.ResolveRetention(DataDomain.Logs, _settingsProvider.GetRetention(), _systemOptions.DuckDb);
            if (mqDays > 0)
            {
                var cutoff = new DateTimeOffset(DateTimeOffset.UtcNow.UtcDateTime.Date, TimeSpan.Zero).AddDays(-mqDays);
                foreach (var table in _connectionManager.GetManagedTables(TimeTables.MqConsumptionPrefix))
                {
                    if (TimeTables.ParseDay(table) is { } day && day < cutoff)
                        await DropTableAsync(table, cancellationToken);
                }
            }

            await DropExpiredAsync(DataDomain.Logs, TimeTables.LogsPrefix, cancellationToken);
            await DropExpiredAsync(DataDomain.Traces, TimeTables.TracesPrefix, cancellationToken);
            await DropExpiredAsync(DataDomain.Metrics, TimeTables.MetricsPrefix, cancellationToken);
            await DropExpiredAsync(DataDomain.Iot, TimeTables.IotPrefix, cancellationToken);
            await DropExpiredAsync(DataDomain.RumSession, TimeTables.RumSessionPrefix, cancellationToken);
            await DropExpiredAsync(DataDomain.RumEvent, TimeTables.RumEventPrefix, cancellationToken);
            await DropExpiredAsync(DataDomain.RumReplay, TimeTables.RumReplayPrefix, cancellationToken);
            newlyHidden = _ledgerCache.Suppress(expired.Where(row => row.DeletePending || !shared.Contains(row.ObjectKey)).Select(row => row.ObjectKey));
            newlyHidden.ExceptWith(expired.Where(row => row.DeletePending).Select(row => row.ObjectKey));
        }

        if (expired.Count != 0)
        {
            await ExpireColdObjectsAsync(expired, shared, newlyHidden, metadataOnly, cancellationToken);
        }

        await ReconcileHiddenObjectsAsync(metadataOnly, cancellationToken);
    }

    private async Task ReconcileHiddenObjectsAsync(HashSet<string> metadataOnly, CancellationToken cancellationToken)
    {
        metadataOnly.UnionWith(_ledgerCache.GetSuppressedKeys());
        var checkedKeys = metadataOnly.ToArray();
        if (checkedKeys.Length == 0)
        {
            return;
        }

        var retained = await ReadReferencesAsync(checkedKeys, cancellationToken);
        // 对象存储和 SQLite 查询都已完成。仅在发布快照并解除隐藏时等待读者退出。
        using var handoff = await _connectionManager.ChangeSourcesAsync(cancellationToken);
        await _ledgerCache.ReconcileExpiredObjectsAsync(checkedKeys, retained, cancellationToken);
    }

    private async Task<List<ColdLedgerCache.RetainedObject>> ReadReferencesAsync(string[] keys, CancellationToken cancellationToken)
    {
        var retained = new List<ColdLedgerCache.RetainedObject>();
        await using var scope = _scopeFactory.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<DatabaseContext>();
        await db.Database.OpenConnectionAsync(cancellationToken);
        foreach (var chunk in keys.Chunk(512))
        {
            var rows = await db.ColdArchives.Where(row => chunk.Contains(row.ObjectKey))
                .Select(row => new ColdLedgerCache.RetainedObject(row.Id, row.Domain, row.ObjectKey))
                .ToListAsync(cancellationToken);
            retained.AddRange(rows);
        }

        return retained;
    }

    /// <summary>汇总表与指标总保留期一致；非正值表示永久保留.</summary>
    internal static async Task PruneRollupsAsync(DuckDbConnectionManager manager, DateTimeOffset now, int days, CancellationToken token)
    {
        if (days <= 0) return;
        var cutoff = new DateTimeOffset(now.UtcDateTime.Date, TimeSpan.Zero).AddDays(-days);
        foreach (var table in new[] { TimeTables.Rollup5mTable, TimeTables.Rollup1hTable })
        {
            var deleted = await manager.ExecuteWriteAsync($"DELETE FROM {table} WHERE bucket_ts < $cutoff",
                [new DuckDB.NET.Data.DuckDBParameter("cutoff", LogStore.ToDb(cutoff))], token);
            if (deleted > 0)
            {
                manager.RecordRetentionRollupRowsDeleted(deleted);
            }
        }
    }

    private async Task<List<ArchivedObject>> LoadExpiredColdObjectsAsync(CancellationToken cancellationToken)
    {
        var today = new DateTimeOffset(DateTimeOffset.UtcNow.UtcDateTime.Date, TimeSpan.Zero);
        var retention = _settingsProvider.GetRetention();
        await using var scope = _scopeFactory.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<DatabaseContext>();
        IQueryable<ColdArchiveEntity> candidates = db.ColdArchives.FromSqlRaw("""
            SELECT * FROM "ColdArchives" WHERE "delete_pending" = 1
            """);
        foreach (var (domain, _) in ArchiveService.Domains)
        {
            var (hotDays, coldDays) = ArchiveService.ResolveRetention(domain, retention, _systemOptions.DuckDb);
            if (coldDays <= 0)
            {
                continue;
            }

            var name = ArchiveService.DomainName(domain);
            var cutoff = today.AddDays(-(hotDays + coldDays)).ToString(TimeTables.DayFormat, CultureInfo.InvariantCulture);
            // UTC yyyyMMdd 可按字符串范围定位。保留下面的精确日期校验，避免误删历史错误格式。
            var range = db.ColdArchives.FromSql($"""
                SELECT * FROM "ColdArchives" WHERE "Domain" = {name} AND "Day" < {cutoff} AND "delete_pending" = 0
                """);
            candidates = candidates.Concat(range);
        }

        var rows = await candidates.Select(x => new ArchivedObject(x.Id, x.Domain, x.Day, x.ObjectKey, x.S3EndpointKey, x.DeletePending))
            .ToListAsync(cancellationToken);
        if (rows.Count == 0)
        {
            return rows;
        }

        var expired = new List<ArchivedObject>(rows.Count);
        var endpointKey = S3SecretBuilder.GetEndpointKey(_settingsProvider.GetS3().GetConfiguredEndpoint());
        var deferred = 0;
        foreach (var item in rows)
        {
            if (!DateTimeOffset.TryParseExact(item.Day, TimeTables.DayFormat, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out _))
            {
                continue;
            }

            if (item.ObjectKey.StartsWith("s3://", StringComparison.Ordinal) &&
                (endpointKey is null || endpointKey != item.S3EndpointKey))
            {
                deferred++;
                continue;
            }

            expired.Add(item);
        }

        if (deferred != 0)
        {
            _logger.LogWarning("保留 {Count} 个到期 S3 归档，台账来源缺失或与当前端点不符", deferred);
        }

        return expired;
    }

    private async Task ExpireColdObjectsAsync(IReadOnlyList<ArchivedObject> archived, HashSet<string> shared, HashSet<string> newlyHidden,
        HashSet<string> metadataOnly, CancellationToken cancellationToken)
    {
        try
        {
            foreach (var batch in archived.GroupBy(row => row.ObjectKey, StringComparer.Ordinal).Chunk(DeleteBatchSize))
            {
                cancellationToken.ThrowIfCancellationRequested();
                var physical = batch.Where(group => !shared.Contains(group.Key)).ToArray();
                var registered = physical.Length == 0 || await TryRegisterDeletesAsync(
                    physical.SelectMany(group => group).Select(row => row.Id).ToArray(), cancellationToken);
                if (registered)
                {
                    newlyHidden.ExceptWith(physical.Select(group => group.Key));
                }

                var completed = new ConcurrentQueue<long[]>();
                var remote = new List<(IGrouping<string, ArchivedObject> Group, long[] Ids)>();
                try
                {
                    foreach (var group in batch)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        var key = group.Key;
                        var ids = group.Select(row => row.Id).ToArray();
                        if (shared.Contains(key))
                        {
                            if (group.Any(row => row.DeletePending))
                            {
                                _logger.LogWarning("冷存对象 {ObjectKey} 已处于删除流程且另有台账引用，暂缓清理", key);
                                continue;
                            }

                            completed.Enqueue(ids);
                            metadataOnly.Add(key);
                            continue;
                        }

                        if (!registered)
                        {
                            // 批量登记失败时按对象隔离错误。未成功登记的对象不发起删除。
                            if (physical.Length == 1 || !await TryRegisterDeletesAsync(ids, cancellationToken))
                            {
                                continue;
                            }

                            newlyHidden.Remove(key);
                        }

                        if (key.StartsWith("s3://", StringComparison.Ordinal))
                        {
                            remote.Add((group, ids));
                        }
                        else if (await TryDeleteColdObjectAsync(group, ids, cancellationToken))
                        {
                            completed.Enqueue(ids);
                        }
                    }

                    if (remote.Count != 0)
                    {
                        // 只并发已登记的 S3 对象。每组仍先删索引，再删归档。
                        var parallelOptions = new ParallelOptions
                        {
                            MaxDegreeOfParallelism = S3DeleteConcurrency,
                            CancellationToken = cancellationToken,
                        };
                        await Parallel.ForEachAsync(remote, parallelOptions, async (item, token) =>
                        {
                            if (await TryDeleteColdObjectAsync(item.Group, item.Ids, token))
                            {
                                completed.Enqueue(item.Ids);
                            }
                        });
                    }
                }
                finally
                {
                    // 取消时也提交已确认的删除，其余已登记对象留给下轮。
                    await CommitDeletedRowsAsync(completed);
                }
            }
        }
        finally
        {
            foreach (var key in newlyHidden)
            {
                _ledgerCache.Restore(key);
            }
        }
    }

    private async Task<bool> TryRegisterDeletesAsync(long[] ids, CancellationToken cancellationToken)
    {
        try
        {
            return await SetDeletePendingAsync(ids, true, cancellationToken);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            _logger.LogWarning(exception, "冷存归档待删除登记失败（{Count} 条台账）", ids.Length);
            return false;
        }
    }

    private async Task<bool> TryDeleteColdObjectAsync(IGrouping<string, ArchivedObject> group, long[] ids, CancellationToken cancellationToken)
    {
        var key = group.Key;
        try
        {
            await DeleteColdObjectAsync(key, group.First().S3EndpointKey, group.Select(row => row.Domain).Distinct(), cancellationToken);
            return true;
        }
        catch (Exception exception)
        {
            var isRemote = key.StartsWith("s3://", StringComparison.Ordinal);
            if (!isRemote)
            {
                await TryRestoreLocalObjectAsync(key, ids);
            }

            if (exception is OperationCanceledException && (!isRemote || cancellationToken.IsCancellationRequested))
            {
                throw;
            }

            _logger.LogWarning(exception, "冷存归档 {ObjectKey} 清理未完成，将按台账状态重试", key);
            return false;
        }
    }

    private async Task CommitDeletedRowsAsync(ConcurrentQueue<long[]> completed)
    {
        if (completed.Count == 0)
        {
            return;
        }

        try
        {
            await DeleteLedgerRowsAsync(completed.SelectMany(ids => ids).ToArray());
        }
        catch (Exception exception)
        {
            _logger.LogWarning(exception, "冷存归档批量台账提交失败（{Count} 个对象），保留待删除状态", completed.Count);
            if (completed.Count == 1)
            {
                return;
            }

            // 整批回滚后再按对象提交，避免单条错误挡住其他已删除对象。
            foreach (var ids in completed)
            {
                try
                {
                    await DeleteLedgerRowsAsync(ids);
                }
                catch (Exception failure)
                {
                    _logger.LogWarning(failure, "冷存归档台账提交失败（{Count} 条），等待后续重试", ids.Length);
                }
            }
        }
    }

    private async Task DeleteColdObjectAsync(string key, string? s3EndpointKey, IEnumerable<string> domains, CancellationToken cancellationToken)
    {
        var normalized = key.Replace('\\', '/');
        var parent = normalized.Split('/')[^2];
        var shard = Path.GetFileNameWithoutExtension(normalized);
        if (Guid.TryParseExact(parent, "N", out _))
        {
            shard = parent + "_" + shard;
        }

        foreach (var domain in domains)
        {
            if (domain == ArchiveService.DomainName(DataDomain.Logs))
            {
                var indexKey = ColdTermIndex.ToIdxKey(key);
                if (!string.Equals(indexKey, key, StringComparison.Ordinal))
                {
                    await _objectStore.DeleteArchivedAsync(indexKey, s3EndpointKey, cancellationToken);
                }
            }

            var mirror = ColdTermIndex.LocalMirrorPath(domain, shard);
            if (File.Exists(mirror))
            {
                File.Delete(mirror);
            }
        }

        _coldCache.Invalidate(key, s3EndpointKey);
        await _objectStore.DeleteArchivedAsync(key, s3EndpointKey, cancellationToken);
    }

    private async Task<bool> SetDeletePendingAsync(long[] ids, bool pending, CancellationToken cancellationToken)
    {
        await using var scope = _scopeFactory.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<DatabaseContext>();
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        foreach (var chunk in ids.Chunk(LedgerWriteChunkSize))
        {
            var updated = await db.ColdArchives.Where(row => chunk.Contains(row.Id))
                .ExecuteUpdateAsync(setters => setters.SetProperty(row => row.DeletePending, pending), cancellationToken);
            if (updated != chunk.Length)
            {
                return false;
            }
        }

        await transaction.CommitAsync(cancellationToken);
        return true;
    }

    private async Task DeleteLedgerRowsAsync(long[] ids)
    {
        await using var scope = _scopeFactory.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<DatabaseContext>();
        await using var transaction = await db.Database.BeginTransactionAsync(CancellationToken.None);
        var deleted = 0;
        foreach (var chunk in ids.Chunk(LedgerWriteChunkSize))
        {
            deleted += await db.ColdArchives.Where(row => chunk.Contains(row.Id)).ExecuteDeleteAsync(CancellationToken.None);
        }

        await transaction.CommitAsync(CancellationToken.None);
        _connectionManager.RecordRetentionArchiveRecordsExpired(deleted);
    }

    private async Task TryRestoreLocalObjectAsync(string key, long[] ids)
    {
        try
        {
            // 本地文件删除是同步操作。再次确认文件存在后才能撤销标记；S3 请求结果可能不确定。
            if (await _objectStore.ExistsAsync(key, CancellationToken.None)
                && await SetDeletePendingAsync(ids, false, CancellationToken.None))
            {
                _ledgerCache.Restore(key);
            }
        }
        catch (Exception exception)
        {
            _logger.LogWarning(exception, "无法核实冷存对象 {ObjectKey} 仍可读，保留待删除状态", key);
        }
    }

    private async Task DropExpiredAsync(DataDomain domain, string prefix, CancellationToken cancellationToken)
    {
        var (hotDays, coldDays) = ArchiveService.ResolveRetention(domain, _settingsProvider.GetRetention(), _systemOptions.DuckDb);
        if (hotDays <= 0)
        {
            return;
        }

        var today = new DateTimeOffset(DateTimeOffset.UtcNow.UtcDateTime.Date, TimeSpan.Zero);
        var cutoff = coldDays > 0 ? today.AddDays(-(hotDays + coldDays)) : today.AddDays(-hotDays);
        foreach (var table in _connectionManager.GetManagedTables(prefix))
        {
            var day = TimeTables.ParseDay(table);
            if (day == null || day.Value >= cutoff)
            {
                continue;
            }

            // 冷层开启时由归档服务清理已发布批次；绝不删除未发布的迟到数据。
            if (coldDays > 0 || TimeTables.IsArchive(table))
            {
                continue;
            }

            await DropTableAsync(table, cancellationToken);
        }
    }

    private async Task DropTableAsync(string table, CancellationToken cancellationToken)
    {
        await _connectionManager.DropTableAsync(table, cancellationToken);
        _connectionManager.RecordRetentionTablesDropped(1);
    }

    private sealed record ArchivedObject(long Id, string Domain, string Day, string ObjectKey, string? S3EndpointKey, bool DeletePending);
}
