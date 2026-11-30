using System.Text.Json;
using DuckDB.NET.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using SData.Database;
using SData.Database.Entities;
using SData.Infra;
using SData.Infra.Configuration;
using SData.Metrics;
using SData.Metrics.Handlers;
using SData.Settings;
using SData.Settings.Services;
using SData.Store.Core;
using SData.Store.Models;
using SData.Store.QueryDsl;

namespace SData.Store.Tests;

[Collection("content-root-serial")]
public sealed class MetricSeriesLabelsTests
{
    private static readonly DateTimeOffset Bucket = new(2025, 1, 15, 12, 0, 0, TimeSpan.Zero);

    [Theory]
    [InlineData("avg", 6)]
    [InlineData("sum", 24)]
    [InlineData("min", 2)]
    [InlineData("max", 10)]
    [InlineData("count", 4)]
    [InlineData("last", 8)]
    [InlineData("p95", 9.7)]
    public async Task SeriesHandlerCombinesUnlabeledHotRowsAndParquet(string aggregation, double expected)
    {
        await using var fixture = await Fixture.CreateAsync();
        var manager = fixture.Manager;
        var table = TimeTables.Name(TimeTables.MetricsPrefix, Bucket);
        await manager.EnsureDayTablesAsync(TimeTables.MetricsPrefix, [Bucket], fixture.Token);
        await manager.ExecuteWriteAsync($$"""
            INSERT INTO {{table}} (name, ts, value, labels, kind)
            VALUES ('fixture', $bucket + INTERVAL '5 seconds', 2, NULL, 'gauge'),
                   ('fixture', $bucket + INTERVAL '35 seconds', 10, NULL, 'gauge'),
                   ('fixture', $bucket + INTERVAL '25 seconds', 50, '{"host":"blue"}', 'gauge'),
                   ('fixture', $bucket + INTERVAL '1 minute', 99, NULL, 'gauge'),
                   ('different', $bucket + INTERVAL '5 seconds', 999, NULL, 'gauge')
            """, [new DuckDBParameter("bucket", Bucket.UtcDateTime)], fixture.Token);

        const string key = "data/cold/metrics/batch/20250115.parquet";
        var file = Path.Combine(fixture.Directory.FullName, key);
        System.IO.Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        await manager.ExecuteWriteAsync($$"""
            COPY (SELECT 'fixture' AS name, TIMESTAMP '2025-01-15 12:00:15' AS ts, 4::DOUBLE AS value, '{}' AS labels
                  UNION ALL SELECT 'fixture', TIMESTAMP '2025-01-15 12:00:45', 8::DOUBLE, '{}')
            TO '{{file.Replace("'", "''", StringComparison.Ordinal)}}' (FORMAT PARQUET)
            """, cancellationToken: fixture.Token);

        using var scope = fixture.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<DatabaseContext>();
        db.ColdArchives.Add(new ColdArchiveEntity { Domain = "metrics", Day = "20250115", ObjectKey = key, RowCount = 2 });
        await db.SaveChangesAsync(fixture.Token);
        var handler = new QueryMetricSeriesCommandHandler(scope.ServiceProvider.GetRequiredService<IMetricStore>());
        var request = new QueryMetricSeriesCommand
        {
            Name = "fixture", Start = Bucket.AddDays(-2), End = Bucket.AddMinutes(1), StepSeconds = 60, Aggregation = aggregation,
        };

        var response = await handler.Handle(request, fixture.Token);

        Assert.Equal(2, response.Series.Count);
        var unlabeled = Assert.Single(response.Series, item => item.Labels == "{}");
        Assert.Equal("fixture", unlabeled.Name);
        var point = Assert.Single(unlabeled.Points);
        Assert.Equal(Bucket.ToUnixTimeMilliseconds(), point.TimestampMs);
        Assert.Equal(expected, Assert.IsType<double>(point.Value), 6);

        request.Labels.Add("host", "blue");
        var filtered = Assert.Single((await handler.Handle(request, fixture.Token)).Series);
        Assert.Equal("""{"host":"blue"}""", filtered.Labels);
        Assert.Equal(aggregation == "count" ? 1d : 50d, Assert.Single(filtered.Points).Value);
    }

