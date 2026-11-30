using Microsoft.Extensions.Logging;
using SData.Infra;
using SData.Infra.Configuration;
using SData.Infra.Exceptions;
using SData.Settings;

namespace SData.Store.Core;

/// <summary>
/// S3 SECRET 管理（IS3SecretManager 实现，契约在 Settings.Shared）：
/// 管理 S3 配置保存与 SECRET 应用，并使用独立的临时 SECRET 测试连接.
/// </summary>
public class S3SecretManager : IS3SecretManager
{
    /// <summary>连接测试对象名（写入桶根/前缀下，数百字节，保留不清理）.</summary>
    public const string TestObjectName = ".sdata-conn-test.parquet";

    private readonly DuckDbConnectionManager _connectionManager;
    private readonly ILogger<S3SecretManager> _logger;

    /// <summary>
    /// Initializes a new instance of the <see cref="S3SecretManager"/> class.
    /// </summary>
    /// <param name="connectionManager">连接管理器.</param>
    /// <param name="logger">日志.</param>
    public S3SecretManager(DuckDbConnectionManager connectionManager, ILogger<S3SecretManager> logger)
    {
        _connectionManager = connectionManager;
        _logger = logger;
    }

    /// <inheritdoc/>
    public Task ApplyS3SecretAsync(S3Options s3, CancellationToken cancellationToken)
    {
        return _connectionManager.ApplyS3SecretAsync(s3, cancellationToken);
    }

    /// <inheritdoc/>
    public Task<S3Options> SaveAndApplyS3SecretAsync(Func<S3Options> buildOptions, Func<S3Options, Task> persist, CancellationToken cancellationToken)
        => _connectionManager.UpdateS3SecretAsync(buildOptions, persist, cancellationToken);

    /// <inheritdoc/>
    public async Task TestConnectionAsync(S3Options s3, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(s3.Endpoint) || string.IsNullOrWhiteSpace(s3.Bucket))
        {
            throw BusinessException.Throw(400, "端点与存储桶不能为空");
        }

        if (S3SecretBuilder.NormalizeEndpoint(s3.Endpoint).Length == 0)
        {
            throw BusinessException.Throw(400, "S3 端点格式无效：请填写 host[:port]（可带 http:// 或 https:// 前缀，如 http://s3.example.com:9000）");
        }

        var prefix = string.IsNullOrWhiteSpace(s3.Prefix) ? string.Empty : s3.Prefix.TrimEnd('/') + "/";
        var target = $"s3://{s3.Bucket}/{prefix}{TestObjectName}";
        var destination = target.Replace("'", "''");

        // 测试凭据只覆盖连接测试文件，避免同桶的归档选择测试端点。
        using var lease = await _connectionManager.LockS3SecretsAsync(cancellationToken);
        await _connectionManager.ExecuteWriteAsync(
            S3SecretBuilder.BuildCreateSql("sdata_s3_test", s3, target),
            cancellationToken: cancellationToken);
        try
        {
            await _connectionManager.ExecuteWriteAsync(
                $"COPY (SELECT 1 AS ok) TO '{destination}' (FORMAT PARQUET)",
                cancellationToken: cancellationToken);
            _logger.LogInformation("S3 connection test succeeded (bucket={Bucket}, endpoint={Endpoint})", s3.Bucket, s3.Endpoint);
        }
        finally
        {
            try
            {
                await _connectionManager.ExecuteWriteAsync("DROP SECRET IF EXISTS sdata_s3_test", cancellationToken: CancellationToken.None);
            }
            catch (Exception exception)
            {
                _logger.LogWarning(exception, "清理测试 SECRET 失败（不影响功能）");
            }
        }
    }
}
