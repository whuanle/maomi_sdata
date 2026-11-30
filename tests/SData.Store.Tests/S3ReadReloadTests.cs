using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using SData.Database;
using SData.Infra;
using SData.Infra.Configuration;
using SData.Infra.Exceptions;
using SData.Infra.Services;
using SData.Settings;
using SData.Settings.Handlers;
using SData.Settings.Services;
using SData.Store;
using SData.Store.Core;
using Xunit;

namespace SData.Store.Tests;

/// <summary>生产 SDK 的 S3 设置热切换与请求生命周期.</summary>
[Collection("content-root-serial")]
public sealed class S3ReadReloadTests
{
    private const string ObjectKey = "s3://fixture-bucket/logs/sample.parquet";

    [Fact]
    public async Task NextRequestsUseSavedEndpointWhilePreviousDownloadFinishes()
    {
        await using var fixture = await Fixture.StartAsync();
        var previousTarget = Path.Combine(fixture.Root.FullName, "previous.parquet");
        var inFlight = fixture.Store.DownloadAsync(ObjectKey, previousTarget, fixture.Token);
        try
        {
            await fixture.Previous.Started.Task.WaitAsync(fixture.Token);
            await fixture.SaveAsync(fixture.Replacement.Endpoint, "fixture-key");
            var nextTarget = Path.Combine(fixture.Root.FullName, "next.parquet");
            await fixture.Store.DownloadAsync(ObjectKey, nextTarget, fixture.Token);
            Assert.Equal("new-source", await File.ReadAllTextAsync(nextTarget, fixture.Token));
            Assert.True(await fixture.Store.ExistsAsync(ObjectKey, fixture.Token));
            Assert.Equal(1, fixture.Replacement.HeadCount);
        }
        finally
        {
            fixture.Previous.Release.TrySetResult();
            await inFlight;
        }

        Assert.Equal("old-source", await File.ReadAllTextAsync(previousTarget, fixture.Token));
        await fixture.SaveAsync(fixture.Replacement.Endpoint, "rotated-key");
        Assert.True(await fixture.Store.ExistsAsync(ObjectKey, fixture.Token));
        Assert.True(fixture.Replacement.UsedRotatedKey);
    }

    [Fact]
    public async Task RetentionRefusesToDeleteAfterEndpointChangeOrDisable()
    {
        await using var fixture = await Fixture.StartAsync();
        await fixture.Store.DeleteAsync(ObjectKey, fixture.Token);
        Assert.Equal(1, fixture.Previous.DeleteCount);
        await fixture.SaveAsync(fixture.Replacement.Endpoint, "fixture-key");
        await Assert.ThrowsAsync<BusinessException>(() => fixture.Store.DeleteAsync(ObjectKey, fixture.Token));
        await fixture.SaveAsync(string.Empty, string.Empty);
        await Assert.ThrowsAsync<BusinessException>(() => fixture.Store.DeleteAsync(ObjectKey, fixture.Token));
        Assert.False(await fixture.Store.ExistsAsync(ObjectKey, fixture.Token));
        Assert.Equal(1, fixture.Previous.DeleteCount);
        Assert.Equal(0, fixture.Replacement.DeleteCount);
    }