    [Theory]
    [InlineData(MetricAggregation.Avg, 7.2)]
    [InlineData(MetricAggregation.Count, 5)]
    public async Task HourlySeriesCombinesLegacyUnlabeledGroups(MetricAggregation aggregation, double expected)
    {
        await using var fixture = await Fixture.CreateAsync();
        await fixture.Manager.ExecuteWriteAsync($$"""
            INSERT INTO {{TimeTables.Rollup1hTable}}
            VALUES ('fixture', md5(''), NULL, $bucket, 2, 10, 12, 2),
                   ('fixture', md5('{}'), '{}', $bucket, 4, 12, 24, 3)
            """, [new DuckDBParameter("bucket", Bucket.UtcDateTime)], fixture.Token);
        var store = new MetricStore(fixture.Manager, fixture.Services.GetRequiredService<SystemOptions>());

        var response = await store.QueryRangeAsync(new MetricSeriesQuery
        {
            Name = "fixture", Start = Bucket.AddDays(-2), End = Bucket.AddHours(1), StepSeconds = 3600, Aggregation = aggregation,
        }, fixture.Token);

        var series = Assert.Single(response.SeriesList);
        Assert.Equal("{}", series.LabelsJson);
        var point = Assert.Single(series.Points);
        Assert.Equal(Bucket.ToUnixTimeMilliseconds(), point.TimestampMs);
        Assert.Equal(expected, Assert.IsType<double>(point.Value), 6);
    }

    [Theory]
    [InlineData("host.name")]
    [InlineData("route[0]")]
    [InlineData("a/b~c")]
    [InlineData("zone\"\\name")]
    [InlineData("地域")]
    [InlineData("0")]
    public async Task SeriesHandlerMatchesLiteralLabelsInHotRowsAndParquet(string key)
    {
        await using var fixture = await Fixture.CreateAsync();
        var manager = fixture.Manager;
        var table = TimeTables.Name(TimeTables.MetricsPrefix, Bucket);
        await manager.EnsureDayTablesAsync(TimeTables.MetricsPrefix, [Bucket], fixture.Token);
        var production = JsonSerializer.Serialize(new Dictionary<string, string>
        {
            [key] = "blue", ["tenant"] = "prod", ["zone"] = "west", ["stage"] = "stable",
        });
        var development = JsonSerializer.Serialize(new Dictionary<string, string> { [key] = "blue", ["tenant"] = "dev" });
        const string nested = """{"host":{"name":"blue"},"route":["blue"],"tenant":"prod"}""";
        await manager.ExecuteWriteAsync($"""
            INSERT INTO {table} (name, ts, value, labels, kind)
            VALUES ('fixture', $bucket, 2, $production, 'gauge'),
                   ('fixture', $bucket, 50, $development, 'gauge'),
                   ('fixture', $bucket, 900, $nested, 'gauge'),
                   ('fixture', $bucket, 950, '["blue"]', 'gauge')
            """, [new DuckDBParameter("bucket", Bucket.UtcDateTime), new DuckDBParameter("production", production),
                new DuckDBParameter("development", development), new DuckDBParameter("nested", nested)], fixture.Token);

        await manager.ExecuteWriteAsync("CREATE TABLE fixture_cold (name VARCHAR, ts TIMESTAMP, value DOUBLE, labels VARCHAR)",
            cancellationToken: fixture.Token);
        await manager.ExecuteWriteAsync("INSERT INTO fixture_cold VALUES ('fixture', $bucket, 4, $labels)",
            [new DuckDBParameter("bucket", Bucket.UtcDateTime), new DuckDBParameter("labels", production)], fixture.Token);
        const string objectKey = "data/cold/metrics/literal/20250115.parquet";
        var file = Path.Combine(fixture.Directory.FullName, objectKey);
        System.IO.Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        await manager.ExecuteWriteAsync($"COPY fixture_cold TO '{file.Replace("'", "''", StringComparison.Ordinal)}' (FORMAT PARQUET)",
            cancellationToken: fixture.Token);
        await using var scope = fixture.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<DatabaseContext>();
        db.ColdArchives.Add(new ColdArchiveEntity { Domain = "metrics", Day = "20250115", ObjectKey = objectKey, RowCount = 1 });
        await db.SaveChangesAsync(fixture.Token);

        var handler = new QueryMetricSeriesCommandHandler(scope.ServiceProvider.GetRequiredService<IMetricStore>());
        var request = new QueryMetricSeriesCommand
        {
            Name = "fixture", Start = Bucket, End = Bucket.AddMinutes(1), Labels = new() { [key] = "blue" },
        };
        var matched = (await handler.Handle(request, fixture.Token)).Series;
        Assert.Equal(2, matched.Count);
        Assert.Contains(matched, item => item.Labels == development);
        var merged = Assert.Single(matched, item => item.Labels == production);
        Assert.Equal(3d, Assert.Single(merged.Points).Value);

        request.Labels.Add("tenant", "prod");
        var filtered = Assert.Single((await handler.Handle(request, fixture.Token)).Series);
        Assert.Equal(production, filtered.Labels);
        Assert.Equal(3d, Assert.Single(filtered.Points).Value);

        request.Labels = new() { ["tenant"] = "prod", ["zone"] = "west", ["stage"] = "stable", [key] = "blue" };
        Assert.Equal(production, Assert.Single((await handler.Handle(request, fixture.Token)).Series).Labels);
        request.Labels["stage"] = "canary";
        Assert.Empty((await handler.Handle(request, fixture.Token)).Series);
    }

