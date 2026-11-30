using System.Collections.Concurrent;
using DuckDB.NET.Data;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using SData.Database;
using SData.Database.Entities;
using SData.Infra;
using SData.Infra.Configuration;
using SData.Infra.Exceptions;
using SData.Infra.Services;
using SData.Settings;
using SData.Settings.Handlers;
using SData.Settings.Services;
using SData.Store;
using SData.Store.Core;
using SData.Store.QueryDsl;
using Xunit;

namespace SData.Store.Tests;

/// <summary>生产 SDK 的 S3 设置热切换与请求生命周期.</summary>
[Collection("content-root-serial")]
public sealed class S3ReadReloadTests
{
    private const string ObjectKey = "s3://fixture-bucket/logs/sample.parquet";

    [Fact]
    public async Task ColdQueryKeepsAppliedRouteThroughExecutionAndExcludesPreviousLedger()
    {
        await using var fixture = await Fixture.StartAsync();
        await fixture.VerifyColdQuerySwitchAsync();
    }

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
        var endpointKey = S3SecretBuilder.GetEndpointKey(fixture.Previous.Endpoint);
        await Assert.ThrowsAsync<BusinessException>(() => fixture.Store.DeleteAsync(ObjectKey, fixture.Token));
        await fixture.Store.DeleteArchivedAsync(ObjectKey, endpointKey, fixture.Token);
        Assert.Equal(1, fixture.Previous.DeleteCount);
        await fixture.SaveAsync(fixture.Replacement.Endpoint, "fixture-key");
        await Assert.ThrowsAsync<BusinessException>(() => fixture.Store.DeleteArchivedAsync(ObjectKey, endpointKey, fixture.Token));
        await fixture.SaveAsync(string.Empty, string.Empty);
        await Assert.ThrowsAsync<BusinessException>(() => fixture.Store.DeleteArchivedAsync(ObjectKey, endpointKey, fixture.Token));
        Assert.False(await fixture.Store.ExistsAsync(ObjectKey, fixture.Token));
        Assert.Equal(1, fixture.Previous.DeleteCount);
        Assert.Equal(0, fixture.Replacement.DeleteCount);
    }

    [Fact]
    public async Task RetentionKeepsLegacyLedgerAfterEndpointChangeAndRestart()
    {
        await using var fixture = await Fixture.StartAsync();
        var previousRoot = AppConst.ContentRoot;
        AppConst.ContentRoot = fixture.Root.FullName;
        try
        {
            await fixture.AddExpiredArchiveAsync(ObjectKey);
            await fixture.SaveAsync(fixture.Replacement.Endpoint, "fixture-key");

            await fixture.RunRetentionAfterRestartAsync();

            Assert.Equal(0, fixture.Previous.DeleteCount);
            Assert.Equal(0, fixture.Replacement.DeleteCount);
            Assert.Equal(new[] { ObjectKey }, await fixture.ReadArchiveKeysAsync());
        }
        finally
        {
            AppConst.ContentRoot = previousRoot;
        }
    }

    [Fact]
    public async Task RetentionDeletesOnlyObjectsAttributedToCurrentEndpoint()
    {
        const string previous = "s3://fixture-bucket/logs/previous.parquet";
        const string current = "s3://fixture-bucket/logs/current.parquet";
        await using var fixture = await Fixture.StartAsync();
        var previousRoot = AppConst.ContentRoot;
        AppConst.ContentRoot = fixture.Root.FullName;
        try
        {
            await fixture.AddExpiredArchiveAsync(previous, fixture.Previous.Endpoint);
            await fixture.AddExpiredArchiveAsync(current, fixture.Replacement.Endpoint);
            await fixture.SaveAsync(fixture.Replacement.Endpoint, "fixture-key");

            await fixture.RunRetentionAfterRestartAsync();

            Assert.Equal(0, fixture.Previous.DeleteCount);
            Assert.Equal(2, fixture.Replacement.DeleteCount);
            Assert.Equal(new[] { previous }, await fixture.ReadArchiveKeysAsync());
        }
        finally
        {
            AppConst.ContentRoot = previousRoot;
        }
    }

    [Fact]
    public async Task ArchiveChecksAppliedRouteBeforeUploadAndRecordsActualEndpoint()
    {
        await using var fixture = await Fixture.StartAsync();
        var previousRoot = AppConst.ContentRoot;
        AppConst.ContentRoot = fixture.Root.FullName;
        try
        {
            var rows = await fixture.ArchiveMetricAfterSwitchAsync();

            var remote = Assert.Single(rows, row => row.ObjectKey.StartsWith("s3://", StringComparison.Ordinal));
            Assert.Equal(S3SecretBuilder.GetEndpointKey(fixture.Replacement.Endpoint), remote.S3EndpointKey);
            Assert.Equal(1L, remote.RowCount);
            Assert.Null(Assert.Single(rows, row => !row.ObjectKey.StartsWith("s3://", StringComparison.Ordinal)).S3EndpointKey);
            Assert.Equal(0, fixture.Previous.ArchivedFiles);
            Assert.Equal(1, fixture.Replacement.ArchivedFiles);
        }
        finally
        {
            AppConst.ContentRoot = previousRoot;
        }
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

        public async Task AddExpiredArchiveAsync(string objectKey, string? endpoint = null)
        {
            using var scope = _services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<DatabaseContext>();
            db.ColdArchives.Add(new ColdArchiveEntity
            {
                Domain = "logs", Day = "20200101", ObjectKey = objectKey, RowCount = 1, ArchivedTime = DateTimeOffset.UtcNow,
                S3EndpointKey = S3SecretBuilder.GetEndpointKey(endpoint),
            });
            await db.SaveChangesAsync(Token);
        }

        public async Task<string[]> ReadArchiveKeysAsync()
        {
            using var scope = _services.CreateScope();
            return await scope.ServiceProvider.GetRequiredService<DatabaseContext>().ColdArchives
                .OrderBy(x => x.ObjectKey).Select(x => x.ObjectKey).ToArrayAsync(Token);
        }

        public async Task VerifyColdQuerySwitchAsync()
        {
            const string legacyKey = "s3://fixture-bucket/logs/legacy.parquet";
            var day = new DateTimeOffset(2020, 1, 1, 0, 0, 0, TimeSpan.Zero);
            var settings = _services.GetRequiredService<ISystemSettingsProvider>();
            var options = _services.GetRequiredService<SystemOptions>();
            await AddExpiredArchiveAsync(ObjectKey, Previous.Endpoint);
            await AddExpiredArchiveAsync(legacyKey);
            options.DuckDb.Path = Path.Combine(Root.FullName, "query.duckdb");
            await using var manager = new DuckDbConnectionManager(options, NullLogger<DuckDbConnectionManager>.Instance);
            await manager.InitializeAsync(Token);
            using var cache = CreateCache();
            var ledger = new ColdLedgerCache(_services.GetRequiredService<IServiceScopeFactory>(), NullLogger<ColdLedgerCache>.Instance);
            var resolver = new TableResolver(manager, ledger, cache, NullLogger<TableResolver>.Instance);

            var path = Path.Combine(Root.FullName, "marker.parquet").Replace("'", "''", StringComparison.Ordinal);
            await manager.ExecuteWriteAsync($"COPY (SELECT 'old-source' AS marker) TO '{path}' (FORMAT PARQUET)", cancellationToken: Token);
            var previousBytes = await File.ReadAllBytesAsync(Path.Combine(Root.FullName, "marker.parquet"), Token);
            await manager.ExecuteWriteAsync($"COPY (SELECT 'new-source' AS marker) TO '{path}' (FORMAT PARQUET)", cancellationToken: Token);
            var replacementBytes = await File.ReadAllBytesAsync(Path.Combine(Root.FullName, "marker.parquet"), Token);
            Previous.AddParquet(ObjectKey, previousBytes);
            Previous.AddParquet(legacyKey, previousBytes);
            Replacement.AddParquet(ObjectKey, replacementBytes);
            Replacement.AddParquet(legacyKey, replacementBytes);

            Task applying;
            using (await manager.ReadSourcesAsync(Token))
            {
                await SaveAsync(Replacement.Endpoint, "fixture-key");
                applying = manager.ApplyS3SecretAsync(settings.GetS3(), Token);
                Assert.False(applying.IsCompleted);
                var original = await resolver.ResolveAsync(DataDomain.Logs, day, day.AddDays(1), cancellationToken: Token);
                Assert.Contains(ObjectKey, original.ColdFiles);
                Assert.Equal("old-source", await ReadMarkerAsync(ObjectKey));
                Assert.Equal("old-source", await ReadMarkerAsync(legacyKey));
            }

            await applying;
            using (await manager.ReadSourcesAsync(Token))
            {
                var switched = await resolver.ResolveAsync(DataDomain.Logs, day, day.AddDays(1), cancellationToken: Token);
                Assert.Equal(legacyKey, Assert.Single(switched.ColdFiles));
                Assert.Empty(switched.ColdParquetGlobs);
                Assert.Equal("new-source", await ReadMarkerAsync(legacyKey));
            }

            await SaveAsync(string.Empty, string.Empty);
            await manager.ApplyS3SecretAsync(settings.GetS3(), Token);
            var disabled = await resolver.ResolveAsync(DataDomain.Logs, day, day.AddDays(1), cancellationToken: Token);
            Assert.Empty(disabled.ColdFiles);
            Assert.Empty(disabled.ColdParquetGlobs);

            Task<string> ReadMarkerAsync(string objectKey) => manager.QueryAsync(
                "SELECT marker FROM read_parquet($path)", [new DuckDBParameter("path", objectKey)],
                async reader =>
                {
                    Assert.True(await reader.ReadAsync(Token));
                    return reader.GetString(0);
                }, Token);
        }

        public async Task RunRetentionAfterRestartAsync()
        {
            var settings = _services.GetRequiredService<ISystemSettingsProvider>();
            var options = new SystemOptions { S3 = settings.GetS3() };
            options.DuckDb.Path = Path.Combine(Root.FullName, "retention.duckdb");
            // 此实例模拟 StoreInitializer 重启后按当前有效设置建立客户端。
            using var restartedStore = new S3ObjectStore(settings, NullLogger<S3ObjectStore>.Instance);
            var objects = new CompositeObjectStore(new LocalObjectStore(), restartedStore);
            using var cache = new ColdCacheService(settings, new TuningState(), objects, NullLogger<ColdCacheService>.Instance);
            await using var manager = new DuckDbConnectionManager(options, NullLogger<DuckDbConnectionManager>.Instance);
            await manager.InitializeAsync(Token);
            var bootstrapper = new DuckDbSchemaBootstrapper(manager, NullLogger<DuckDbSchemaBootstrapper>.Instance);
            await bootstrapper.ApplyAsync(Token);
            var factory = _services.GetRequiredService<IServiceScopeFactory>();
            var ledger = new ColdLedgerCache(factory, NullLogger<ColdLedgerCache>.Instance);
            using var retention = new RetentionService(manager, options, settings, objects, cache, ledger, factory, NullLogger<RetentionService>.Instance);
            await retention.RunOnceAsync(Token);
        }

        public async Task<ColdArchiveEntity[]> ArchiveMetricAfterSwitchAsync()
        {
            var settings = _services.GetRequiredService<ISystemSettingsProvider>();
            var options = _services.GetRequiredService<SystemOptions>();
            options.DuckDb.Path = Path.Combine(Root.FullName, "archive.duckdb");
            await using var manager = new DuckDbConnectionManager(options, NullLogger<DuckDbConnectionManager>.Instance);
            await manager.InitializeAsync(Token);
            var day = new DateTimeOffset(2020, 1, 1, 0, 0, 0, TimeSpan.Zero);
            await manager.EnsureDayTablesAsync(TimeTables.MetricsPrefix, [day], Token);
            await manager.ExecuteWriteAsync("INSERT INTO metrics_20200101 (name, ts, value, kind) VALUES ('fixture', TIMESTAMP '2020-01-01', 42, 'gauge')", cancellationToken: Token);
            var factory = _services.GetRequiredService<IServiceScopeFactory>();
            var ledger = new ColdLedgerCache(factory, NullLogger<ColdLedgerCache>.Instance);
            using var archive = new ArchiveService(manager, options, settings, ledger, factory, NullLogger<ArchiveService>.Instance);

            await SaveAsync(Replacement.Endpoint, "fixture-key");
            var failure = await Assert.ThrowsAsync<InvalidOperationException>(() => archive.RunOnceAsync(Token));
            Assert.Contains("S3 SECRET", failure.Message);
            Assert.Empty(await ReadArchiveKeysAsync());
            Assert.Equal(0, Previous.ArchivedFiles);
            Assert.Equal(0, Replacement.ArchivedFiles);

            await manager.ApplyS3SecretAsync(settings.GetS3(), Token);
            Replacement.HoldUpload = true;
            var archiveTask = Task.Run(() => archive.RunOnceAsync(Token), Token);
            Task applyNext = Task.CompletedTask;
            try
            {
                var first = await Task.WhenAny(archiveTask, Replacement.UploadStarted.Task).WaitAsync(Token);
                Assert.Same(Replacement.UploadStarted.Task, first);
                applyNext = manager.ApplyS3SecretAsync(options.S3, Token);
                Assert.False(applyNext.IsCompleted);
            }
            finally
            {
                Replacement.ReleaseUpload.TrySetResult();
                Assert.Equal(1, await archiveTask);
                await applyNext;
            }
            using var scope = _services.CreateScope();
            return await scope.ServiceProvider.GetRequiredService<DatabaseContext>().ColdArchives.ToArrayAsync(Token);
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
            options.Retention.Logs.HotDays = 1;
            options.Retention.Logs.ColdDays = 1;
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
        private readonly ConcurrentDictionary<string, byte[]> _objects = new(StringComparer.Ordinal);
        private readonly ConcurrentDictionary<string, byte[]> _uploadParts = new(StringComparer.Ordinal);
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
            _app.MapMethods("/fixture-bucket/{**file}", ["GET", "HEAD", "DELETE", "POST", "PUT"], async context =>
            {
                var key = context.Request.Path.Value!;
                if (HttpMethods.IsPost(context.Request.Method))
                {
                    context.Response.ContentType = "application/xml";
                    if (context.Request.Query.ContainsKey("uploads"))
                    {
                        await WaitForUploadReleaseAsync(context.RequestAborted);
                        var uploadId = Guid.NewGuid().ToString("N");
                        await context.Response.WriteAsync($"<InitiateMultipartUploadResult><UploadId>{uploadId}</UploadId></InitiateMultipartUploadResult>");
                    }
                    else
                    {
                        var uploadId = context.Request.Query["uploadId"].ToString();
                        if (!_uploadParts.TryRemove(uploadId, out var bytes))
                        {
                            context.Response.StatusCode = StatusCodes.Status404NotFound;
                            return;
                        }

                        _objects[key] = bytes;
                        await context.Response.WriteAsync("<CompleteMultipartUploadResult><ETag>fixture-etag</ETag></CompleteMultipartUploadResult>");
                    }

                    return;
                }

                if (HttpMethods.IsPut(context.Request.Method))
                {
                    await WaitForUploadReleaseAsync(context.RequestAborted);
                    using var bytes = new MemoryStream();
                    await context.Request.Body.CopyToAsync(bytes, context.RequestAborted);
                    if (context.Request.Query.TryGetValue("uploadId", out var uploadId))
                    {
                        _uploadParts[uploadId.ToString()] = bytes.ToArray();
                    }
                    else
                    {
                        _objects[key] = bytes.ToArray();
                    }

                    context.Response.Headers.ETag = "\"fixture-etag\"";
                    return;
                }

                if ((HttpMethods.IsHead(context.Request.Method) || HttpMethods.IsGet(context.Request.Method)) &&
                    _objects.TryGetValue(key, out var archived))
                {
                    await Results.File(archived, "application/octet-stream", enableRangeProcessing: true).ExecuteAsync(context);
                    return;
                }

                if (HttpMethods.IsHead(context.Request.Method))
                {
                    Interlocked.Increment(ref _heads);
                    if (context.Request.Headers.Authorization.ToString().Contains("Credential=rotated-key/", StringComparison.Ordinal))
                    {
                        Interlocked.Exchange(ref _rotatedKey, 1);
                    }

                    if (!key.EndsWith("/logs/sample.parquet", StringComparison.Ordinal))
                    {
                        context.Response.StatusCode = StatusCodes.Status404NotFound;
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
        public int ArchivedFiles => _objects.Count;
        public bool UsedRotatedKey => Volatile.Read(ref _rotatedKey) == 1;
        public bool HoldUpload { get; set; }
        public TaskCompletionSource UploadStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource ReleaseUpload { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task StartAsync(CancellationToken cancellationToken) => _app.StartAsync(cancellationToken);

        public void AddParquet(string objectKey, byte[] bytes) =>
            _objects[objectKey["s3:/".Length..]] = bytes;

        private async Task WaitForUploadReleaseAsync(CancellationToken cancellationToken)
        {
            if (HoldUpload)
            {
                UploadStarted.TrySetResult();
                await ReleaseUpload.Task.WaitAsync(cancellationToken);
            }
        }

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
