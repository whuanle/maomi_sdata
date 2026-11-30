using global::Xunit;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using SData.Database;
using SData.Database.Entities;
using SData.Database.Sqlite;

namespace SData.Database.Tests;

/// <summary>
/// 冷存档台账实体测试（T512）：建表、审计字段自动填充、按域查询.
/// </summary>
public class ColdArchiveTests : IDisposable
{
    private readonly string _dbPath;
    private readonly SqliteDatabaseContext _dbContext;

    /// <summary>
    /// Initializes a new instance of the <see cref="ColdArchiveTests"/> class.
    /// </summary>
    public ColdArchiveTests()
    {
        _dbPath = Path.Combine(Path.GetTempPath(), $"sdata-coldarch-{Guid.NewGuid():N}.db");
        var options = new DbContextOptionsBuilder<DatabaseContext>()
            .UseSqlite($"Data Source={_dbPath}")
            .Options;
        _dbContext = new SqliteDatabaseContext(options);
        _dbContext.Database.EnsureCreated();
        SchemaReconciler.Apply(_dbContext, NullLogger.Instance);
    }

    /// <summary>台账插入与按域查询；审计字段由框架填充.</summary>
    [Fact]
    public async Task Insert_AndQueryByDomain()
    {
        _dbContext.ColdArchives.Add(new ColdArchiveEntity
        {
            Domain = "logs",
            Day = "20261001",
            ObjectKey = "s3://bkt/pfx/logs/20261001.parquet",
            RowCount = 123,
            ArchivedTime = DateTimeOffset.UtcNow,
        });
        await _dbContext.SaveChangesAsync();

        _dbContext.ColdArchives.Add(new ColdArchiveEntity
        {
            Domain = "metrics",
            Day = "20261001",
            ObjectKey = "data/cold/metrics/20261001.parquet",
            RowCount = 4,
            ArchivedTime = DateTimeOffset.UtcNow,
        });
        await _dbContext.SaveChangesAsync();

        var logs = await _dbContext.ColdArchives.Where(x => x.Domain == "logs").ToListAsync();
        var row = Assert.Single(logs);
        Assert.Equal("20261001", row.Day);
        Assert.Equal(123, row.RowCount);
        Assert.True(row.Id > 0);
        Assert.True(row.CreateTime != default);

        var metrics = await _dbContext.ColdArchives.Where(x => x.Domain == "metrics").ToListAsync();
        Assert.Single(metrics);
    }

    [Fact]
    public async Task SchemaReconcilerAddsNullableEndpointWithoutAttributingHistory()
    {
        _dbContext.ColdArchives.Add(new ColdArchiveEntity
        {
            Domain = "logs", Day = "20200101", ObjectKey = "s3://fixture-bucket/logs/history.parquet", RowCount = 1,
            ArchivedTime = DateTimeOffset.UtcNow,
        });
        await _dbContext.SaveChangesAsync();
        _dbContext.ChangeTracker.Clear();
        await _dbContext.Database.ExecuteSqlRawAsync("ALTER TABLE \"ColdArchives\" DROP COLUMN \"s3_endpoint_key\"");

        SchemaReconciler.Apply(_dbContext, NullLogger.Instance);
        SchemaReconciler.Apply(_dbContext, NullLogger.Instance);

        var history = await _dbContext.ColdArchives.SingleAsync();
        Assert.Equal("s3://fixture-bucket/logs/history.parquet", history.ObjectKey);
        Assert.Null(history.S3EndpointKey);
    }

    [Fact]
    public async Task SchemaReconcilerBackfillsBatchLookupAndInvalidatesChangedObjectKeys()
    {
        const string indexName = "IX_ColdArchives_Domain_lookup_batch_id";
        const string batchId = "a3a2efc622ef4bfa8900de678df6b08e";
        const string anotherBatch = "e685ab5233ce4f16986783e3cb641e6c";
        var freshIndex = await _dbContext.Database.SqlQuery<int>(
            $"""SELECT COUNT(*) AS "Value" FROM pragma_index_list('ColdArchives') WHERE name = {indexName} AND "unique" = 0""")
            .SingleAsync();
        Assert.Equal(1, freshIndex);
        var single = Add($"data/cold/logs/{batchId}/imported/20200101.parquet");
        var repeated = Add($"data/cold/logs/{batchId}/{batchId}/20200101.parquet");
        var ambiguous = Add($"s3://bucket/{anotherBatch}/logs/{batchId}/20200101.parquet");
        var unmarked = Add("data/cold/logs/20200101.parquet");
        await _dbContext.SaveChangesAsync();
        _dbContext.ChangeTracker.Clear();
        await _dbContext.Database.ExecuteSqlRawAsync("""DROP TRIGGER "TR_ColdArchives_InvalidateLookupBatch" """);
        await _dbContext.Database.ExecuteSqlRawAsync("""DROP INDEX "IX_ColdArchives_Domain_lookup_batch_id" """);
        await _dbContext.Database.ExecuteSqlRawAsync("""ALTER TABLE "ColdArchives" DROP COLUMN "lookup_batch_id" """);

        SchemaReconciler.Apply(_dbContext, NullLogger.Instance);
        SchemaReconciler.Apply(_dbContext, NullLogger.Instance);

        var indexedColumns = await _dbContext.Database.SqlQuery<string>(
            $"""SELECT name AS "Value" FROM pragma_index_info({indexName}) ORDER BY seqno""")
            .ToListAsync();
        Assert.Equal(["Domain", "lookup_batch_id"], indexedColumns);
        Assert.Equal(batchId, await LookupAsync(single.Id));
        Assert.Equal(batchId, await LookupAsync(repeated.Id));
        Assert.Equal("<fallback>", await LookupAsync(ambiguous.Id));
        Assert.Equal(string.Empty, await LookupAsync(unmarked.Id));
        Assert.Equal(4, await _dbContext.ColdArchives.CountAsync());

        await _dbContext.Database.ExecuteSqlInterpolatedAsync(
            $"""UPDATE "ColdArchives" SET "ObjectKey" = {$"data/cold/logs/{anotherBatch}/20200101.parquet"} WHERE "Id" = {single.Id}""");
        Assert.Equal("<fallback>", await LookupAsync(single.Id));

        ColdArchiveEntity Add(string path)
        {
            var row = new ColdArchiveEntity
            {
                Domain = "logs", Day = "20200101", ObjectKey = path, RowCount = 1,
            };
            _dbContext.ColdArchives.Add(row);
            return row;
        }

        Task<string> LookupAsync(long id) => _dbContext.Database.SqlQuery<string>(
            $"""SELECT COALESCE("lookup_batch_id", '<fallback>') AS "Value" FROM "ColdArchives" WHERE "Id" = {id}""").SingleAsync();
    }