    [Fact]
    public async Task HourlyFiltersDistinguishAnEmptyLabelFromAMissingOrNullLabel()
    {
        await using var fixture = await Fixture.CreateAsync();
        const string matching = """{"host.name":"blue","note":"","env":"prod","fleet":"core"}""";
        await fixture.Manager.ExecuteWriteAsync($$"""
            INSERT INTO {{TimeTables.Rollup1hTable}}
            VALUES ('fixture', 'empty', $matching, $bucket, 5, 5, 5, 1),
                   ('fixture', 'missing', '{"host.name":"blue","env":"prod","fleet":"core"}', $bucket, 50, 50, 50, 1),
                   ('fixture', 'null', '{"host.name":"blue","note":null,"env":"prod","fleet":"core"}', $bucket, 60, 60, 60, 1),
                   ('fixture', 'nested', '{"host":{"name":"blue"},"note":"","env":"prod","fleet":"core"}', $bucket, 80, 80, 80, 1)
            """, [new DuckDBParameter("matching", matching), new DuckDBParameter("bucket", Bucket.UtcDateTime)], fixture.Token);
        var store = new MetricStore(fixture.Manager, fixture.Services.GetRequiredService<SystemOptions>());
        var query = new MetricSeriesQuery
        {
            Name = "fixture", Start = Bucket.AddDays(-2), End = Bucket.AddHours(1), StepSeconds = 3600,
            Labels = new() { ["host.name"] = "blue", ["fleet"] = "core", ["note"] = string.Empty, ["env"] = "prod" },
        };

        var series = Assert.Single((await store.QueryRangeAsync(query, fixture.Token)).SeriesList);
        Assert.Equal(matching, series.LabelsJson);
        Assert.Equal(5d, Assert.Single(series.Points).Value);

        query.Labels["note"] = null!;
        Assert.Empty((await store.QueryRangeAsync(query, fixture.Token)).SeriesList);
    }

