using Microsoft.Extensions.Logging.Abstractions;
using SData.Infra.Services;
using SData.Store.Core;

namespace SData.Store.Tests;

internal sealed class StoreTestTuning : ITuningState
{
    public int EffectiveCores => 2;
    public long MemoryLimitBytes => 2L * 1024 * 1024 * 1024;
    public string DuckDbMemoryLimit { get; init; } = "1GB";
    public long DuckDbMemoryLimitBytes => MemoryLimitBytes / 2;
    public int DuckDbThreads => 2;
    public int DuckDbMaxConcurrentQueries { get; init; } = 2;
    public int AgentsGlobalConcurrency => 2;
    public int AgentsPerKeyConcurrency { get; init; } = 1;
    public long ColdCacheMaxBytes { get; set; } = 512 * 1024 * 1024;
    public long AlertMaxPendingDeliveries { get; init; } = 500;
    public long BufferByteBudgetCeilingBytes => BufferByteBudgetBytes;
    public int BufferCapacityCeiling => BufferCapacity;
    public int BufferCapacity { get; init; } = 100_000;
    public long BufferByteBudgetBytes { get; init; } = 256 * 1024 * 1024;
    public int BatchSize => 5000;
    public int FlushIntervalMs { get; init; } = 10;

    public TuningSnapshot Snapshot => new()
    {
        EffectiveCores = EffectiveCores,
        MemoryLimitBytes = MemoryLimitBytes,
        DuckDbMemoryLimit = DuckDbMemoryLimit,
        DuckDbThreads = DuckDbThreads,
        DuckDbMaxConcurrentQueries = DuckDbMaxConcurrentQueries,
        BufferCapacity = BufferCapacity,
        BufferCapacityBaseline = BufferCapacity,
        BufferByteBudgetBytes = BufferByteBudgetBytes,
        BufferByteBudgetBaselineBytes = BufferByteBudgetBytes,
        BufferByteBudgetCeilingBytes = BufferByteBudgetCeilingBytes,
        BatchSize = BatchSize,
        FlushIntervalMs = FlushIntervalMs,
        AgentsGlobalConcurrency = AgentsGlobalConcurrency,
        ColdCacheMaxBytes = ColdCacheMaxBytes,
    };

    public void ApplyBufferAdjustment(BufferAdjustment adjustment) => throw new NotSupportedException();

    public IngestWriterService CreateWriter(IngestBuffer buffer, DuckDbConnectionManager manager, IIdProvider? ids = null)
    {
        ids ??= new DefaultIdProvider(1);
        return new IngestWriterService(buffer, manager, this, new ResourceInterner(ids), ids, NullLogger<IngestWriterService>.Instance);
    }
}
