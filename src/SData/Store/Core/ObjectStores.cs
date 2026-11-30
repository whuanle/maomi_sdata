using Amazon.S3;
using Amazon.S3.Model;
using Microsoft.Extensions.Logging;
using SData.Infra;
using SData.Infra.Configuration;
using SData.Infra.Exceptions;
using SData.Settings;

namespace SData.Store.Core;

/// <summary>
/// 冷存档对象统一访问接口：本地冷存目录与 S3 对象同一抽象（删除/下载/存在性检查），
/// 供冷缓存预热（Wave 下载）与保留策略过期清理（删除）复用；单测走本地实现，S3 实现留 e2e 集成窗.
/// </summary>
public interface IObjectStore
{
    /// <summary>
    /// 对象是否存在（不存在/无权限返回 false，不抛异常）.
    /// </summary>
    /// <param name="objectKey">对象键（s3://bucket/key 或相对 ContentRoot 的本地路径）.</param>
    /// <param name="cancellationToken">取消.</param>
    /// <returns>存在返回 true.</returns>
    Task<bool> ExistsAsync(string objectKey, CancellationToken cancellationToken = default);

    /// <summary>
    /// 下载对象到本地文件（调用方用临时文件名传入，实现内做原子落位保证半写不可见）.
    /// </summary>
    /// <param name="objectKey">对象键.</param>
    /// <param name="localPath">目标本地文件路径（临时文件）.</param>
    /// <param name="cancellationToken">取消.</param>
    /// <returns>Task.</returns>
    Task DownloadAsync(string objectKey, string localPath, CancellationToken cancellationToken = default);

    /// <summary>缓存对象来源。空字符串表示本地或单一来源，null 表示当前没有来源.</summary>
    /// <param name="objectKey">归档对象键.</param>
    /// <returns>来源标识.</returns>
    string? GetCacheSource(string objectKey) => string.Empty;

    /// <summary>为捕获的来源下载缓存文件。来源已变更且未下载时返回 false.</summary>
    /// <param name="objectKey">归档对象键.</param>
    /// <param name="source">排队时捕获的来源.</param>
    /// <param name="localPath">目标临时文件.</param>
    /// <param name="cancellationToken">取消.</param>
    /// <returns>是否成功下载.</returns>
    async Task<bool> DownloadForCacheAsync(string objectKey, string source, string localPath, CancellationToken cancellationToken)
    {
        if (source.Length != 0)
        {
            return false;
        }

        await DownloadAsync(objectKey, localPath, cancellationToken);
        return true;
    }

    /// <summary>
    /// 删除对象（S3 协议删除幂等：键不存在同样成功；本地实现忽略不存在的文件）.
    /// </summary>
    /// <param name="objectKey">对象键.</param>
    /// <param name="cancellationToken">取消.</param>
    /// <returns>Task.</returns>
    Task DeleteAsync(string objectKey, CancellationToken cancellationToken = default);

    /// <summary>使用台账登记的归档来源删除对象.</summary>
    /// <param name="objectKey">对象键.</param>
    /// <param name="s3EndpointKey">S3 归档端点指纹.</param>
    /// <param name="cancellationToken">取消.</param>
    /// <returns>Task.</returns>
    Task DeleteArchivedAsync(string objectKey, string? s3EndpointKey, CancellationToken cancellationToken)
    {
        if (objectKey.StartsWith("s3://", StringComparison.Ordinal))
        {
            throw BusinessException.Throw(409, "对象存储不支持验证 S3 归档来源，保留待清理对象");
        }

        return DeleteAsync(objectKey, cancellationToken);
    }
}

/// <summary>
/// 按 objectKey 前缀路由的复合对象存储：s3:// → S3，否则本地冷存（相对 ContentRoot）.
/// </summary>
public sealed class CompositeObjectStore : IObjectStore
{
    private readonly LocalObjectStore _local;
    private readonly S3ObjectStore _s3;

    /// <summary>
    /// Initializes a new instance of the <see cref="CompositeObjectStore"/> class.
    /// </summary>
    /// <param name="local">本地对象存储.</param>
    /// <param name="s3">S3 对象存储.</param>
    public CompositeObjectStore(LocalObjectStore local, S3ObjectStore s3)
    {
        _local = local;
        _s3 = s3;
    }

    /// <inheritdoc/>
    public Task<bool> ExistsAsync(string objectKey, CancellationToken cancellationToken = default)
    {
        return IsS3Key(objectKey)
            ? _s3.ExistsAsync(objectKey, cancellationToken)
            : _local.ExistsAsync(objectKey, cancellationToken);
    }

    /// <inheritdoc/>
    public Task DownloadAsync(string objectKey, string localPath, CancellationToken cancellationToken = default)
    {
        return IsS3Key(objectKey)
            ? _s3.DownloadAsync(objectKey, localPath, cancellationToken)
            : _local.DownloadAsync(objectKey, localPath, cancellationToken);
    }

    /// <inheritdoc/>
    public string? GetCacheSource(string objectKey) => IsS3Key(objectKey) ? _s3.GetCacheEndpoint() : string.Empty;

