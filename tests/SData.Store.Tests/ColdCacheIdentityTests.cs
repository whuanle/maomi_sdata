using DuckDB.NET.Data;
using Microsoft.Extensions.Logging.Abstractions;
using SData.Infra;
using SData.Infra.Configuration;
using SData.Settings.Services;
using SData.Store;
using SData.Store.Core;
using Xunit;

namespace SData.Store.Tests;

/// <summary>不同归档来源的本地缓存路径隔离.</summary>
[Collection("content-root-serial")]
public sealed class ColdCacheIdentityTests
{
    private const string First = "s3://archive-a/current/logs/20240101.parquet";
    private const string OtherBucket = "s3://archive-b/current/logs/20240101.parquet";
    private static readonly string OtherPrefix = $"s3://archive-a/previous/{new string('旧', 180)}/logs/20240101.parquet";

    [Fact]
    public async Task SameNamedObjectsInDifferentBucketsAndPrefixesRemainIndependent()
    {
        using var fixture = new Fixture();
        fixture.AddObject(First, 101);
        fixture.AddObject(OtherBucket, 202);
        fixture.AddObject(OtherPrefix, 303);
        using var cache = fixture.CreateCache();
        await cache.StartAsync(CancellationToken.None);
        try
        {
            cache.Warm(First);
            Assert.Equal(101, fixture.Read(await WaitForCacheAsync(cache, First)));
            Assert.Null(cache.TryGetLocalPath(OtherBucket));
            Assert.Null(cache.TryGetLocalPath(OtherPrefix));

            cache.Warm(OtherBucket);
            cache.Warm(OtherPrefix);
            Assert.Equal(202, fixture.Read(await WaitForCacheAsync(cache, OtherBucket)));
            Assert.Equal(303, fixture.Read(await WaitForCacheAsync(cache, OtherPrefix)));
        }
        finally
        {
            await cache.StopAsync(CancellationToken.None);
        }

        using var reopened = fixture.CreateCache();
        Assert.Equal(101, fixture.Read(Assert.IsType<string>(reopened.TryGetLocalPath(First))));
        Assert.Equal(202, fixture.Read(Assert.IsType<string>(reopened.TryGetLocalPath(OtherBucket))));
        Assert.Equal(303, fixture.Read(Assert.IsType<string>(reopened.TryGetLocalPath(OtherPrefix))));
        reopened.Invalidate(OtherBucket);
        Assert.Null(reopened.TryGetLocalPath(OtherBucket));
        Assert.NotNull(reopened.TryGetLocalPath(First));
        Assert.NotNull(reopened.TryGetLocalPath(OtherPrefix));
    }

    [Fact]
    public async Task LegacyPathIsIgnoredAndObjectIsWarmedAgain()
    {
        using var fixture = new Fixture();
        var oldDirectory = fixture.Root.CreateSubdirectory(Path.Combine("data", "cache", "cold", "logs"));
        var oldFile = Path.Combine(oldDirectory.FullName, "20240101.parquet");
        fixture.WriteParquet(oldFile, 101);
        fixture.AddObject(OtherBucket, 202);
        using var cache = fixture.CreateCache();
        Assert.Null(cache.TryGetLocalPath(OtherBucket));
        await cache.StartAsync(CancellationToken.None);
        try
        {
            cache.Warm(OtherBucket);
            Assert.Equal(202, fixture.Read(await WaitForCacheAsync(cache, OtherBucket)));
            Assert.Equal(101, fixture.Read(oldFile));
        }
        finally
        {
            await cache.StopAsync(CancellationToken.None);
        }
    }

    private static async Task<string> WaitForCacheAsync(ColdCacheService cache, string objectKey)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        string? path;
        while ((path = cache.TryGetLocalPath(objectKey)) is null)
        {
            await Task.Delay(10, timeout.Token);
        }

        return path;
    }

    private sealed class Fixture : IDisposable, IObjectStore
    {
        private readonly string _previousRoot = AppConst.ContentRoot;
        private readonly Dictionary<string, string> _objects = new(StringComparer.Ordinal);
        private readonly DuckDBConnection _database = new("Data Source=:memory:");

        public Fixture()
        {
            _database.Open();
            AppConst.ContentRoot = Root.FullName;
        }

        public DirectoryInfo Root { get; } = Directory.CreateTempSubdirectory("sdata-cache-identity-");

        public ColdCacheService CreateCache() => new(SystemSettingsProvider.FileOnly(new SystemOptions()), new TuningState(), this, NullLogger<ColdCacheService>.Instance);

        public void AddObject(string key, int value)
        {
            var source = Path.Combine(Root.FullName, $"source-{_objects.Count}.parquet");
            WriteParquet(source, value);
            _objects.Add(key, source);
        }

        public void WriteParquet(string file, int value)
        {
            using var command = _database.CreateCommand();
            var fixturePath = file.Replace("'", "''", StringComparison.Ordinal);
            command.CommandText = $"COPY (SELECT ?::INTEGER AS fixture_value) TO '{fixturePath}' (FORMAT PARQUET)";
            command.Parameters.Add(new DuckDBParameter { Value = value });
            command.ExecuteNonQuery();
        }

        public int Read(string file)
        {
            using var command = _database.CreateCommand();
            command.CommandText = "SELECT fixture_value FROM read_parquet(?)";
            command.Parameters.Add(new DuckDBParameter { Value = file });
            return Convert.ToInt32(command.ExecuteScalar());
        }

        public Task<bool> ExistsAsync(string key, CancellationToken cancellationToken = default) => Task.FromResult(_objects.ContainsKey(key));

        public Task DownloadAsync(string key, string localPath, CancellationToken cancellationToken = default)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(localPath)!);
            File.Copy(_objects[key], localPath);
            return Task.CompletedTask;
        }

        public Task DeleteAsync(string key, CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public void Dispose()
        {
            AppConst.ContentRoot = _previousRoot;
            _database.Dispose();
            Root.Delete(recursive: true);
        }
    }
}
