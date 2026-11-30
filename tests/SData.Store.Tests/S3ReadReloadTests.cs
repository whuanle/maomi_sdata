using System.Collections.Concurrent;
using System.Text.Json;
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
    public async Task ColdLedgerWindowHonorsUtcBoundsAndDomainPresence()
    {
        await using var fixture = await Fixture.StartAsync();
        await fixture.VerifyLedgerWindowAsync();
    }

    [Fact]
    public async Task PublishedFrozenBatchUsesVisibleLedgerOutsideQueryWindow()
    {
        await using var fixture = await Fixture.StartAsync();
        await fixture.VerifyFrozenArchiveVisibilityAsync();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task MissingLocalArchiveUsesItsS3Replica(bool hasEndpointKey)
    {
        await using var fixture = await Fixture.StartAsync();
        await fixture.VerifyMissingLocalArchiveAsync(hasEndpointKey);
    }

    [Theory]
    [InlineData(false, "20200101", 1)]
    [InlineData(true, "20200102", 1)]
    [InlineData(true, "20200101", 2)]
    public async Task MissingLocalArchiveRejectsUnmatchedS3Replica(bool currentEndpoint, string replicaDay, long replicaRows)
    {
        await using var fixture = await Fixture.StartAsync();
        await fixture.VerifyUnmatchedS3ReplicaAsync(currentEndpoint, replicaDay, replicaRows);
    }

    [Theory]
    [InlineData(200, true)]
    [InlineData(200, false)]
    [InlineData(403, false)]
    public async Task ConcurrentGlobQueriesShareProbeResult(int statusCode, bool hasFiles)
    {
        await using var fixture = await Fixture.StartAsync();
        await fixture.VerifyConcurrentGlobAsync(statusCode, hasFiles);
    }

    [Fact]
    public async Task CancellingGlobWaiterKeepsProbeAndSwitchRechecksEndpoint()
    {
        await using var fixture = await Fixture.StartAsync();
        await fixture.VerifyGlobWaiterAndEndpointSwitchAsync();
    }

    [Fact]
    public async Task CancellingProbeLeaderLetsWaitingQueryRetry()
    {
        await using var fixture = await Fixture.StartAsync();
        await fixture.VerifyCancelledGlobLeaderAsync();
    }

    [Fact]
    public async Task SaveCancelledWhileWaitingForQueriesKeepsPreviousSettings()
    {
        await using var fixture = await Fixture.StartAsync();
        await fixture.VerifyCancelledSaveAsync();
    }

    [Fact]
    public async Task ConcurrentSavesMergeMaskedSecretInAppliedOrder()
    {
        await using var fixture = await Fixture.StartAsync();
        await fixture.VerifyConcurrentSaveAsync();
    }

    [Fact]
    public async Task SaveCancelledAfterCommitStartsCompletesBothChanges()
    {
        await using var fixture = await Fixture.StartAsync();
        await fixture.VerifyInFlightCommitAsync();
    }

    [Fact]
    public async Task SQLiteWriteFailureRestoresPreviouslyAppliedSecret()
    {
        await using var fixture = await Fixture.StartAsync();
        await fixture.VerifyFailedPersistenceAsync();
    }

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
    public async Task PendingRetentionWaitsForTheOriginalS3EndpointAfterRestart()
    {
        await using var fixture = await Fixture.StartAsync();
        var previousRoot = AppConst.ContentRoot;
        AppConst.ContentRoot = fixture.Root.FullName;
        try
        {
            await fixture.AddExpiredArchiveAsync(ObjectKey, fixture.Previous.Endpoint);
            await fixture.MarkArchiveDeletePendingAsync(ObjectKey);
            await fixture.SaveAsync(fixture.Replacement.Endpoint, "fixture-key");
            await fixture.RunRetentionAfterRestartAsync();
            Assert.Equal(0, fixture.Replacement.DeleteCount);
            Assert.Equal(0, fixture.Previous.DeleteCount);
            Assert.Equal(ObjectKey, Assert.Single(await fixture.ReadArchiveKeysAsync()));

            await fixture.SaveAsync(fixture.Previous.Endpoint, "fixture-key");
            await fixture.RunRetentionAfterRestartAsync();
            Assert.Equal(2, fixture.Previous.DeleteCount);
            Assert.Equal(0, fixture.Replacement.DeleteCount);
            Assert.Empty(await fixture.ReadArchiveKeysAsync());
        }
        finally
        {
            AppConst.ContentRoot = previousRoot;
        }
    }

    [Fact]
    public async Task RetentionBoundsS3RequestsAndKeepsFailedGroupPending()
    {
        await using var fixture = await Fixture.StartAsync();
        var previousRoot = AppConst.ContentRoot;
        AppConst.ContentRoot = fixture.Root.FullName;
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            var keys = await fixture.SeedRetentionObjectsAsync(8);
            var admitted = new ConcurrentQueue<string>();
            var wave = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var inFlight = 0;
            var peak = 0;
            fixture.Previous.DeleteHandler = async (path, token) =>
            {
                admitted.Enqueue(path);
                var active = Interlocked.Increment(ref inFlight);
                var maximum = Volatile.Read(ref peak);
                while (active > maximum && Interlocked.CompareExchange(ref peak, active, maximum) != maximum)
                {
                    maximum = Volatile.Read(ref peak);
                }

                if (active == 4)
                {
                    wave.TrySetResult();
                }

                try
                {
                    await release.Task.WaitAsync(token);
                    return path.EndsWith("/retention-0.idx.parquet", StringComparison.Ordinal)
                        ? StatusCodes.Status403Forbidden : StatusCodes.Status204NoContent;
                }
                finally
                {
                    Interlocked.Decrement(ref inFlight);
                }
            };

            var retention = fixture.RunRetentionAfterRestartAsync();
            try
            {
                await wave.Task.WaitAsync(TimeSpan.FromSeconds(5), fixture.Token);
                Assert.Equal(keys, await fixture.ReadPendingArchiveKeysAsync());
            }
            finally
            {
                release.TrySetResult();
                await retention;
            }

            Assert.Equal(4, peak);
            var paths = admitted.ToArray();
            Assert.All(keys.Skip(1), key =>
            {
                var path = key["s3:/".Length..];
                var sidecar = path.Replace(".parquet", ".idx.parquet", StringComparison.Ordinal);
                Assert.Contains(sidecar, paths);
                Assert.Contains(path, paths);
                Assert.True(Array.IndexOf(paths, sidecar) < Array.IndexOf(paths, path));
            });
            Assert.DoesNotContain(keys[0]["s3:/".Length..], paths);
            Assert.Equal(keys[0], Assert.Single(await fixture.ReadPendingArchiveKeysAsync()));
            Assert.Equal(keys[0], Assert.Single(await fixture.ReadArchiveKeysAsync()));
            fixture.Previous.DeleteHandler = null;
            await fixture.RunRetentionAfterRestartAsync();
            Assert.Empty(await fixture.ReadArchiveKeysAsync());
        }
        finally
        {
            release.TrySetResult();
            AppConst.ContentRoot = previousRoot;
        }
    }

    [Fact]
    public async Task RetentionSwitchDuringParallelSidecarsDoesNotDeleteFromReplacementEndpoint()
    {
        await using var fixture = await Fixture.StartAsync();
        var previousRoot = AppConst.ContentRoot;
        AppConst.ContentRoot = fixture.Root.FullName;
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            var keys = await fixture.SeedRetentionObjectsAsync(8);
            var wave = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var started = 0;
            fixture.Previous.DeleteHandler = async (_, token) =>
            {
                if (Interlocked.Increment(ref started) == 4)
                {
                    wave.TrySetResult();
                }

                await release.Task.WaitAsync(token);
                return StatusCodes.Status204NoContent;
            };

            var retention = fixture.RunRetentionAfterRestartAsync();
            try
            {
                await wave.Task.WaitAsync(TimeSpan.FromSeconds(5), fixture.Token);
                await fixture.SaveAsync(fixture.Replacement.Endpoint, "fixture-key");
            }
            finally
            {
                release.TrySetResult();
                await retention;
            }

            Assert.Equal(4, fixture.Previous.DeleteCount);
            Assert.Equal(0, fixture.Replacement.DeleteCount);
            Assert.Equal(keys, await fixture.ReadPendingArchiveKeysAsync());
            fixture.Previous.DeleteHandler = null;
            await fixture.SaveAsync(fixture.Previous.Endpoint, "fixture-key");
            await fixture.RunRetentionAfterRestartAsync();
            Assert.Empty(await fixture.ReadArchiveKeysAsync());
        }
        finally
        {
            release.TrySetResult();
            AppConst.ContentRoot = previousRoot;
        }
    }

    [Fact]
    public async Task RetentionCancellationCommitsCompletedS3GroupAndRestartsTheRemainder()
    {
        await using var fixture = await Fixture.StartAsync();
        var previousRoot = AppConst.ContentRoot;
        AppConst.ContentRoot = fixture.Root.FullName;
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            var keys = await fixture.SeedRetentionObjectsAsync(8);
            using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(fixture.Token);
            var wave = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            string? completedGroup = null;
            var blocked = 0;
            fixture.Previous.DeleteHandler = async (path, token) =>
            {
                var group = path.Replace(".idx.parquet", ".parquet", StringComparison.Ordinal);
                Interlocked.CompareExchange(ref completedGroup, group, null);
                if (group == Volatile.Read(ref completedGroup))
                {
                    return StatusCodes.Status204NoContent;
                }

                // 第四个阻塞请求只能在首个对象（索引及主件）完成后被调度。
                if (Interlocked.Increment(ref blocked) == 4)
                {
                    wave.TrySetResult();
                }

                await release.Task.WaitAsync(token);
                return StatusCodes.Status204NoContent;
            };

            var retention = fixture.RunRetentionAfterRestartAsync(cancellation.Token);
            try
            {
                await wave.Task.WaitAsync(TimeSpan.FromSeconds(5), fixture.Token);
                await cancellation.CancelAsync();
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => retention);
            }
            finally
            {
                release.TrySetResult();
                if (!retention.IsCompleted)
                {
                    await cancellation.CancelAsync();
                    await Assert.ThrowsAnyAsync<OperationCanceledException>(() => retention);
                }
            }

            var remaining = keys.Where(key => key["s3:/".Length..] != completedGroup).ToArray();
            Assert.Equal(keys.Length - 1, remaining.Length);
            Assert.Equal(remaining, await fixture.ReadPendingArchiveKeysAsync());
            Assert.Equal(remaining, await fixture.ReadArchiveKeysAsync());
            fixture.Previous.DeleteHandler = null;
            await fixture.RunRetentionAfterRestartAsync();
            Assert.Empty(await fixture.ReadArchiveKeysAsync());
        }
        finally
        {
            release.TrySetResult();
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

        public async Task AddExpiredArchiveAsync(string objectKey, string? endpoint = null, string day = "20200101", long rowCount = 1)
        {
            using var scope = _services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<DatabaseContext>();
            db.ColdArchives.Add(new ColdArchiveEntity
            {
                Domain = "logs", Day = day, ObjectKey = objectKey, RowCount = rowCount, ArchivedTime = DateTimeOffset.UtcNow,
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

        public async Task<string[]> SeedRetentionObjectsAsync(int count)
        {
            var keys = Enumerable.Range(0, count).Select(i => $"s3://fixture-bucket/logs/retention-{i}.parquet").ToArray();
            foreach (var key in keys)
            {
                await AddExpiredArchiveAsync(key, Previous.Endpoint);
            }

            return keys;
        }

        public async Task<string[]> ReadPendingArchiveKeysAsync()
        {
            using var scope = _services.CreateScope();
            return await scope.ServiceProvider.GetRequiredService<DatabaseContext>().ColdArchives
                .Where(x => x.DeletePending).OrderBy(x => x.ObjectKey).Select(x => x.ObjectKey).ToArrayAsync(Token);
        }

        public async Task VerifyLedgerWindowAsync()
        {
            const string previous = "data/cold/logs/20200101.parquet";
            const string current = "data/cold/logs/20200102.parquet";
            const string next = "data/cold/logs/20200103.parquet";
            // 乱序写入，读取仍按 UTC 日期取窗。
            await AddExpiredArchiveAsync(next, day: "20200103");
            await AddExpiredArchiveAsync(previous);
            await AddExpiredArchiveAsync(current, day: "20200102");

            await using var manager = CreateSettingsManager();
            await manager.InitializeAsync(Token);
            using var cache = CreateCache();
            var ledger = CreateLedger();
            var resolver = CreateResolver(manager, cache, ledger);
            var midnight = new DateTimeOffset(2020, 1, 2, 8, 0, 0, TimeSpan.FromHours(8));

            Assert.Equal(["20200101.parquet", "20200102.parquet"],
                (await ResolveAsync(midnight.AddMinutes(-15), midnight.AddMinutes(15))).ColdFiles.Select(Path.GetFileName));
            Assert.Equal("20200101.parquet",
                Path.GetFileName(Assert.Single((await ResolveAsync(midnight.AddMinutes(-15), midnight)).ColdFiles)));
            Assert.Equal("20200102.parquet",
                Path.GetFileName(Assert.Single((await ResolveAsync(midnight, midnight.AddDays(1))).ColdFiles)));

            var outside = await ResolveAsync(midnight.AddDays(8), midnight.AddDays(9));
            Assert.Empty(outside.ColdFiles);
            Assert.Empty(outside.ColdParquetGlobs);

            using (await manager.ChangeSourcesAsync(Token))
            {
                ledger.Suppress([previous, current, next]);
            }

            var suppressed = await ResolveAsync(midnight, midnight.AddDays(1));
            Assert.Empty(suppressed.ColdFiles);
            Assert.Empty(suppressed.ColdParquetGlobs);
            Assert.Equal(0, Previous.ListCount);

            async Task<ResolvedTables> ResolveAsync(DateTimeOffset from, DateTimeOffset to)
            {
                using var source = await manager.ReadSourcesAsync(Token);
                return await resolver.ResolveAsync(DataDomain.Logs, from, to, cancellationToken: Token);
            }
        }

        public async Task VerifyFrozenArchiveVisibilityAsync()
        {
            await using var manager = CreateSettingsManager();
            await manager.InitializeAsync(Token);
            using var cache = CreateCache();
            var day = new DateTimeOffset(2020, 1, 1, 0, 0, 0, TimeSpan.Zero);
            await manager.EnsureDayTablesAsync(TimeTables.LogsPrefix, [day], Token);
            var frozen = await manager.FreezeDayAsync(TimeTables.LogsPrefix, day, Token);
            Assert.NotNull(frozen);
            var id = TimeTables.ArchiveId(frozen);
            var first = $"data/cold/logs/{id}/imported/20200102.parquet";
            var second = $"data/cold/logs/{id}/20200103.parquet";
            await AddExpiredArchiveAsync(first, day: "20200102", rowCount: 0);
            await AddExpiredArchiveAsync(second, day: "20200103", rowCount: 0);
            var ledger = CreateLedger();
            var resolver = CreateResolver(manager, cache, ledger);

            using (await manager.ChangeSourcesAsync(Token))
            {
                ledger.Suppress([first, second]);
            }
            Assert.Contains(frozen, (await ResolveAsync()).LocalTables);

            using (await manager.ChangeSourcesAsync(Token))
            {
                ledger.Restore(first);
            }
            var published = await ResolveAsync();
            Assert.DoesNotContain(frozen, published.LocalTables);
            Assert.Empty(published.ColdFiles);
            Assert.Empty(published.ColdParquetGlobs);

            async Task<ResolvedTables> ResolveAsync()
            {
                using var source = await manager.ReadSourcesAsync(Token);
                return await resolver.ResolveAsync(DataDomain.Logs, day, day.AddDays(1), cancellationToken: Token);
            }
        }

        public async Task VerifyMissingLocalArchiveAsync(bool hasEndpointKey)
        {
            // 两个副本都属于同一个归档批次。
            var suffix = $"logs/{Guid.NewGuid():N}/20200101.parquet";
            var localKey = "data/cold/" + suffix;
            var localPath = Path.Combine(Root.FullName, localKey);
            var s3Key = "s3://fixture-bucket/archive/" + suffix;
            await AddExpiredArchiveAsync(localKey);
            await AddExpiredArchiveAsync(s3Key, hasEndpointKey ? Previous.Endpoint : null);

            var originalRoot = AppConst.ContentRoot;
            AppConst.ContentRoot = Root.FullName;
            try
            {
                await using var manager = CreateSettingsManager();
                await manager.InitializeAsync(Token);
                using var cache = CreateCache();
                var resolver = CreateResolver(manager, cache);
                var localBytes = await CreateMarkerAsync(manager, "local");
                Previous.AddParquet(s3Key, await CreateMarkerAsync(manager, "replica"));
                Directory.CreateDirectory(Path.GetDirectoryName(localPath)!);
                await File.WriteAllBytesAsync(localPath, localBytes, Token);

                var day = new DateTimeOffset(2020, 1, 1, 0, 0, 0, TimeSpan.Zero);
                using var lease = await manager.ReadSourcesAsync(Token);
                var original = await resolver.ResolveAsync(DataDomain.Logs, day, day.AddDays(1), cancellationToken: Token);
                Assert.Equal(localPath, Assert.Single(original.ColdFiles));
                Assert.Equal("local", await ReadMarkerAsync(manager, localPath));
                Assert.Equal(0, Previous.ParquetRequests);

                File.Delete(localPath);
                var fallback = await resolver.ResolveAsync(DataDomain.Logs, day, day.AddDays(1), cancellationToken: Token);
                var replica = Assert.Single(fallback.ColdFiles);
                Assert.Equal(s3Key, replica);
                Assert.Empty(fallback.ColdParquetGlobs);
                Assert.Equal("replica", await ReadMarkerAsync(manager, replica));
                Assert.True(Previous.ParquetRequests > 0);

                var requests = Previous.ParquetRequests;
                await File.WriteAllBytesAsync(localPath, localBytes, Token);
                var restored = await resolver.ResolveAsync(DataDomain.Logs, day, day.AddDays(1), cancellationToken: Token);
                Assert.Equal(localPath, Assert.Single(restored.ColdFiles));
                Assert.Equal("local", await ReadMarkerAsync(manager, localPath));
                Assert.Equal(requests, Previous.ParquetRequests);
            }
            finally
            {
                AppConst.ContentRoot = originalRoot;
            }
        }

        public async Task VerifyUnmatchedS3ReplicaAsync(bool currentEndpoint, string replicaDay, long replicaRows)
        {
            var suffix = $"logs/{Guid.NewGuid():N}/20200101.parquet";
            var localKey = "data/cold/" + suffix;
            var s3Key = "s3://fixture-bucket/archive/" + suffix;
            await AddExpiredArchiveAsync(localKey);
            await AddExpiredArchiveAsync(s3Key, currentEndpoint ? Previous.Endpoint : Replacement.Endpoint, replicaDay, replicaRows);

            await using var manager = CreateSettingsManager();
            await manager.InitializeAsync(Token);
            using var cache = CreateCache();
            var resolver = CreateResolver(manager, cache);
            var day = new DateTimeOffset(2020, 1, 1, 0, 0, 0, TimeSpan.Zero);
            using var lease = await manager.ReadSourcesAsync(Token);
            var result = await resolver.ResolveAsync(DataDomain.Logs, day, day.AddDays(2), cancellationToken: Token);
            Assert.Equal(Path.Combine(AppConst.GetPath(), localKey), Assert.Single(result.ColdFiles));
            Assert.Empty(result.ColdParquetGlobs);
        }

        public async Task VerifyConcurrentGlobAsync(int statusCode, bool hasFiles)
        {
            await using var manager = CreateSettingsManager();
            await manager.InitializeAsync(Token, threads: 2, maxConcurrentQueries: 8);
            using var cache = CreateCache();
            var resolver = CreateResolver(manager, cache);
            Previous.ListStatusCode = statusCode;
            Previous.ListHasFiles = hasFiles;
            Previous.HoldListings = true;

            var leader = Task.Run(() => ResolveGlobAsync(manager, resolver, Token), Token);
            Task<ResolvedTables>[] followers = [];
            try
            {
                await Previous.ListStarted.Task.WaitAsync(Token);
                followers = Enumerable.Range(0, 7)
                    .Select(_ => Task.Run(() => ResolveGlobAsync(manager, resolver, Token), Token))
                    .ToArray();
                await Task.WhenAny(Previous.ParallelListStarted.Task, Task.Delay(350, Token));
            }
            finally
            {
                Previous.ReleaseList.TrySetResult();
            }

            var results = await Task.WhenAll(followers.Prepend(leader));
            Assert.All(results, tables => Assert.Equal(hasFiles, tables.ColdParquetGlobs.Count == 1));
            Assert.Equal(hasFiles, (await ResolveGlobAsync(manager, resolver, Token)).ColdParquetGlobs.Count == 1);
            Assert.Equal(1, Previous.ListCount);
        }

        public async Task VerifyGlobWaiterAndEndpointSwitchAsync()
        {
            await using var manager = CreateSettingsManager();
            await manager.InitializeAsync(Token, threads: 2, maxConcurrentQueries: 1);
            using var cache = CreateCache();
            var resolver = CreateResolver(manager, cache);
            Previous.HoldListings = true;
            var leader = Task.Run(() => ResolveGlobAsync(manager, resolver, Token), Token);
            try
            {
                await Previous.ListStarted.Task.WaitAsync(Token);
                using var waiterCancellation = CancellationTokenSource.CreateLinkedTokenSource(Token);
                var waiting = ResolveGlobAsync(manager, resolver, waiterCancellation.Token);
                Assert.False(waiting.IsCompleted);
                waiterCancellation.Cancel();
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiting);
                Assert.False(leader.IsCompleted);
            }
            finally
            {
                Previous.ReleaseList.TrySetResult();
            }

            Assert.Single((await leader).ColdParquetGlobs);
            Assert.Single((await ResolveGlobAsync(manager, resolver, Token)).ColdParquetGlobs);
            Assert.Equal(1, Previous.ListCount);

            var settings = _services.GetRequiredService<ISystemSettingsProvider>();
            var handler = new SaveS3SettingsCommandHandler(settings, new S3SecretManager(manager, NullLogger<S3SecretManager>.Instance));
            Replacement.ListHasFiles = false;
            await handler.Handle(CreateSaveCommand(Replacement.Endpoint), Token);
            Assert.Empty((await ResolveGlobAsync(manager, resolver, Token)).ColdParquetGlobs);
            Assert.Equal(1, Replacement.ListCount);
            Assert.Equal(1, Previous.ListCount);

            await handler.Handle(CreateSaveCommand(Previous.Endpoint), Token);
            Assert.Single((await ResolveGlobAsync(manager, resolver, Token)).ColdParquetGlobs);
            Assert.Equal(2, Previous.ListCount);
        }

        public async Task VerifyCancelledGlobLeaderAsync()
        {
            await using var manager = CreateSettingsManager();
            await manager.InitializeAsync(Token, threads: 2, maxConcurrentQueries: 1);
            using var cache = CreateCache();
            var resolver = CreateResolver(manager, cache);

            Task<ResolvedTables> waiting;
            using (await manager.LockQueryAsync(Token))
            using (var leaderCancellation = CancellationTokenSource.CreateLinkedTokenSource(Token))
            {
                var leader = ResolveGlobAsync(manager, resolver, leaderCancellation.Token);
                waiting = ResolveGlobAsync(manager, resolver, Token);
                Assert.False(leader.IsCompleted);
                Assert.False(waiting.IsCompleted);
                leaderCancellation.Cancel();
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => leader);
                Assert.Equal(0, Previous.ListCount);
            }

            Assert.Single((await waiting).ColdParquetGlobs);
            Assert.Single((await ResolveGlobAsync(manager, resolver, Token)).ColdParquetGlobs);
            Assert.Equal(1, Previous.ListCount);
        }

        private ColdLedgerCache CreateLedger()
            => new(_services.GetRequiredService<IServiceScopeFactory>(), NullLogger<ColdLedgerCache>.Instance);

        private TableResolver CreateResolver(DuckDbConnectionManager manager, ColdCacheService cache, ColdLedgerCache? ledger = null)
            => new(manager, ledger ?? CreateLedger(), cache, NullLogger<TableResolver>.Instance);

        private static async Task<ResolvedTables> ResolveGlobAsync(DuckDbConnectionManager manager, TableResolver resolver, CancellationToken token)
        {
            var day = new DateTimeOffset(2020, 1, 1, 0, 0, 0, TimeSpan.Zero);
            using var lease = await manager.ReadSourcesAsync(token);
            return await resolver.ResolveAsync(DataDomain.Logs, day, day.AddDays(1), cancellationToken: token);
        }

        public async Task VerifyCancelledSaveAsync()
        {
            await SaveAsync(Previous.Endpoint, "fixture-key");
            var settings = _services.GetRequiredService<ISystemSettingsProvider>();
            var options = _services.GetRequiredService<SystemOptions>();
            options.DuckDb.Path = Path.Combine(Root.FullName, "save-cancellation.duckdb");
            await using var manager = new DuckDbConnectionManager(options, NullLogger<DuckDbConnectionManager>.Instance);
            await manager.InitializeAsync(Token);
            var handler = new SaveS3SettingsCommandHandler(settings, new S3SecretManager(manager, NullLogger<S3SecretManager>.Instance));
            using var request = CancellationTokenSource.CreateLinkedTokenSource(Token);
            using (await manager.ReadSourcesAsync(Token))
            {
                var saving = handler.Handle(new SaveS3SettingsCommand
                {
                    Endpoint = Replacement.Endpoint, Bucket = "fixture-bucket", AccessKey = "fixture-key", SecretKey = "fixture-secret",
                }, request.Token).AsTask();
                Assert.False(saving.IsCompleted);
                request.Cancel();
                await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await saving);
            }

            Assert.Equal(Previous.Endpoint, settings.GetS3().Endpoint);
            using var scope = _services.CreateScope();
            var stored = await scope.ServiceProvider.GetRequiredService<DatabaseContext>().Settings.SingleAsync(Token);
            Assert.Contains(Previous.Endpoint, stored.Value, StringComparison.Ordinal);
            Assert.Equal(Previous.Endpoint, manager.AppliedS3Route?.Endpoint);
        }

        public async Task VerifyConcurrentSaveAsync()
        {
            var settings = _services.GetRequiredService<ISystemSettingsProvider>();
            await using var manager = CreateSettingsManager();
            await manager.InitializeAsync(Token);
            var handler = new SaveS3SettingsCommandHandler(settings, new S3SecretManager(manager, NullLogger<S3SecretManager>.Instance));
            Task<S3SettingsModel> first;
            Task<S3SettingsModel> second;
            var firstCommand = CreateSaveCommand(Replacement.Endpoint);
            firstCommand.SecretKey = "rotated-fixture-secret";
            var secondCommand = CreateSaveCommand(Previous.Endpoint);
            secondCommand.SecretKey = S3SettingsModel.SecretMask;
            using (await manager.ReadSourcesAsync(Token))
            {
                first = handler.Handle(firstCommand, Token).AsTask();
                second = handler.Handle(secondCommand, Token).AsTask();
                Assert.False(first.IsCompleted);
                Assert.False(second.IsCompleted);
                Assert.Equal(Previous.Endpoint, settings.GetS3().Endpoint);
            }

            await Task.WhenAll(first, second);
            Assert.Equal(Replacement.Endpoint, (await first).Endpoint);
            Assert.Equal(Previous.Endpoint, (await second).Endpoint);
            Assert.Equal(Previous.Endpoint, manager.AppliedS3Route?.Endpoint);
            Assert.Equal(firstCommand.SecretKey, settings.GetS3().SecretKey);

            // 保存相同配置不等待冷查询结束，也不使查询结果缓存失效。
            var generation = manager.S3SourceGeneration;
            using (await manager.ReadSourcesAsync(Token))
            {
                await handler.Handle(secondCommand, Token);
                Assert.Equal(generation, manager.S3SourceGeneration);
            }
        }

        public async Task VerifyInFlightCommitAsync()
        {
            var settings = _services.GetRequiredService<ISystemSettingsProvider>();
            await using var manager = CreateSettingsManager();
            await manager.InitializeAsync(Token);
            var secrets = new S3SecretManager(manager, NullLogger<S3SecretManager>.Instance);
            using var request = CancellationTokenSource.CreateLinkedTokenSource(Token);
            var enteredCommit = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var releaseCommit = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var next = settings.GetS3();
            var saving = secrets.SaveAndApplyS3SecretAsync(
                () => new S3Options { Endpoint = Replacement.Endpoint, Bucket = next.Bucket, AccessKey = next.AccessKey, SecretKey = next.SecretKey },
                async s3 =>
                {
                    enteredCommit.SetResult();
                    await releaseCommit.Task.WaitAsync(Token);
                    await settings.SaveAsync(SettingKeys.S3, JsonSerializer.Serialize(s3), CancellationToken.None);
                },
                request.Token);

            try
            {
                await enteredCommit.Task.WaitAsync(Token);
                request.Cancel();
                Assert.False(saving.IsCompleted);
                Assert.Equal(Previous.Endpoint, settings.GetS3().Endpoint);
            }
            finally
            {
                releaseCommit.TrySetResult();
            }

            Assert.Equal(Replacement.Endpoint, (await saving).Endpoint);
            Assert.Equal(Replacement.Endpoint, settings.GetS3().Endpoint);
            Assert.Equal(Replacement.Endpoint, manager.AppliedS3Route?.Endpoint);
        }

        public async Task VerifyFailedPersistenceAsync()
        {
            await SaveAsync(Previous.Endpoint, "fixture-key");
            var settings = _services.GetRequiredService<ISystemSettingsProvider>();
            await using var manager = CreateSettingsManager();
            await manager.InitializeAsync(Token);
            var handler = new SaveS3SettingsCommandHandler(settings, new S3SecretManager(manager, NullLogger<S3SecretManager>.Instance));
            var previousBytes = await CreateMarkerAsync(manager, "old-source");
            var replacementBytes = await CreateMarkerAsync(manager, "new-source");
            Previous.AddParquet(ObjectKey, previousBytes);
            Replacement.AddParquet(ObjectKey, replacementBytes);

            using var scope = _services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<DatabaseContext>();
            await db.Database.ExecuteSqlRawAsync(
                "CREATE TRIGGER deny_settings_update BEFORE UPDATE ON setting BEGIN SELECT RAISE(ABORT, 'test write failure'); END", Token);
            await Assert.ThrowsAsync<DbUpdateException>(async () => await handler.Handle(CreateSaveCommand(Replacement.Endpoint), Token));

            Assert.Equal(Previous.Endpoint, settings.GetS3().Endpoint);
            Assert.Equal(Previous.Endpoint, manager.AppliedS3Route?.Endpoint);
            Assert.Equal("old-source", await ReadMarkerAsync(manager, ObjectKey));
            var downloaded = Path.Combine(Root.FullName, "after-failure.parquet");
            await Store.DownloadAsync(ObjectKey, downloaded, Token);
            Assert.Equal("old-source", await ReadMarkerAsync(manager, downloaded));

            await db.Database.ExecuteSqlRawAsync("DROP TRIGGER deny_settings_update", Token);
            await handler.Handle(CreateSaveCommand(Replacement.Endpoint), Token);
            Assert.Equal("new-source", await ReadMarkerAsync(manager, ObjectKey));
        }

        private DuckDbConnectionManager CreateSettingsManager()
        {
            var options = _services.GetRequiredService<SystemOptions>();
            options.DuckDb.Path = Path.Combine(Root.FullName, "save-settings.duckdb");
            return new DuckDbConnectionManager(options, NullLogger<DuckDbConnectionManager>.Instance);
        }

        private static SaveS3SettingsCommand CreateSaveCommand(string endpoint) =>
            new() { Endpoint = endpoint, Bucket = "fixture-bucket", AccessKey = "fixture-key", SecretKey = "fixture-secret" };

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

            var previousBytes = await CreateMarkerAsync(manager, "old-source");
            var replacementBytes = await CreateMarkerAsync(manager, "new-source");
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
                Assert.Equal("old-source", await ReadMarkerAsync(manager, ObjectKey));
                Assert.Equal("old-source", await ReadMarkerAsync(manager, legacyKey));
            }

            await applying;
            using (await manager.ReadSourcesAsync(Token))
            {
                var switched = await resolver.ResolveAsync(DataDomain.Logs, day, day.AddDays(1), cancellationToken: Token);
                Assert.Equal(legacyKey, Assert.Single(switched.ColdFiles));
                Assert.Empty(switched.ColdParquetGlobs);
                Assert.Equal("new-source", await ReadMarkerAsync(manager, legacyKey));
            }

            await SaveAsync(string.Empty, string.Empty);
            await manager.ApplyS3SecretAsync(settings.GetS3(), Token);
            var disabled = await resolver.ResolveAsync(DataDomain.Logs, day, day.AddDays(1), cancellationToken: Token);
            Assert.Empty(disabled.ColdFiles);
            Assert.Empty(disabled.ColdParquetGlobs);
        }

        private async Task<byte[]> CreateMarkerAsync(DuckDbConnectionManager manager, string marker)
        {
            var path = Path.Combine(Root.FullName, "marker.parquet");
            var destination = path.Replace("'", "''", StringComparison.Ordinal);
            await manager.ExecuteWriteAsync($"COPY (SELECT $marker AS marker) TO '{destination}' (FORMAT PARQUET)",
                [new DuckDBParameter("marker", marker)], Token);
            return await File.ReadAllBytesAsync(path, Token);
        }

        private Task<string> ReadMarkerAsync(DuckDbConnectionManager manager, string path) => manager.QueryAsync(
                "SELECT marker FROM read_parquet($path)", [new DuckDBParameter("path", path)],
                async reader =>
                {
                    Assert.True(await reader.ReadAsync(Token));
                    return reader.GetString(0);
                }, Token);

        public async Task MarkArchiveDeletePendingAsync(string key)
        {
            await using var scope = _services.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<DatabaseContext>();
            await db.Database.ExecuteSqlInterpolatedAsync(
                $"""UPDATE "ColdArchives" SET "delete_pending" = 1 WHERE "ObjectKey" = {key}""", Token);
        }

        public async Task RunRetentionAfterRestartAsync(CancellationToken? cancellationToken = null)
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
            await retention.RunOnceAsync(cancellationToken ?? Token);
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
        private int _lists;
        private int _parquetRequests;

        public EndpointServer(string payload, bool blockFirstGet)
        {
            var builder = WebApplication.CreateSlimBuilder();
            builder.Logging.ClearProviders();
            builder.WebHost.UseUrls("http://127.0.0.1:0");
            _app = builder.Build();
            _app.MapMethods("/fixture-bucket/{**file}", ["GET", "HEAD", "DELETE", "POST", "PUT"], async context =>
            {
                var key = context.Request.Path.Value!;
                if (HttpMethods.IsGet(context.Request.Method) && key.TrimEnd('/') == "/fixture-bucket")
                {
                    if (Interlocked.Increment(ref _lists) > 1)
                    {
                        ParallelListStarted.TrySetResult();
                    }

                    ListStarted.TrySetResult();
                    if (HoldListings)
                    {
                        await ReleaseList.Task.WaitAsync(context.RequestAborted);
                    }

                    context.Response.StatusCode = ListStatusCode;
                    if (ListStatusCode == StatusCodes.Status200OK)
                    {
                        context.Response.ContentType = "application/xml";
                        var contents = ListHasFiles ? "<Contents><Key>logs/20200101.parquet</Key><Size>1024</Size></Contents>" : string.Empty;
                        await context.Response.WriteAsync(
                            $"<ListBucketResult xmlns=\"http://s3.amazonaws.com/doc/2006-03-01/\"><IsTruncated>false</IsTruncated>{contents}</ListBucketResult>",
                            context.RequestAborted);
                    }

                    return;
                }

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
                    Interlocked.Increment(ref _parquetRequests);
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
                    context.Response.StatusCode = DeleteHandler is { } handler
                        ? await handler(key, context.RequestAborted) : StatusCodes.Status204NoContent;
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
        public Func<string, CancellationToken, Task<int>>? DeleteHandler { get; set; }
        public int ListCount => Volatile.Read(ref _lists);
        public int ParquetRequests => Volatile.Read(ref _parquetRequests);
        public int ArchivedFiles => _objects.Count;
        public bool UsedRotatedKey => Volatile.Read(ref _rotatedKey) == 1;
        public bool HoldUpload { get; set; }
        public bool HoldListings { get; set; }
        public bool ListHasFiles { get; set; } = true;
        public int ListStatusCode { get; set; } = StatusCodes.Status200OK;
        public TaskCompletionSource ListStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource ParallelListStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource ReleaseList { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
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
            ReleaseList.TrySetResult();
            await _app.StopAsync();
            await _app.DisposeAsync();
        }
    }

    private sealed class AcceptingSecretManager : IS3SecretManager
    {
        public Task ApplyS3SecretAsync(S3Options s3, CancellationToken cancellationToken) => Task.CompletedTask;

        public async Task<S3Options> SaveAndApplyS3SecretAsync(Func<S3Options> buildOptions, Func<S3Options, Task> persist, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var s3 = buildOptions();
            await persist(s3);
            return s3;
        }

        public Task TestConnectionAsync(S3Options s3, CancellationToken cancellationToken) => throw new NotSupportedException();
    }
}