    /// <inheritdoc/>
    public async Task<bool> DownloadForCacheAsync(string objectKey, string source, string localPath, CancellationToken cancellationToken)
    {
        if (IsS3Key(objectKey))
        {
            return await _s3.DownloadForCacheAsync(objectKey, source, localPath, cancellationToken);
        }

        await _local.DownloadAsync(objectKey, localPath, cancellationToken);
        return true;
    }

    /// <inheritdoc/>
    public Task DeleteAsync(string objectKey, CancellationToken cancellationToken = default)
    {
        return IsS3Key(objectKey)
            ? _s3.DeleteAsync(objectKey, cancellationToken)
            : _local.DeleteAsync(objectKey, cancellationToken);
    }

    /// <inheritdoc/>
    public Task DeleteArchivedAsync(string objectKey, string? s3EndpointKey, CancellationToken cancellationToken)
        => IsS3Key(objectKey) ? _s3.DeleteArchivedAsync(objectKey, s3EndpointKey, cancellationToken) : _local.DeleteAsync(objectKey, cancellationToken);

    private static bool IsS3Key(string objectKey)
    {
        return objectKey.StartsWith("s3://", StringComparison.Ordinal);
    }
}

/// <summary>
/// 本地冷存对象存储（对象键为相对 ContentRoot 的路径，如 data/cold/logs/20260101.parquet）.
/// </summary>
public sealed class LocalObjectStore : IObjectStore
{
    /// <inheritdoc/>
    public Task<bool> ExistsAsync(string objectKey, CancellationToken cancellationToken = default)
    {
        return Task.FromResult(File.Exists(Path.Combine(AppConst.GetPath(), objectKey)));
    }

    /// <inheritdoc/>
    public async Task DownloadAsync(string objectKey, string localPath, CancellationToken cancellationToken = default)
    {
        var source = Path.Combine(AppConst.GetPath(), objectKey);
        Directory.CreateDirectory(Path.GetDirectoryName(localPath)!);
        await using var input = File.OpenRead(source);
        await using var output = File.Create(localPath);
        await input.CopyToAsync(output, cancellationToken);
    }

    /// <inheritdoc/>
    public Task DeleteAsync(string objectKey, CancellationToken cancellationToken = default)
    {
        var path = Path.Combine(AppConst.GetPath(), objectKey);
        if (File.Exists(path))
        {
            File.Delete(path);
        }

        return Task.CompletedTask;
    }
}

/// <summary>
/// S3 兼容对象存储（AWSSDK.S3，ForcePathStyle 兼容 MinIO；Endpoint/Bucket 未配置时方法返回空结果不建连接）.
/// </summary>
public sealed class S3ObjectStore : IDisposable
{
    private readonly Func<S3Options> _getS3;
    private readonly Func<string?> _getCacheEndpoint;
    private readonly ILogger<S3ObjectStore> _logger;
    private readonly object _clientLock = new();
    private ClientState? _currentClient;
    private bool _disposed;

