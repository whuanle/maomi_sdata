using System.ComponentModel.DataAnnotations.Schema;

namespace SData.Database.Entities;

/// <summary>
/// 冷存档台账（T512）：一域一天一行，幂等归档依据（归档前查台账跳过已完成天）.
/// </summary>
public class ColdArchiveEntity : Audits.FullAuditedEntity
{
    /// <summary>
    /// id.
    /// </summary>
    public long Id { get; set; }

    /// <summary>
    /// 数据域（logs/traces/metrics/iot）.
    /// </summary>
    public string Domain { get; set; } = string.Empty;

    /// <summary>
    /// 归档天（UTC yyyyMMdd 字符串，与天表名后缀一致）.
    /// </summary>
    public string Day { get; set; } = string.Empty;

    /// <summary>
    /// 冷层对象键（s3://... 或本地冷存目录路径）.
    /// </summary>
    public string ObjectKey { get; set; } = string.Empty;

    /// <summary>对象键中唯一的 GUID 批次标记；无标记为空字符串，旧记录或多个不同标记为 null.</summary>
    [Column("lookup_batch_id")]
    public string? LookupBatchId { get; set; }

    /// <summary>实际写入的 S3 端点指纹。空表示本地对象或来源未知.</summary>
    [Column("s3_endpoint_key")]
    public string? S3EndpointKey { get; set; }

    /// <summary>已登记对象删除，等待存储和台账均清理完成.</summary>
    [Column("delete_pending")]
    public bool DeletePending { get; set; }

    /// <summary>
    /// 归档行数（与原天表 COUNT(*) 一致才落台账）.
    /// </summary>
    public long RowCount { get; set; }

    /// <summary>
    /// 归档完成时间（UTC）.
    /// </summary>
    public DateTimeOffset ArchivedTime { get; set; }

    internal static string? FindLookupBatchId(string objectKey)
    {
        var firstSlash = objectKey.IndexOf('/');
        if (firstSlash < 0)
        {
            return string.Empty;
        }

        string? batchId = null;
        var rest = objectKey.AsSpan(firstSlash + 1);
        while (rest.IndexOf('/') is var nextSlash && nextSlash >= 0)
        {
            var segment = rest[..nextSlash];
            if (segment.Length == 32 && Guid.TryParseExact(segment, "N", out _))
            {
                if (batchId is not null && !segment.SequenceEqual(batchId))
                {
                    return null;
                }

                batchId ??= segment.ToString();
            }

            rest = rest[(nextSlash + 1)..];
        }

        return batchId ?? string.Empty;
    }
}
