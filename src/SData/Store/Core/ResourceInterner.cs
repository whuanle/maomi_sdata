using Microsoft.Extensions.Logging;
using SData.Infra.Services;

namespace SData.Store.Core;

/// <summary>
/// resource 字典编码器。已提交的 ID 按物理分区世代缓存；事务内新增的映射先保存在当前批次.
/// </summary>
public sealed class ResourceInterner(IIdProvider idProvider, ILogger<ResourceInterner>? logger = null)
{
    /// <summary>distinct 数告警阈值.</summary>
    public const int DistinctWarnThreshold = 10_000;

    // 最多缓存 8 个日志与链路分区。旧分区淘汰只影响去重率，已存数据仍可读。
    private const int MaxPartitions = 8;

    private readonly Dictionary<long, Dictionary<string, long>> _partitions = new();

    /// <summary>在单写门内取得当前物理分区的资源批次.</summary>
    internal Batch BeginBatch(long generation, string table)
    {
        if (!_partitions.TryGetValue(generation, out var committed))
        {
            if (_partitions.Count == MaxPartitions)
            {
                _partitions.Remove(_partitions.Keys.Min());
            }

            committed = new Dictionary<string, long>(StringComparer.Ordinal);
            _partitions.Add(generation, committed);
        }

        return new Batch(committed, table, idProvider, logger);
    }

    internal sealed class Batch(
        Dictionary<string, long> committed,
        string table,
        IIdProvider idProvider,
        ILogger<ResourceInterner>? logger)
    {
        private string? _lastResource;
        private long _lastId;

        public Dictionary<string, long> Entries { get; } = new(StringComparer.Ordinal);

        public long? Intern(string? resource)
        {
            if (resource == null)
            {
                return null;
            }

            // 同一个 OTLP resource 块共享字符串引用，批次内可跳过内容哈希。
            if (ReferenceEquals(_lastResource, resource))
            {
                return _lastId;
            }

            if (!committed.TryGetValue(resource, out var id) && !Entries.TryGetValue(resource, out id))
            {
                id = idProvider.GetLongId();
                Entries.Add(resource, id);
            }

            _lastResource = resource;
            _lastId = id;
            return id;
        }

        public void Commit()
        {
            var previousCount = committed.Count;
            foreach (var (resource, id) in Entries)
            {
                committed.Add(resource, id);
            }

            if (previousCount < DistinctWarnThreshold && committed.Count >= DistinctWarnThreshold)
            {
                logger?.LogWarning("Resource distinct count reached {Count} for {Table} — dedup benefit collapsing, check producer resource attributes", committed.Count, table);
            }
        }
    }
}