    [Fact]
    public async Task SchemaReconcilerAddsExpiryIndexToExistingLedger()
    {
        const string indexName = "IX_ColdArchives_Domain_Day";
        var created = await ColumnsAsync();
        Assert.Equal(["Domain", "Day"], created);
        await _dbContext.Database.ExecuteSqlRawAsync("""DROP INDEX "IX_ColdArchives_Domain_Day" """);
        _dbContext.ColdArchives.Add(new ColdArchiveEntity
        {
            Domain = "logs", Day = "20210101", ObjectKey = "data/cold/logs/20210101.parquet", RowCount = 1,
        });
        await _dbContext.SaveChangesAsync();

        SchemaReconciler.Apply(_dbContext, NullLogger.Instance);
        SchemaReconciler.Apply(_dbContext, NullLogger.Instance);

        Assert.Equal(created, await ColumnsAsync());
        Assert.Equal("20210101", (await _dbContext.ColdArchives.AsNoTracking().SingleAsync()).Day);

        Task<List<string>> ColumnsAsync() => _dbContext.Database.SqlQuery<string>(
            $"""SELECT name AS "Value" FROM pragma_index_info({indexName}) ORDER BY seqno""").ToListAsync();
    }

    [Fact]
    public async Task SchemaReconcilerAddsNonUniqueObjectKeyIndexToExistingLedger()
    {
        const string indexName = "IX_ColdArchives_ObjectKey";
        Assert.Equal(1, await IndexCountAsync());
        await _dbContext.Database.ExecuteSqlRawAsync("""DROP INDEX "IX_ColdArchives_ObjectKey" """);
        for (var i = 0; i < 2; i++)
        {
            _dbContext.ColdArchives.Add(new ColdArchiveEntity
            {
                Domain = "logs", Day = "20210101", ObjectKey = "data/cold/logs/20210101.parquet", RowCount = 1,
            });
        }

        await _dbContext.SaveChangesAsync();
        SchemaReconciler.Apply(_dbContext, NullLogger.Instance);
        SchemaReconciler.Apply(_dbContext, NullLogger.Instance);
        Assert.Equal(1, await IndexCountAsync());
        Assert.Equal(2, await _dbContext.ColdArchives.CountAsync());

        Task<int> IndexCountAsync() => _dbContext.Database.SqlQuery<int>(
            $"""SELECT COUNT(*) AS "Value" FROM pragma_index_list('ColdArchives') WHERE name = {indexName} AND "unique" = 0""")
            .SingleAsync();
    }

    [Fact]
    public async Task SchemaReconcilerAddsDeletionStateAndPartialIndexToOldLedger()
    {
        await _dbContext.Database.ExecuteSqlRawAsync("""DROP INDEX "IX_ColdArchives_DeletePending" """);
        await _dbContext.Database.ExecuteSqlRawAsync("""ALTER TABLE "ColdArchives" DROP COLUMN "delete_pending" """);
        await _dbContext.Database.ExecuteSqlRawAsync("""
            INSERT INTO "ColdArchives" ("Domain", "Day", "ObjectKey", "RowCount", "ArchivedTime", "CreateUserId", "CreateTime", "UpdateUserId", "UpdateTime", "IsDeleted")
            VALUES ('logs', '20210101', 'data/cold/logs/20210101.parquet', 1, '2021-01-01', 0, '2021-01-01', 0, '2021-01-01', 0)
            """);

        SchemaReconciler.Apply(_dbContext, NullLogger.Instance);
        SchemaReconciler.Apply(_dbContext, NullLogger.Instance);

        var pending = await _dbContext.Database.SqlQueryRaw<int>("""SELECT "delete_pending" AS "Value" FROM "ColdArchives" """).SingleAsync();
        Assert.Equal(0, pending);
        const string indexName = "IX_ColdArchives_DeletePending";
        var indexCount = await _dbContext.Database.SqlQuery<int>(
            $"""SELECT COUNT(*) AS "Value" FROM pragma_index_list('ColdArchives') WHERE name = {indexName} AND partial = 1""").SingleAsync();
        Assert.Equal(1, indexCount);
    }

    /// <inheritdoc/>
    public void Dispose()
    {
        _dbContext.Dispose();
        try
        {
            File.Delete(_dbPath);
        }
        catch (IOException)
        {
        }
    }
}
