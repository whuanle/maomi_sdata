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
/// 本地用 by-key 目录，S3 用 by-endpoint 目录，缓存名为来源和完整对象键的 SHA-256.
/// </summary>
public sealed class ColdCacheService : BackgroundService
{
    /// <summary>预热队列容量（满即丢弃，查询仍走 S3 直读，不阻塞）.</summary>
    public const int QueueCapacity = 64;

    private const string TempSuffix = ".tmp";

    private static readonly string CacheDirectory = Path.Combine("data", "cache", "cold", "by-key");
    private static readonly string EndpointCacheDirectory = Path.Combine("data", "cache", "cold", "by-endpoint");

    private readonly ISystemSettingsProvider _settings;
    private readonly ITuningState _tuning;
    private readonly IObjectStore _objectStore;
    private readonly ILogger<ColdCacheService> _logger;
    private readonly Channel<CacheIdentity> _queue = Channel.CreateBounded<CacheIdentity>(new BoundedChannelOptions(QueueCapacity)
    {
        SingleReader = true,
        SingleWriter = false,
        FullMode = BoundedChannelFullMode.Wait,
    });
    private readonly ConcurrentDictionary<CacheIdentity, byte> _pendingWarms = new();
    private readonly object _lock = new();
    private readonly Dictionary<CacheIdentity, CacheEntry> _entries = new();
    private long _totalBytes;

    private sealed record CacheEntry(string Path, long Size, DateTime LastAccess);

    private readonly record struct CacheIdentity(string ObjectKey, string Source);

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
    public string? TryGetLocalPath(string objectKey) => TryGetLocalPath(objectKey, null);

    internal string? TryGetLocalPath(string objectKey, string? s3Endpoint)
    {
        if (!_settings.IsColdCacheEnabled() || GetCacheIdentity(objectKey, s3Endpoint) is not { } identity)
        {
            return null;
        }

        return TryGetLocalPath(identity);
    }

    private string? TryGetLocalPath(CacheIdentity identity)
    {
        lock (_lock)
        {
            if (_entries.TryGetValue(identity, out var entry))
            {
                if (File.Exists(entry.Path))
                {
                    _entries[identity] = entry with { LastAccess = DateTime.UtcNow };
                    return entry.Path;
                }

                _entries.Remove(identity);
                _totalBytes -= entry.Size;
            }

            // 进程重启后按磁盘文件重建 LRU；检查与登记在同一锁内，避免重复计量。
            var cachePath = GetCachePath(identity);
            var file = new FileInfo(cachePath);
            if (!file.Exists || file.Length <= 0)
            {
                return null;
            }

            var size = file.Length;
            _entries.Add(identity, new CacheEntry(cachePath, size, DateTime.UtcNow));
            _totalBytes += size;
            return cachePath;
        }
    }

    /// <summary>
    /// 后台预热（fire-and-forget）：已命中或未启用时直接返回，否则入队等待串行下载.
    /// </summary>
    /// <param name="objectKey">归档对象键.</param>
    public void Warm(string objectKey) => Warm(objectKey, null);

    internal void Warm(string objectKey, string? s3Endpoint)
    {
        if (!_settings.IsColdCacheEnabled() || GetCacheIdentity(objectKey, s3Endpoint) is not { } identity || !_pendingWarms.TryAdd(identity, 0))
        {
            return;
        }

        var queued = false;
        try
        {
            // TryWrite 在满队列时返回 false，调用方仍直接读对象存储。
            queued = TryGetLocalPath(identity) == null && _queue.Writer.TryWrite(identity);
        }
        finally
        {
            if (!queued)
            {
                _pendingWarms.TryRemove(identity, out _);
            }
        }
    }

    /// <summary>
    /// 失效并删除缓存文件（保留策略删除归档对象后调用，防止超期数据经缓存继续可读）.
    /// </summary>
    /// <param name="objectKey">归档对象键.</param>
    public void Invalidate(string objectKey) => Invalidate(objectKey, null);

    internal void Invalidate(string objectKey, string? s3EndpointKey)
    {
        if (GetCacheIdentity(objectKey) is not { } identity ||
            (s3EndpointKey is not null && s3EndpointKey != S3SecretBuilder.GetEndpointKey(identity.Source)))
        {
            return;
        }

        var cachePath = GetCachePath(identity);
        lock (_lock)
        {
            if (_entries.Remove(identity, out var entry))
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
                while (_queue.Reader.TryRead(out var identity))
                {
                    try
                    {
                        await DownloadAsync(identity, stoppingToken);
                    }
                    finally
                    {
                        _pendingWarms.TryRemove(identity, out _);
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

    private async Task DownloadAsync(CacheIdentity identity, CancellationToken cancellationToken)
    {
        if (!_settings.IsColdCacheEnabled() || TryGetLocalPath(identity) != null)
        {
            return;
        }

        var cachePath = GetCachePath(identity);
        var tempPath = cachePath + TempSuffix;
        try
        {
            if (!await _objectStore.DownloadForCacheAsync(identity.ObjectKey, identity.Source, tempPath, cancellationToken))
            {
                return;
            }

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
                if (_entries.TryGetValue(identity, out var existing))
                {
                    _totalBytes -= existing.Size;
                }

                _entries[identity] = new CacheEntry(cachePath, size, DateTime.UtcNow);
                _totalBytes += size;
            }

            _logger.LogInformation("Cold cache warmed {ObjectKey} → {CachePath} ({Size} bytes)", identity.ObjectKey, cachePath, size);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            _logger.LogWarning(exception, "Cold cache warm failed (query keeps using direct read): {ObjectKey}", identity.ObjectKey);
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

    private CacheIdentity? GetCacheIdentity(string objectKey, string? s3Endpoint = null) => (s3Endpoint ?? _objectStore.GetCacheSource(objectKey)) is { } source
        ? new CacheIdentity(objectKey, source) : null;

    internal static string GetCachePath(string objectKey) => GetCachePath(new CacheIdentity(objectKey, string.Empty));

    private static string GetCachePath(CacheIdentity identity)
    {
        var encoding = System.Text.Encoding.UTF8;
        var sourceBytes = encoding.GetByteCount(identity.Source);
        var keyOffset = sourceBytes == 0 ? 0 : sizeof(int) + sourceBytes;
        var byteCount = keyOffset + encoding.GetByteCount(identity.ObjectKey);
        Span<byte> encodedKey = byteCount <= 512 ? stackalloc byte[byteCount] : new byte[byteCount];
        if (sourceBytes != 0)
        {
            System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(encodedKey, sourceBytes);
            encoding.GetBytes(identity.Source, encodedKey[sizeof(int)..]);
        }

        encoding.GetBytes(identity.ObjectKey, encodedKey[keyOffset..]);
        Span<byte> digest = stackalloc byte[System.Security.Cryptography.SHA256.HashSizeInBytes];
        System.Security.Cryptography.SHA256.HashData(encodedKey, digest);
        var directory = sourceBytes == 0 ? CacheDirectory : EndpointCacheDirectory;
        return Path.Combine(AppConst.ContentRoot, directory, Convert.ToHexStringLower(digest) + ".parquet");
    }
}
