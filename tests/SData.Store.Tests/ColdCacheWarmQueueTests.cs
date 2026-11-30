using System.Collections.Concurrent;
using System.Reflection;
using Microsoft.Extensions.Logging.Abstractions;
using SData.Infra;
using SData.Infra.Configuration;
using SData.Settings.Services;
using SData.Store.Core;
using Xunit;

namespace SData.Store.Tests;

/// <summary>冷缓存预热队列的去重、丢弃和失败恢复.</summary>
[Collection("content-root-serial")]
public class ColdCacheWarmQueueTests
{
    [Fact]
    public async Task DuplicateRequestsLeaveRoomForOtherObjects()
    {
        var root = Directory.CreateTempSubdirectory("sdata-warm-queue-").FullName;
        var previousRoot = AppConst.ContentRoot;
        AppConst.ContentRoot = root;
        var store = new RecordingStore();
        using var cache = CreateCache(store);
        try
        {
            var first = Key(0);
            var second = Key(1);
            for (var i = 0; i < ColdCacheService.QueueCapacity * 3; i++)
            {
                cache.Warm(first);
            }

            cache.Warm(second);
            await cache.StartAsync(CancellationToken.None);
            await WaitForAsync(() => store.Attempts.ContainsKey(second));

            Assert.Equal(1, store.Attempts[first]);
            Assert.Equal(1, store.Attempts[second]);
        }
        finally
        {
            await cache.StopAsync(CancellationToken.None);
            AppConst.ContentRoot = previousRoot;
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task FailedAndFullQueueRequestsCanBeRetried()
    {
        var root = Directory.CreateTempSubdirectory("sdata-warm-retry-").FullName;
        var previousRoot = AppConst.ContentRoot;
        AppConst.ContentRoot = root;
        var first = Key(0);
        var store = new RecordingStore { FailFirstKey = first };
        using var cache = CreateCache(store);
        try
        {
            var overflow = Key(ColdCacheService.QueueCapacity);
            for (var i = 0; i < ColdCacheService.QueueCapacity; i++)
            {
                cache.Warm(Key(i));
            }

            cache.Warm(overflow);
            await cache.StartAsync(CancellationToken.None);
            await WaitForAsync(() => store.Attempts.ContainsKey(Key(ColdCacheService.QueueCapacity - 1)));
            Assert.False(store.Attempts.ContainsKey(overflow));

            cache.Warm(first);
            cache.Warm(overflow);
            await WaitForAsync(() => store.Attempts.ContainsKey(overflow));
            Assert.Equal(2, store.Attempts[first]);
            Assert.Equal(1, store.Attempts[overflow]);
        }
        finally
        {
            await cache.StopAsync(CancellationToken.None);
            AppConst.ContentRoot = previousRoot;
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task DisablingCacheDiscardsQueuedAndUnpublishedWarms()
    {
        var root = Directory.CreateTempSubdirectory("sdata-warm-disabled-").FullName;
        var previousRoot = AppConst.ContentRoot;
        AppConst.ContentRoot = root;
        var first = Key(0);
        var queued = Key(1);
        var options = new SystemOptions();
        var store = new RecordingStore { PauseFirstKey = first };
        using var cache = CreateCache(store, options);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        // 等待整批对象处理完成，再检查实际下载和落盘结果。
        // _pendingWarms 键类型随实现演进（string → CacheIdentity），反射读取 IsEmpty 不绑定具体键类型。
        var pending = typeof(ColdCacheService)
            .GetField("_pendingWarms", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(cache)!;
        bool PendingEmpty() => (bool)pending.GetType().GetProperty("IsEmpty")!.GetValue(pending)!;
        try
        {
            await cache.StartAsync(CancellationToken.None);
            cache.Warm(first);
            await store.DownloadStaged.Task.WaitAsync(timeout.Token);
            cache.Warm(queued);
            options.ColdCache.Enabled = false;
            store.FinishDownload.TrySetResult();
            await WaitForAsync(PendingEmpty);

            var cacheDirectory = Path.Combine(root, "data", "cache", "cold");
            Assert.Empty(Directory.EnumerateFiles(cacheDirectory, "*", SearchOption.AllDirectories));
            Assert.False(store.Attempts.ContainsKey(queued));
            Assert.Equal(1, store.Attempts[first]);

            options.ColdCache.Enabled = true;
            cache.Warm(first);
            cache.Warm(queued);
            await WaitForAsync(PendingEmpty);
            Assert.NotNull(cache.TryGetLocalPath(first));
            Assert.NotNull(cache.TryGetLocalPath(queued));
            Assert.Equal(2, store.Attempts[first]);
            Assert.Equal(1, store.Attempts[queued]);
        }
        finally
        {
            store.FinishDownload.TrySetResult();
            await cache.StopAsync(CancellationToken.None);
            AppConst.ContentRoot = previousRoot;
            Directory.Delete(root, recursive: true);
        }
    }

    private static ColdCacheService CreateCache(IObjectStore store, SystemOptions? options = null) =>
        new(SystemSettingsProvider.FileOnly(options ?? new SystemOptions()), new TuningState(), store, NullLogger<ColdCacheService>.Instance);

    private static string Key(int value) => $"s3://cold-bench/logs/example/{value}.parquet";

    private static async Task WaitForAsync(Func<bool> condition)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        while (!condition())
        {
            await Task.Delay(10, timeout.Token);
        }
    }

    private sealed class RecordingStore : IObjectStore
    {
        public ConcurrentDictionary<string, int> Attempts { get; } = new(StringComparer.Ordinal);
        public string? FailFirstKey { get; init; }
        public string? PauseFirstKey { get; init; }
        public TaskCompletionSource DownloadStaged { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource FinishDownload { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task<bool> ExistsAsync(string key, CancellationToken cancellationToken = default)
            => Task.FromResult(true);

        public async Task DownloadAsync(string objectKey, string localPath, CancellationToken cancellationToken = default)
        {
            var attempt = Attempts.AddOrUpdate(objectKey, 1, static (_, old) => old + 1);
            if (objectKey == FailFirstKey && attempt == 1)
            {
                throw new IOException("fixture download failure");
            }

            Directory.CreateDirectory(Path.GetDirectoryName(localPath)!);
            await File.WriteAllTextAsync(localPath, "fixture", cancellationToken);
            if (objectKey == PauseFirstKey && attempt == 1)
            {
                DownloadStaged.TrySetResult();
                await FinishDownload.Task.WaitAsync(cancellationToken);
            }
        }

        public Task DeleteAsync(string key, CancellationToken cancellationToken = default)
            => Task.CompletedTask;
    }
}