    [Fact]
    public async Task CacheDoesNotReadAnotherEndpointAfterSwitchOrRestart()
    {
        await using var fixture = await Fixture.StartAsync();
        fixture.Previous.Release.TrySetResult();
        var previousRoot = AppConst.ContentRoot;
        AppConst.ContentRoot = fixture.Root.FullName;
        using var cache = fixture.CreateCache();
        try
        {
            var legacyPath = ColdCacheService.GetCachePath(ObjectKey);
            Directory.CreateDirectory(Path.GetDirectoryName(legacyPath)!);
            File.WriteAllText(legacyPath, "unscoped-source");
            Assert.Null(cache.TryGetLocalPath(ObjectKey));

            await cache.StartAsync(fixture.Token);
            cache.Warm(ObjectKey);
            var fromPrevious = await WaitForPathAsync(cache, fixture.Token);
            Assert.Equal("old-source", await File.ReadAllTextAsync(fromPrevious, fixture.Token));
            await fixture.SaveAsync(fixture.Replacement.Endpoint, "fixture-key");

            using (var reopened = fixture.CreateCache())
            {
                Assert.Null(reopened.TryGetLocalPath(ObjectKey));
            }

            Assert.Null(cache.TryGetLocalPath(ObjectKey));
            cache.Warm(ObjectKey);
            var fromCurrent = await WaitForPathAsync(cache, fixture.Token);
            Assert.NotEqual(fromPrevious, fromCurrent);
            Assert.Equal("new-source", await File.ReadAllTextAsync(fromCurrent, fixture.Token));

            await fixture.SaveAsync(string.Empty, string.Empty);
            Assert.Null(cache.TryGetLocalPath(ObjectKey));
            await fixture.SaveAsync(fixture.Previous.Endpoint, "fixture-key");
            Assert.Equal(fromPrevious, cache.TryGetLocalPath(ObjectKey));
            Assert.Equal("unscoped-source", await File.ReadAllTextAsync(legacyPath, fixture.Token));
        }
        finally
        {
            await cache.StopAsync(CancellationToken.None);
            AppConst.ContentRoot = previousRoot;
        }
    }

    [Fact]
    public async Task InFlightCacheWarmCannotPublishUnderTheReplacementEndpoint()
    {
        await using var fixture = await Fixture.StartAsync();
        var previousRoot = AppConst.ContentRoot;
        AppConst.ContentRoot = fixture.Root.FullName;
        using var cache = fixture.CreateCache();
        try
        {
            await cache.StartAsync(fixture.Token);
            cache.Warm(ObjectKey);
            await fixture.Previous.Started.Task.WaitAsync(fixture.Token);
            cache.Warm("s3://fixture-bucket/logs/queued.parquet");
            await fixture.SaveAsync(fixture.Replacement.Endpoint, "fixture-key");
            cache.Warm(ObjectKey);
            fixture.Previous.Release.TrySetResult();

            var fromCurrent = await WaitForPathAsync(cache, fixture.Token);
            Assert.Equal("new-source", await File.ReadAllTextAsync(fromCurrent, fixture.Token));
            Assert.Equal(1, fixture.Replacement.GetCount);
            Assert.Equal(1, fixture.Previous.GetCount);
            using var reopened = fixture.CreateCache();
            Assert.Equal(fromCurrent, reopened.TryGetLocalPath(ObjectKey));
        }
        finally
        {
            fixture.Previous.Release.TrySetResult();
            await cache.StopAsync(CancellationToken.None);
            AppConst.ContentRoot = previousRoot;
        }
    }

    private static async Task<string> WaitForPathAsync(ColdCacheService cache, CancellationToken cancellationToken)
    {
        string? path;
        while ((path = cache.TryGetLocalPath(ObjectKey)) is null)
        {
            await Task.Delay(10, cancellationToken);
        }

        return path;
    }

    private sealed class Fixture : IAsyncDisposable
    {
        private readonly CancellationTokenSource _deadline = new(TimeSpan.FromSeconds(15));
        private ServiceProvider _services = null!;
        private SaveS3SettingsCommandHandler _handler = null!;

        public DirectoryInfo Root { get; } = Directory.CreateTempSubdirectory("sdata-s3-reload-");
        public EndpointServer Previous { get; } = new("old-source", blockFirstGet: true);
        public EndpointServer Replacement { get; } = new("new-source", blockFirstGet: false);
        public CancellationToken Token => _deadline.Token;
        public S3ObjectStore Store => _services.GetRequiredService<S3ObjectStore>();

        public ColdCacheService CreateCache() => new(_services.GetRequiredService<ISystemSettingsProvider>(), new TuningState(),
            new CompositeObjectStore(new LocalObjectStore(), Store), NullLogger<ColdCacheService>.Instance);

        public static async Task<Fixture> StartAsync()
        {
            var fixture = new Fixture();
            try
            {
                await fixture.Previous.StartAsync(fixture.Token);
                await fixture.Replacement.StartAsync(fixture.Token);
                fixture.Configure();
                return fixture;
            }
            catch
            {
                await fixture.DisposeAsync();
                throw;
            }
        }

