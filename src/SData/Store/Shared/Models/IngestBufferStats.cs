namespace SData.Store.Models;

/// <summary>共享写入器最近失败，原因已分类，不含载荷或凭据.</summary>
public record IngestWriterFailure(string Code, string Reason, DateTimeOffset At, DateTimeOffset? RecoveredAt)
{
    internal object Incident { get; } = new();
}


/// <summary>
/// 接入缓冲统计.
/// </summary>
public class IngestBufferStats
{
    /// <summary>共享批量写入器的安全失败快照；不含原始异常.</summary>
    public IngestWriterFailure? WriterFailure { get; set; }

    /// <summary>
    /// 各类型队列中尚未读出的条数，键为小写类型名.
    /// </summary>
    public Dictionary<string, long> Buffered { get; set; } = new();

    /// <summary>共享队列中尚未读出的总条数，含不占条数闸门的 MQ 记录.</summary>
    public long TotalBuffered { get; set; }

    /// <summary>
    /// 已落库条数.
    /// </summary>
    public Dictionary<string, long> Processed { get; set; } = new();

    /// <summary>
    /// 因缓冲满丢弃条数.
    /// </summary>
    public Dictionary<string, long> Dropped { get; set; } = new();

    /// <summary>尚未释放的载荷预留字节，包含已出队待提交的记录.</summary>
    public long BufferedBytes { get; set; }

    /// <summary>接入字节预算上限（启动配置）.</summary>
    public long ByteBudgetBytes { get; set; }
}
