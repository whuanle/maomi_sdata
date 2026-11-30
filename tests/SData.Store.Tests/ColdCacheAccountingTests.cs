using System.Reflection;
using Microsoft.Extensions.Logging.Abstractions;
using SData.Infra;
using SData.Infra.Configuration;
using SData.Settings.Services;
using SData.Store;
using SData.Store.Core;
using Xunit;

namespace SData.Store.Tests;

/// <summary>验证并发重建本地索引后的缓存容量.</summary>
[Collection("content-root-serial")]
public sealed class ColdCacheAccountingTests
{
    [Fact]
    public async Task ConcurrentDiskCacheHitsChargeEachObjectOnce()
    {
        const int readerCount = 8;
        const int fileCount = 64;
        const int fileSize = 4_096;
        var previousRoot = AppConst.ContentRoot;
        var temporary = Directory.CreateTempSubdirectory("sdata-cold-accounting-");
        AppConst.ContentRoot = temporary.FullName;
        try
        {
            var diskCache = temporary.CreateSubdirectory(Path.Combine("data", "cache", "cold", "logs"));
            var keys = Enumerable.Range(0, fileCount).Select(index => $"s3://fixture/logs/{index}.parquet").ToArray();
            for (var index = 0; index < fileCount; index++)
            {
                File.WriteAllBytes(Path.Combine(diskCache.FullName, $"{index}.parquet"), new byte[fileSize]);
            }

            var options = new SystemOptions();
            using var cache = new ColdCacheService(SystemSettingsProvider.FileOnly(options), new TuningState(), new LocalObjectStore(), NullLogger<ColdCacheService>.Instance);
            using var barrier = new Barrier(readerCount);
            var readers = Enumerable.Range(0, readerCount).Select(_ => Task.Factory.StartNew(() =>
            {
                var hits = 0;
                foreach (var key in keys)
                {
                    if (!barrier.SignalAndWait(TimeSpan.FromSeconds(10)))
                    {
                        throw new TimeoutException("Cold cache readers did not reach the barrier.");
                    }

                    if (cache.TryGetLocalPath(key) != null)
                    {
                        hits++;
                    }
                }

                return hits;
            }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default)).ToArray();
            Assert.All(await Task.WhenAll(readers), hits => Assert.Equal(fileCount, hits));

            var totalBytes = typeof(ColdCacheService).GetField("_totalBytes", BindingFlags.Instance | BindingFlags.NonPublic)!;
            Assert.Equal((long)fileCount * fileSize, (long)totalBytes.GetValue(cache)!);

            foreach (var key in keys)
            {
                cache.Invalidate(key);
            }

            Assert.Empty(diskCache.EnumerateFiles());
            Assert.Equal(0L, (long)totalBytes.GetValue(cache)!);
        }
        finally
        {
            AppConst.ContentRoot = previousRoot;
            temporary.Delete(recursive: true);
        }
    }
}