    [Fact]
    public async Task SeriesHandlerMergesEquivalentLabelObjectsBeforeAggregatingHotRowsAndParquet()
    {
        await using var fixture = await Fixture.CreateAsync();
        var manager = fixture.Manager;
        var table = TimeTables.Name(TimeTables.MetricsPrefix, Bucket);
        await manager.EnsureDayTablesAsync(TimeTables.MetricsPrefix, [Bucket], fixture.Token);
        await manager.ExecuteWriteAsync($$"""
            INSERT INTO {{table}} (name, ts, value, labels, kind)
            VALUES ('fixture', $bucket + INTERVAL '5 seconds', 2, '{"host":"blue","env":"prod"}', 'gauge'),
                   ('fixture', $bucket + INTERVAL '15 seconds', 4, '{"host":"blue","env":"prod"}', 'gauge'),
                   ('fixture', $bucket + INTERVAL '1 minute', 7, '{"host":"blue","env":"prod"}', 'gauge'),
                   ('fixture', $bucket + INTERVAL '25 seconds', 99, '{"env":"dev","host":"blue"}', 'gauge')
            """, [new DuckDBParameter("bucket", Bucket.UtcDateTime)], fixture.Token);

        const string objectKey = "data/cold/metrics/label-order/20250115.parquet";
        var file = Path.Combine(fixture.Directory.FullName, objectKey);
        System.IO.Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        await manager.ExecuteWriteAsync($$"""
            COPY (SELECT 'fixture' AS name, TIMESTAMP '2025-01-15 12:00:25' AS ts, 9::DOUBLE AS value,
                         '{ "env": "prod", "host": "\u0062lue" }' AS labels)
            TO '{{file.Replace("'", "''", StringComparison.Ordinal)}}' (FORMAT PARQUET)
            """, cancellationToken: fixture.Token);

        await using var scope = fixture.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<DatabaseContext>();
        db.ColdArchives.Add(new ColdArchiveEntity { Domain = "metrics", Day = "20250115", ObjectKey = objectKey, RowCount = 1 });
        await db.SaveChangesAsync(fixture.Token);
        var handler = new QueryMetricSeriesCommandHandler(scope.ServiceProvider.GetRequiredService<IMetricStore>());
        var request = new QueryMetricSeriesCommand
        {
            Name = "fixture", Start = Bucket, End = Bucket.AddMinutes(2), StepSeconds = 60,
        };

        (string Aggregation, double Expected)[] cases =
            [("avg", 5), ("sum", 15), ("min", 2), ("max", 9), ("count", 3), ("last", 9), ("p95", 8.5)];
        foreach (var (aggregation, expected) in cases)
        {
            request.Aggregation = aggregation;
            var response = await handler.Handle(request, fixture.Token);
            Assert.Equal(2, response.Series.Count);
            const string independentLabels = """{"env":"dev","host":"blue"}""";
            var independent = Assert.Single(response.Series, item => item.Labels == independentLabels);
            var independentPoint = Assert.Single(independent.Points);
            Assert.Equal(Bucket.ToUnixTimeMilliseconds(), independentPoint.TimestampMs);
            Assert.Equal(aggregation == "count" ? 1d : 99d, independentPoint.Value);
            var series = Assert.Single(response.Series, item => item.Labels != independentLabels);
            Assert.Equal(2, series.Points.Count);
            Assert.Equal(Bucket.ToUnixTimeMilliseconds(), series.Points[0].TimestampMs);
            Assert.Equal(expected, Assert.IsType<double>(series.Points[0].Value), 6);
            Assert.Equal(Bucket.AddMinutes(1).ToUnixTimeMilliseconds(), series.Points[1].TimestampMs);
            Assert.Equal(aggregation == "count" ? 1d : 7d, series.Points[1].Value);
        }

        request.Labels.Add("env", "prod");
        Assert.Single((await handler.Handle(request, fixture.Token)).Series);
    }

    [Fact]
    public async Task HourlySeriesMergesEquivalentLabelObjectsUsingWeightedAverage()
    {
        await using var fixture = await Fixture.CreateAsync();
        await fixture.Manager.ExecuteWriteAsync($$"""
            INSERT INTO {{TimeTables.Rollup1hTable}}
            VALUES ('fixture', 'a', '{"host":"blue","env":"prod"}', $bucket, 2, 4, 6, 2),
                   ('fixture', 'b', '{ "env": "prod", "host": "blue" }', $bucket, 9, 9, 9, 1),
                   ('fixture', 'b', '{ "env": "prod", "host": "blue" }', $bucket + INTERVAL '1 hour', 13, 13, 13, 1),
                   ('fixture', 'c', '{"env":"dev","host":"blue"}', $bucket, 99, 99, 99, 1),
                   ('fixture', 'c', '{"env":"dev","host":"blue"}', $bucket + INTERVAL '1 hour', 3, 3, 9, 3)
            """, [new DuckDBParameter("bucket", Bucket.UtcDateTime)], fixture.Token);
        var store = new MetricStore(fixture.Manager, fixture.Services.GetRequiredService<SystemOptions>());
        var query = new MetricSeriesQuery
        {
            Name = "fixture", Start = Bucket.AddDays(-2), End = Bucket.AddHours(2), StepSeconds = 7200,
        };

        var response = await store.QueryRangeAsync(query, fixture.Token);
        Assert.Equal(2, response.SeriesList.Count);
        const string independentLabels = """{"env":"dev","host":"blue"}""";
        var independent = Assert.Single(response.SeriesList, item => item.LabelsJson == independentLabels);
        Assert.Equal(27d, Assert.Single(independent.Points).Value);
        var series = Assert.Single(response.SeriesList, item => item.LabelsJson != independentLabels);
        var point = Assert.Single(series.Points);
        Assert.Equal(Bucket.ToUnixTimeMilliseconds(), point.TimestampMs);
        Assert.Equal(7d, point.Value);

        query.Labels.Add("env", "prod");
        query.Aggregation = MetricAggregation.Count;
        series = Assert.Single((await store.QueryRangeAsync(query, fixture.Token)).SeriesList);
        Assert.Equal(4d, Assert.Single(series.Points).Value);
    }

