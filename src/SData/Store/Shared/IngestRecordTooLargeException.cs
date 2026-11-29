using System.Diagnostics.CodeAnalysis;

namespace SData.Store;

/// <summary>记录的估算字节数超过本进程接入缓冲的预算硬上限.</summary>
[SuppressMessage("Design", "CA1032:Implement standard exception constructors",
    Justification = "Both byte counts are required to report the admission failure.")]
public sealed class IngestRecordTooLargeException : InvalidOperationException
{
    /// <summary>
    /// Initializes a new instance of the <see cref="IngestRecordTooLargeException"/> class.
    /// </summary>
    /// <param name="estimatedBytes">记录估算字节数.</param>
    /// <param name="ceilingBytes">预算硬上限.</param>
    public IngestRecordTooLargeException(long estimatedBytes, long ceilingBytes)
        : base($"记录估算 {estimatedBytes} B，超过接入缓冲预算硬上限 {ceilingBytes} B")
    {
        EstimatedBytes = estimatedBytes;
        CeilingBytes = ceilingBytes;
    }

    /// <summary>记录估算字节数.</summary>
    public long EstimatedBytes { get; }

    /// <summary>预算硬上限.</summary>
    public long CeilingBytes { get; }
}
