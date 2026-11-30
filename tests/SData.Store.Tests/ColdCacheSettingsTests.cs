using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using SData.Database;
using SData.Infra;
using SData.Infra.Configuration;
using SData.Infra.Services;
using SData.Settings;
using SData.Settings.Services;
using SData.Store;
using SData.Store.Core;
using Xunit;

namespace SData.Store.Tests;

/// <summary>冷缓存开关在实际缓存入口的覆盖、热生效与分配回归.</summary>
[Collection("content-root-serial")]
public sealed class ColdCacheSettingsTests
{
    [Fact]
    public async Task RepeatedDisabledLookupsDoNotAllocateRuntimeSettings()
    {
        using var fixture = new CacheFixture();
        var settings = fixture.CreateSettings();
        await settings.SaveAsync(SettingKeys.Runtime, """{"coldCache":{"enabled":false}}""", CancellationToken.None);
        using var cache = fixture.CreateCache(settings);
        for (var index = 0; index < 256; index++)
        {
            _ = cache.TryGetLocalPath(CacheFixture.ObjectKey);
        }

        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var index = 0; index < 1_024; index++)
        {
            _ = cache.TryGetLocalPath(CacheFixture.ObjectKey);
        }

        Assert.InRange(GC.GetAllocatedBytesForCurrentThread() - before, 0, 4_096);
        Assert.Null(cache.TryGetLocalPath(CacheFixture.ObjectKey));
    }

    [Fact]
    public async Task CacheLookupsObserveSavesReloadsAndFileFallback()
    {
        using var fixture = new CacheFixture();
        var settings = fixture.CreateSettings();
        await fixture.WarmAsync(settings);
        using var cache = fixture.CreateCache(settings);
        Assert.NotNull(cache.TryGetLocalPath(CacheFixture.ObjectKey));

        await settings.SaveAsync(SettingKeys.Runtime, """{"ColdCache":{"Enabled":false}}""", CancellationToken.None);
        Assert.Null(cache.TryGetLocalPath(CacheFixture.ObjectKey));
        var restarted = fixture.CreateSettings();
        using var restartedCache = fixture.CreateCache(restarted);
        Assert.Null(restartedCache.TryGetLocalPath(CacheFixture.ObjectKey));

        using var stop = new CancellationTokenSource();
        var reader = Task.Run(async () =>
        {
            while (!stop.IsCancellationRequested)
            {
                _ = restartedCache.TryGetLocalPath(CacheFixture.ObjectKey);
                await Task.Yield();
            }
        });
        try
        {
            foreach (var enabled in new[] { true, false, true, false })
            {
                var json = JsonSerializer.Serialize(new { coldCache = new { enabled } });
                await restarted.SaveAsync(SettingKeys.Runtime, json, CancellationToken.None);
                Assert.Equal(enabled, restartedCache.TryGetLocalPath(CacheFixture.ObjectKey) is not null);
            }
        }
        finally
        {
            await stop.CancelAsync();
            await reader;
        }

        await restarted.SaveAsync(SettingKeys.Runtime, """{"coldCache":{"enabled":false},"auth":{"tokenExpireMinutes":"invalid"}}""", CancellationToken.None);
        Assert.NotNull(restartedCache.TryGetLocalPath(CacheFixture.ObjectKey));
        fixture.Options.ColdCache.Enabled = false;
        Assert.Null(restartedCache.TryGetLocalPath(CacheFixture.ObjectKey));
        await restarted.SaveAsync(SettingKeys.Runtime, "{}", CancellationToken.None);
        Assert.NotNull(restartedCache.TryGetLocalPath(CacheFixture.ObjectKey));
    }

    private sealed class CacheFixture : IDisposable
    {
        public const string ObjectKey = "data/cold/logs/fixture.parquet";

        private readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory("sdata-cold-setting-");
        private readonly string _previousRoot = AppConst.ContentRoot;
        private readonly ServiceProvider _services;

        public CacheFixture()
        {
            var database = Path.Combine(_directory.FullName, "test.db");
            _services = new ServiceCollection()
                .AddDbContext<DatabaseContext>(builder => builder.UseSqlite($"Data Source={database};Pooling=False"))
                .BuildServiceProvider();
            using var scope = _services.CreateScope();
            scope.ServiceProvider.GetRequiredService<DatabaseContext>().Database.EnsureCreated();

            var source = Path.Combine(_directory.FullName, ObjectKey);
            Directory.CreateDirectory(Path.GetDirectoryName(source)!);
            File.WriteAllText(source, "fixture");
            AppConst.ContentRoot = _directory.FullName;
        }

        public SystemOptions Options { get; } = new();

        public SystemSettingsProvider CreateSettings() => new(
            Options,
            _services.GetRequiredService<IServiceScopeFactory>(),
            new DefaultIdProvider(1),
            NullLogger<SystemSettingsProvider>.Instance);

        public ColdCacheService CreateCache(ISystemSettingsProvider settings) =>
            new(settings, new TuningState(), new LocalObjectStore(), NullLogger<ColdCacheService>.Instance);

        public async Task WarmAsync(ISystemSettingsProvider settings)
        {
            using var cache = CreateCache(settings);
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            await cache.StartAsync(timeout.Token);
            try
            {
                cache.Warm(ObjectKey);
                while (cache.TryGetLocalPath(ObjectKey) is null)
                {
                    await Task.Delay(10, timeout.Token);
                }
            }
            finally
            {
                await cache.StopAsync(CancellationToken.None);
            }
        }

        public void Dispose()
        {
            AppConst.ContentRoot = _previousRoot;
            _services.Dispose();
            _directory.Delete(recursive: true);
        }
    }
}