    [Fact]
    public async Task SeriesQueryPreservesLegacyLabelTextAndDistinguishesJsonValueTypes()
    {
        await using var fixture = await Fixture.CreateAsync();
        var table = TimeTables.Name(TimeTables.MetricsPrefix, Bucket);
        await fixture.Manager.EnsureDayTablesAsync(TimeTables.MetricsPrefix, [Bucket], fixture.Token);
        string[] labels = ["invalid-json", """["blue"]""", """{"k":"a","k":"b"}""", """{"k":"1"}""", """{"k":1}"""];
        await fixture.Manager.ExecuteWriteAsync($$"""
            INSERT INTO {{table}} (name, ts, value, labels, kind)
            SELECT 'fixture', $bucket, 2, UNNEST($labels::VARCHAR[]), 'gauge'
            """, [new DuckDBParameter("bucket", Bucket.UtcDateTime), new DuckDBParameter("labels", labels)], fixture.Token);
        var store = new MetricStore(fixture.Manager, fixture.Services.GetRequiredService<SystemOptions>());

        var response = await store.QueryRangeAsync(new MetricSeriesQuery
        {
            Name = "fixture", Start = Bucket, End = Bucket.AddMinutes(1),
        }, fixture.Token);

        Assert.Equal(labels.Order(StringComparer.Ordinal), response.SeriesList.Select(series => series.LabelsJson).Order(StringComparer.Ordinal));
        Assert.All(response.SeriesList, series => Assert.Equal(2d, Assert.Single(series.Points).Value));
    }

    private sealed class Fixture : IAsyncDisposable
    {
        private readonly string _previousRoot = AppConst.ContentRoot;
        private readonly CancellationTokenSource _timeout = new(TimeSpan.FromSeconds(15));

        private Fixture()
        {
            Directory = System.IO.Directory.CreateTempSubdirectory("sdata-metric-series-labels-");
            AppConst.ContentRoot = Directory.FullName;
            var options = new SystemOptions();
            options.DuckDb.Path = Path.Combine(Directory.FullName, "metrics.duckdb");
            Manager = new DuckDbConnectionManager(options, NullLogger<DuckDbConnectionManager>.Instance);
            var sqlite = Path.Combine(Directory.FullName, "ledger.db");
            Services = new ServiceCollection()
                .AddLogging()
                .AddSingleton(options)
                .AddSingleton(Manager)
                .AddSingleton<ISystemSettingsProvider>(SystemSettingsProvider.FileOnly(options))
                .AddSingleton<ITuningState, TuningState>()
                .AddSingleton<IObjectStore, LocalObjectStore>()
                .AddSingleton<ColdCacheService>()
                .AddSingleton<ColdLedgerCache>()
                .AddSingleton<ITableResolver, TableResolver>()
                .AddScoped<IMetricStore, MetricStore>()
                .AddDbContext<DatabaseContext>(db => db.UseSqlite($"Data Source={sqlite};Pooling=False"))
                .BuildServiceProvider();
        }

        public DirectoryInfo Directory { get; }
        public DuckDbConnectionManager Manager { get; }
        public ServiceProvider Services { get; }
        public CancellationToken Token => _timeout.Token;

        public static async Task<Fixture> CreateAsync()
        {
            var fixture = new Fixture();
            try
            {
                await fixture.Manager.InitializeAsync(fixture.Token, threads: 2);
                await new DuckDbSchemaBootstrapper(fixture.Manager, NullLogger<DuckDbSchemaBootstrapper>.Instance).ApplyAsync(fixture.Token);
                await using var scope = fixture.Services.CreateAsyncScope();
                await scope.ServiceProvider.GetRequiredService<DatabaseContext>().Database.EnsureCreatedAsync(fixture.Token);
                return fixture;
            }
            catch
            {
                await fixture.DisposeAsync();
                throw;
            }
        }

        public async ValueTask DisposeAsync()
        {
            await Services.DisposeAsync();
            await Manager.DisposeAsync();
            _timeout.Dispose();
            AppConst.ContentRoot = _previousRoot;
            Directory.Delete(recursive: true);
        }
    }
}
