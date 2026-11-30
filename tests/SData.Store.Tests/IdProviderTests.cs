using SData.Infra.Services;
using Xunit;
using Yitter.IdGenerator;

namespace SData.Store.Tests;

/// <summary>同进程的雪花 WorkerId 隔离与序列复用.</summary>
public class IdProviderTests
{
    [Fact]
    public void GetLongId_PreservesWorkerIdAfterAnotherProviderIsCreated()
    {
        const ushort firstWorker = 17;
        const ushort secondWorker = 18;
        var first = new DefaultIdProvider(firstWorker);
        Assert.Equal(firstWorker, WorkerOf(first.GetLongId()));

        var second = new DefaultIdProvider(secondWorker);

        Assert.Equal(secondWorker, WorkerOf(second.GetLongId()));
        Assert.Equal(firstWorker, WorkerOf(first.GetLongId()));
    }

    [Fact]
    public void GetLongId_ConcurrentProvidersWithSameWorkerDoNotRepeatIds()
    {
        const ushort worker = 19;
        const int recordsPerProvider = 256;
        var ids = new long[recordsPerProvider * 8];
        Parallel.For(0, 8, providerIndex =>
        {
            var provider = new DefaultIdProvider(worker);
            for (var i = 0; i < recordsPerProvider; i++)
            {
                ids[(providerIndex * recordsPerProvider) + i] = provider.GetLongId();
            }
        });

        Assert.Equal(ids.Length, ids.Distinct().Count());
        Assert.All(ids, id => Assert.Equal(worker, WorkerOf(id)));
    }

    private static ushort WorkerOf(long id)
    {
        var options = new IdGeneratorOptions(0);
        return (ushort)((id >> options.SeqBitLength) & ((1 << options.WorkerIdBitLength) - 1));
    }
}
