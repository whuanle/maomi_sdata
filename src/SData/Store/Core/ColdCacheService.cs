using System.Collections.Concurrent;
using System.Threading.Channels;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using SData.Infra;
using SData.Settings;

namespace SData.Store.Core;

/// <summary>
/// 冷数据本地缓存（OpenObserve disk-cache 模式，单机版）：
/// 查询路径零阻塞——TryGetLocalPath 只查内存 LRU + 一次文件存在性检查；
/// 未命中的 S3 对象由查询侧 fire-and-forget Warm 入队，后台单线程串行下载（临时文件 → 原子落位）；
/// 每 10 分钟巡检一次容量，超 MaxBytes 按最久未访问淘汰；归档对象在归档时已做行数校验，缓存层信任对象内容.
/// 目录布局：{ContentRoot}/data/cache/cold/by-key/{完整对象键的 SHA-256}.parquet.
/// </summary>
public sealed class ColdCacheService : BackgroundService
{
    /// <summary>预热队列容量（满即丢弃，查询仍走 S3 直读，不阻塞）.</summary>
    public const int QueueCapacity = 64;

    private const string TempSuffix = ".tmp";

    private static readonly string CacheDirectory = Path.Combine("data", "cache", "cold", "by-key");

    private readonly ISystemSettingsProvider _settings;
    private readonly ITuningState _tuning;
    private readonly IObjectStore _objectStore;
    private readonly ILogger<ColdCacheService> _logger;
    private readonly Channel<string> _queue = Channel.CreateBounded<string>(new BoundedChannelOptions(QueueCapacity)
    {
        SingleReader = true,
        SingleWriter = false,
        FullMode = BoundedChannelFullMode.Wait,
    });
    private readonly ConcurrentDictionary<string, byte> _pendingWarms = new(StringComparer.Ordinal);
    private readonly object _lock = new();
    private readonly Dictionary<string, CacheEntry> _entries = new(StringComparer.Ordinal);
    private long _totalBytes;

    private sealed record CacheEntry(string Path, long Size, DateTime LastAccess);

    /// <summary>
    /// Initializes a new instance of the <see cref="ColdCacheService"/> class.
    /// </summary>
    /// <param name="settings">系统设置（运行参数 ColdCache 开关，保存即生效）.</param>
    /// <param name="tuning">自动调参状态（缓存容量上限）.</param>
    /// <param name="objectStore">对象存储（下载通道）.</param>
    /// <param name="logger">日志.</param>
    public ColdCacheService(ISystemSettingsProvider settings, ITuningState tuning, IObjectStore objectStore, ILogger<ColdCacheService> logger)
    {
        _settings = settings;
        _tuning = tuning;
        _objectStore = objectStore;
        _logger = logger;
    }

    /// <summary>
    /// 缓存命中返回本地文件路径（未命中返回 null；命中会刷新 LRU 访问时间）.
    /// </summary>
    /// <param name="objectKey">归档对象键.</param>
    /// <returns>本地缓存路径或 null.</returns>
    public string? TryGetLocalPath(string objectKey)
    {
        if (!_settings.IsColdCacheEnabled())
        {
            return null;
        }

        lock (_lock)
        {
            if (_entries.TryGetValue(objectKey, out var entry))
            {
                if (File.Exists(entry.Path))
                {
                    _entries[objectKey] = entry with { LastAccess = DateTime.UtcNow };
                    return entry.Path;
                }

                _entries.Remove(objectKey);
                _totalBytes -= entry.Size;
            }

            // 进程重启后按磁盘文件重建 LRU；检查与登记在同一锁内，避免重复计量。
            var cachePath = GetCachePath(objectKey);
            var file = new FileInfo(cachePath);
            if (!file.Exists || file.Length <= 0)
            {
                return null;
            }

            var size = file.Length;
            _entries.Add(objectKey, new CacheEntry(cachePath, size, DateTime.UtcNow));
            _totalBytes += size;
            return cachePath;
        }
    }

    /// <summary>
    /// 后台预热（fire-and-forget）：已命中或未启用时直接返回，否则入队等待串行下载.
    /// </summary>
    /// <param name="objectKey">归档对象键.</param>
    public void Warm(string objectKey)
    {
        if (!_settings.IsColdCacheEnabled() || !_pendingWarms.TryAdd(objectKey, 0))
        {
            return;
        }

        var queued = false;
        try
        {
            // TryWrite 在满队列时返回 false，调用方仍直接读对象存储。
            queued = TryGetLocalPath(objectKey) == null && _queue.Writer.TryWrite(objectKey);
        }
        finally
        {
            if (!queued)
            {
                _pendingWarms.TryRemove(objectKey, out _);
            }
        }
    }

