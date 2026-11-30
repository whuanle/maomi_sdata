using System.Reflection;
using Microsoft.Extensions.Logging.Abstractions;
using SData.Monitor;
using SData.Store;
using SData.Store.Models;
using Xunit;

namespace SData.Monitor.Tests;

public class AdaptiveMqBudgetTests
{
    [Fact]
    public async Task PendingRecord_GrowsAnEmptyBufferToItsEstimateOnTheSecondTick()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var probe = new Probe();
        var persisted = probe.Buffer.PersistLogsAsync([Log(384)], deadline.Token);
        Assert.Equal(0, probe.Buffer.GetStats().BufferedBytes);
        Assert.Equal(0, probe.Buffer.GetStats().Dropped["log"]);

        probe.Tick();
        Assert.Equal(256, probe.Tuning.BufferByteBudgetBytes);
        probe.Tick();
        Assert.Equal(384, probe.Tuning.BufferByteBudgetBytes);
        Assert.Equal(8, probe.Tuning.BufferCapacity);
        Assert.Equal(1_000, probe.Tuning.BatchSize);

        var item = await probe.Buffer.Reader.ReadAsync(deadline.Token);
        Assert.NotNull(item.Persisted);
        Assert.False(persisted.IsCompleted);
        item.Persisted.SetResult();
        await persisted;
    }

    [Fact]
    public async Task Growth_RespectsMemoryLimitAndChoosesTheSmallestEligibleDemand()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var probe = new Probe();
        probe.AllowBudget(350);
        var largest = probe.Buffer.PersistLogsAsync([Log(600)], deadline.Token);
        var smallest = probe.Buffer.PersistLogsAsync([Log(400)], deadline.Token);
        probe.Tick();
        probe.Tick();

        Assert.Equal(256, probe.Tuning.BufferByteBudgetBytes);
        Assert.False(smallest.IsCompleted);
        probe.AllowBudget(400);
        probe.Tick();
        Assert.Equal(400, probe.Tuning.BufferByteBudgetBytes);

        var item = await probe.Buffer.Reader.ReadAsync(deadline.Token);
        Assert.NotNull(item.Persisted);
        item.Persisted.SetResult();
        await smallest;
        Assert.False(largest.IsCompleted);
        await deadline.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => largest);
    }

    [Theory]
    [InlineData(false, 450)]
    [InlineData(true, 340)]
    public async Task CanceledWaiter_OnlyRemovesItsOwnDemand(bool sameSizeWaiter, int grownBudget)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var cancellation = new CancellationTokenSource();
        using var probe = new Probe();
        var canceled = probe.Buffer.PersistLogsAsync([Log(340)], cancellation.Token);
        var remaining = probe.Buffer.PersistLogsAsync([Log(sameSizeWaiter ? 340 : 450)], deadline.Token);
        await cancellation.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => canceled);

        probe.Tick();
        probe.Tick();
        Assert.Equal(grownBudget, probe.Tuning.BufferByteBudgetBytes);
        var item = await probe.Buffer.Reader.ReadAsync(deadline.Token);
        Assert.NotNull(item.Persisted);
        item.Persisted.SetResult();
        await remaining;
    }

    [Fact]
    public async Task TemporaryShortage_DoesNotGrowBelowTheHighWatermark()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var probe = new Probe();
        Assert.True(probe.Buffer.TryEnqueueLog(Log(100)));
        var pending = probe.Buffer.PersistLogsAsync([Log(200)], deadline.Token);

        probe.Tick();
        probe.Tick();
        Assert.Equal(256, probe.Tuning.BufferByteBudgetBytes);
        Assert.False(pending.IsCompleted);
        await deadline.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
    }

    [Fact]
    public void HighWatermark_KeepsTheExistingBudgetAndCapacityGrowth()
    {
        using var probe = new Probe();
        Assert.True(probe.Buffer.TryEnqueueLog(Log(230)));
        probe.Tick();
        probe.Tick();
        Assert.Equal(320, probe.Tuning.BufferByteBudgetBytes);
        Assert.Equal(10, probe.Tuning.BufferCapacity);
    }

    private static LogRecord Log(int bytes) => new() { Body = new string('x', bytes - 68) };

    private sealed class Probe : IResourceSnapshotProvider, IDisposable
    {
        private readonly AdaptiveTuningService _service;
        private readonly Action<DateTimeOffset> _tick;
        private DateTimeOffset _now;
        private readonly long _memoryLimit;

        public Probe()
        {
            Tuning.ApplyBufferAdjustment(new BufferAdjustment(8, 256, 1_000, 50, "test"));
            Buffer = new IngestBuffer(Tuning);
            _memoryLimit = Tuning.DuckDbMemoryLimitBytes * 2 + 100_000;
            AllowBudget(1_000);
            _service = new AdaptiveTuningService(Tuning, Buffer, this, NullLogger<AdaptiveTuningService>.Instance);
            // 直接驱动真实 Tick 决策，避免回归依赖墙钟等待 20 秒。
            _tick = typeof(AdaptiveTuningService).GetMethod("Tick", BindingFlags.Instance | BindingFlags.NonPublic)!
                .CreateDelegate<Action<DateTimeOffset>>(_service);
            _now = DateTimeOffset.UtcNow;
        }

        public TuningState Tuning { get; } = new();

        public IngestBuffer Buffer { get; }

        public ResourceSnapshot Latest { get; private set; } = new();

        public void AllowBudget(long bytes)
        {
            Latest = new ResourceSnapshot
            {
                ContainerMemoryLimitBytes = _memoryLimit,
                PrivateMemoryBytes = (long)(_memoryLimit * 0.85) - Tuning.DuckDbMemoryLimitBytes - bytes,
            };
        }

        public void Tick()
        {
            _now += TimeSpan.FromSeconds(10);
            _tick(_now);
        }

        public void Dispose() => _service.Dispose();
    }
}