        public async Task SaveAsync(string endpoint, string accessKey)
        {
            await _handler.Handle(new SaveS3SettingsCommand
            {
                Endpoint = endpoint, Bucket = "fixture-bucket", Prefix = string.Empty, AccessKey = accessKey, SecretKey = "fixture-secret",
            }, Token);
        }

        public async ValueTask DisposeAsync()
        {
            Previous.Release.TrySetResult();
            await Previous.DisposeAsync();
            await Replacement.DisposeAsync();
            if (_services != null)
            {
                await _services.DisposeAsync();
            }

            _deadline.Dispose();
            Root.Delete(recursive: true);
        }

        private void Configure()
        {
            var path = Path.Combine(Root.FullName, "settings.db");
            var options = new SystemOptions
            {
                S3 = new S3Options { Endpoint = Previous.Endpoint, Bucket = "fixture-bucket", AccessKey = "fixture-key", SecretKey = "fixture-secret" },
            };
            _services = new ServiceCollection().AddLogging().AddSingleton(options)
                .AddSingleton<IIdProvider>(new DefaultIdProvider(1))
                .AddDbContext<DatabaseContext>(builder => builder.UseSqlite($"Data Source={path};Pooling=False"))
                .AddSingleton<ISystemSettingsProvider, SystemSettingsProvider>()
                .AddSingleton<S3ObjectStore>()
                .BuildServiceProvider();
            using var scope = _services.CreateScope();
            scope.ServiceProvider.GetRequiredService<DatabaseContext>().Database.EnsureCreated();
            _handler = new SaveS3SettingsCommandHandler(_services.GetRequiredService<ISystemSettingsProvider>(), new AcceptingSecretManager());
        }
    }

    private sealed class EndpointServer : IAsyncDisposable
    {
        private readonly WebApplication _app;
        private int _gets;
        private int _heads;
        private int _deletes;
        private int _rotatedKey;

        public EndpointServer(string payload, bool blockFirstGet)
        {
            var builder = WebApplication.CreateSlimBuilder();
            builder.Logging.ClearProviders();
            builder.WebHost.UseUrls("http://127.0.0.1:0");
            _app = builder.Build();
            _app.MapMethods("/fixture-bucket/logs/{file}", ["GET", "HEAD", "DELETE"], async context =>
            {
                if (HttpMethods.IsHead(context.Request.Method))
                {
                    Interlocked.Increment(ref _heads);
                    if (context.Request.Headers.Authorization.ToString().Contains("Credential=rotated-key/", StringComparison.Ordinal))
                    {
                        Interlocked.Exchange(ref _rotatedKey, 1);
                    }

                    return;
                }

                if (HttpMethods.IsDelete(context.Request.Method))
                {
                    Interlocked.Increment(ref _deletes);
                    context.Response.StatusCode = StatusCodes.Status204NoContent;
                    return;
                }

                var request = Interlocked.Increment(ref _gets);
                if (blockFirstGet && request == 1)
                {
                    Started.TrySetResult();
                    await Release.Task.WaitAsync(context.RequestAborted);
                }

                await context.Response.WriteAsync(payload, context.RequestAborted);
            });
        }

        public string Endpoint => _app.Urls.Single();
        public int GetCount => Volatile.Read(ref _gets);
        public int HeadCount => Volatile.Read(ref _heads);
        public int DeleteCount => Volatile.Read(ref _deletes);
        public bool UsedRotatedKey => Volatile.Read(ref _rotatedKey) == 1;
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task StartAsync(CancellationToken cancellationToken) => _app.StartAsync(cancellationToken);

        public async ValueTask DisposeAsync()
        {
            await _app.StopAsync();
            await _app.DisposeAsync();
        }
    }

    private sealed class AcceptingSecretManager : IS3SecretManager
    {
        public Task ApplyS3SecretAsync(S3Options s3, CancellationToken cancellationToken) => Task.CompletedTask;
        public Task TestConnectionAsync(S3Options s3, CancellationToken cancellationToken) => throw new NotSupportedException();
    }
}