    /// <summary>
    /// 失效并删除缓存文件（保留策略删除归档对象后调用，防止超期数据经缓存继续可读）.
    /// </summary>
    /// <param name="objectKey">归档对象键.</param>
    public void Invalidate(string objectKey)
    {
        var cachePath = GetCachePath(objectKey);
        lock (_lock)
        {
            if (_entries.Remove(objectKey, out var entry))
            {
                _totalBytes -= entry.Size;
            }

            TryDeleteFile(cachePath);
        }
    }

    /// <inheritdoc/>
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        _logger.LogInformation("Cold cache service started (enabled={Enabled}, maxBytes={MaxBytes})", _settings.IsColdCacheEnabled(), _tuning.ColdCacheMaxBytes);
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await _queue.Reader.WaitToReadAsync(stoppingToken);
                while (_queue.Reader.TryRead(out var objectKey))
                {
                    try
                    {
                        await DownloadAsync(objectKey, stoppingToken);
                    }
                    finally
                    {
                        _pendingWarms.TryRemove(objectKey, out _);
                    }
                }

                // 每批下载后检查容量（低于上限时为廉价判断；空闲期容量只增于下载/TryGet 重建两处，均已触发检查）
                Sweep();
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (Exception exception)
            {
                _logger.LogError(exception, "Cold cache loop failed");
                try
                {
                    await Task.Delay(TimeSpan.FromSeconds(1), stoppingToken);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
            }
        }

        _logger.LogInformation("Cold cache service stopped");
    }

    private async Task DownloadAsync(string objectKey, CancellationToken cancellationToken)
    {
        if (!_settings.IsColdCacheEnabled() || TryGetLocalPath(objectKey) != null)
        {
            return;
        }

        var cachePath = GetCachePath(objectKey);
        var tempPath = cachePath + TempSuffix;
        try
        {
            await _objectStore.DownloadAsync(objectKey, tempPath, cancellationToken);
            if (!_settings.IsColdCacheEnabled())
            {
                TryDeleteFile(tempPath);
                return;
            }

            Directory.CreateDirectory(Path.GetDirectoryName(cachePath)!);
            var size = new FileInfo(tempPath).Length;
            lock (_lock)
            {
                File.Move(tempPath, cachePath, overwrite: true);
                if (_entries.TryGetValue(objectKey, out var existing))
                {
                    _totalBytes -= existing.Size;
                }

                _entries[objectKey] = new CacheEntry(cachePath, size, DateTime.UtcNow);
                _totalBytes += size;
            }

            _logger.LogInformation("Cold cache warmed {ObjectKey} → {CachePath} ({Size} bytes)", objectKey, cachePath, size);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            _logger.LogWarning(exception, "Cold cache warm failed (query keeps using direct read): {ObjectKey}", objectKey);
            TryDeleteFile(tempPath);
        }
    }

    private void Sweep()
    {
        var maxBytes = _tuning.ColdCacheMaxBytes;
        lock (_lock)
        {
            if (_totalBytes <= maxBytes)
            {
                return;
            }

            // 超限按最久未访问淘汰（删除文件并移除条目）
            foreach (var pair in _entries.OrderBy(pair => pair.Value.LastAccess).ToList())
            {
                if (_totalBytes <= maxBytes)
                {
                    break;
                }

                _entries.Remove(pair.Key);
                _totalBytes -= pair.Value.Size;
                TryDeleteFile(pair.Value.Path);
                _logger.LogInformation("Cold cache evicted {CachePath} ({Size} bytes)", pair.Value.Path, pair.Value.Size);
            }
        }
    }

    private void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch (IOException exception)
        {
            _logger.LogWarning(exception, "删除冷缓存文件失败：{Path}", path);
        }
    }

    internal static string GetCachePath(string objectKey)
    {
        // 旧目录无法区分桶与前缀，完整对象键落到独立命名空间后再重新预热。
        var byteCount = System.Text.Encoding.UTF8.GetByteCount(objectKey);
        Span<byte> encodedKey = byteCount <= 512 ? stackalloc byte[byteCount] : new byte[byteCount];
        System.Text.Encoding.UTF8.GetBytes(objectKey, encodedKey);
        Span<byte> digest = stackalloc byte[System.Security.Cryptography.SHA256.HashSizeInBytes];
        System.Security.Cryptography.SHA256.HashData(encodedKey, digest);
        return Path.Combine(AppConst.ContentRoot, CacheDirectory, Convert.ToHexStringLower(digest) + ".parquet");
    }
}
