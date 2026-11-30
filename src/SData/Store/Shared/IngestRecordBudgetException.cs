namespace SData.Store;

/// <summary>待确认消息中的记录在空缓冲下也无法以当前预算入队.</summary>
/// <param name="estimatedBytes">单条记录的估算字节数.</param>
/// <param name="budgetBytes">检查时的缓冲字节预算.</param>
internal sealed class IngestRecordBudgetException(long estimatedBytes, long budgetBytes)
    : InvalidOperationException(Describe(estimatedBytes, budgetBytes))
{
    internal long RequiredBudgetBytes { get; } = estimatedBytes;

    internal static string Describe(long estimatedBytes, long budgetBytes) =>
        $"单条日志估算 {estimatedBytes} 字节超过当前接入缓冲预算 {budgetBytes} 字节";
}