    /// <summary>
    /// Initializes a new instance of the <see cref="S3ObjectStore"/> class.
    /// </summary>
    /// <param name="options">系统配置（S3 段）.</param>
    /// <param name="logger">日志.</param>
    internal S3ObjectStore(SystemOptions options, ILogger<S3ObjectStore> logger)
        : this(() => options.S3, () => options.S3.GetConfiguredEndpoint(), logger)
    {
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="S3ObjectStore"/> class.
    /// </summary>
    /// <param name="settings">系统设置.</param>
    /// <param name="logger">日志.</param>
    public S3ObjectStore(ISystemSettingsProvider settings, ILogger<S3ObjectStore> logger)
        : this(settings.GetS3, settings.GetS3CacheEndpoint, logger)
    {
    }

    private S3ObjectStore(Func<S3Options> getS3, Func<string?> getCacheEndpoint, ILogger<S3ObjectStore> logger)
    {
        _getS3 = getS3;
        _getCacheEndpoint = getCacheEndpoint;
        _logger = logger;
    }

    /// <summary>
    /// 对象是否存在.
    /// </summary>
    /// <param name="objectKey">s3:// 对象键.</param>
    /// <param name="cancellationToken">取消.</param>
    /// <returns>存在返回 true.</returns>
    public async Task<bool> ExistsAsync(string objectKey, CancellationToken cancellationToken = default)
    {
        var target = _getS3();
        if (!IsConfigured(target))
        {
            return false;
        }

        var (bucket, key) = ParseKey(objectKey);
        using var lease = RentClient(target);
        try
        {
            await lease.Client.GetObjectMetadataAsync(bucket, key, cancellationToken);
            return true;
        }
        catch (AmazonS3Exception exception) when (exception.StatusCode == System.Net.HttpStatusCode.NotFound)
        {
            return false;
        }
    }

    /// <summary>
    /// 下载对象到本地临时文件（流式写盘，调用方负责原子落位）.
    /// </summary>
    /// <param name="objectKey">s3:// 对象键.</param>
    /// <param name="localPath">目标本地文件.</param>
    /// <param name="cancellationToken">取消.</param>
    /// <returns>Task.</returns>
    public async Task DownloadAsync(string objectKey, string localPath, CancellationToken cancellationToken = default)
    {
        var target = _getS3();
        if (!IsConfigured(target))
        {
            throw BusinessException.Throw(400, "S3 冷存储未配置（Endpoint/Bucket 为空），无法下载冷数据");
        }

        await DownloadAsync(target, objectKey, localPath, cancellationToken);
    }

    internal string? GetCacheEndpoint() => _getCacheEndpoint();

    internal async Task<bool> DownloadForCacheAsync(string objectKey, string source, string localPath, CancellationToken cancellationToken)
    {
        var target = _getS3();
        if (target.GetConfiguredEndpoint() != source)
        {
            return false;
        }

        await DownloadAsync(target, objectKey, localPath, cancellationToken);
        return true;
    }

    private async Task DownloadAsync(S3Options target, string objectKey, string localPath, CancellationToken cancellationToken)
    {
        var (bucket, key) = ParseKey(objectKey);
        Directory.CreateDirectory(Path.GetDirectoryName(localPath)!);
        using var lease = RentClient(target);
        using var response = await lease.Client.GetObjectAsync(bucket, key, cancellationToken);
        await using var output = File.Create(localPath);
        await response.ResponseStream.CopyToAsync(output, cancellationToken);
    }

    /// <summary>
    /// 删除对象（S3 删除幂等，键不存在同样返回成功）.
    /// </summary>
    /// <param name="objectKey">s3:// 对象键.</param>
    /// <param name="cancellationToken">取消.</param>
    /// <returns>Task.</returns>
    public Task DeleteAsync(string objectKey, CancellationToken cancellationToken = default)
        => DeleteArchivedAsync(objectKey, null, cancellationToken);

    internal async Task DeleteArchivedAsync(string objectKey, string? s3EndpointKey, CancellationToken cancellationToken)
    {
        var target = _getS3();
        if (s3EndpointKey is null || s3EndpointKey != S3SecretBuilder.GetEndpointKey(target.GetConfiguredEndpoint()))
        {
            throw BusinessException.Throw(409, "S3 归档端点未登记或与当前端点不符，保留待清理对象");
        }

        var (bucket, key) = ParseKey(objectKey);
        using var lease = RentClient(target);
        await lease.Client.DeleteObjectAsync(bucket, key, cancellationToken);
        _logger.LogInformation("Deleted cold object {ObjectKey}", objectKey);
    }

    /// <inheritdoc/>
    public void Dispose()
    {
        lock (_clientLock)
        {
            _disposed = true;
            ReplaceClient(null);
        }
    }

    private ClientLease RentClient(S3Options target)
    {
        var url = S3SecretBuilder.GetServiceUrl(target.Endpoint);
        lock (_clientLock)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            var client = _currentClient;
            if (client == null || client.Url != url || client.AccessKey != target.AccessKey || client.SecretKey != target.SecretKey)
            {
                var sdk = new AmazonS3Client(target.AccessKey, target.SecretKey, new AmazonS3Config
                {
                    ServiceURL = url,
                    ForcePathStyle = true,
                    AuthenticationRegion = "us-east-1",
                });
                client = new ClientState(url, target.AccessKey, target.SecretKey, sdk);
                ReplaceClient(client);
            }

            client.ActiveRequests++;
            return new ClientLease(this, client);
        }
    }

    private void Release(ClientState client)
    {
        lock (_clientLock)
        {
            client.ActiveRequests--;
            if (client.ActiveRequests == 0 && client != _currentClient)
            {
                client.Sdk.Dispose();
            }
        }
    }

    // 调用方持有 _clientLock；已有请求用完旧客户端后负责释放。
    private void ReplaceClient(ClientState? replacement)
    {
        var previous = _currentClient;
        _currentClient = replacement;
        if (previous?.ActiveRequests == 0)
        {
            previous.Sdk.Dispose();
        }
    }

    private static bool IsConfigured(S3Options target) => target.GetConfiguredEndpoint() is not null;

    private sealed class ClientState(string url, string accessKey, string secretKey, IAmazonS3 sdk)
    {
        public string Url { get; } = url;

        public string AccessKey { get; } = accessKey;

        public string SecretKey { get; } = secretKey;

        public IAmazonS3 Sdk { get; } = sdk;

        public int ActiveRequests { get; set; }
    }

    private readonly struct ClientLease(S3ObjectStore owner, ClientState state) : IDisposable
    {
        public IAmazonS3 Client => state.Sdk;

        public void Dispose() => owner.Release(state);
    }

    private static (string Bucket, string Key) ParseKey(string objectKey)
    {
        var trimmed = objectKey["s3://".Length..];
        var separator = trimmed.IndexOf('/');
        if (separator <= 0 || separator == trimmed.Length - 1)
        {
            throw BusinessException.Throw(400, $"非法 S3 对象键：{objectKey}");
        }

        return (trimmed[..separator], trimmed[(separator + 1)..]);
    }
}
