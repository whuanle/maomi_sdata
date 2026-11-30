using System.Data;
using System.Data.Common;
using Microsoft.Extensions.Logging;
using SData.Database.Entities;

namespace SData.Database.Sqlite;

/// <summary>冷归档旧库查找索引的增量修补.</summary>
internal static class ColdArchiveLookupSchema
{
    private const int BackfillPageSize = 512;
    private const string CreateIndexPrefix = "CREATE INDEX ";

    internal static void Apply(DbConnection connection, string[] statements, ILogger logger)
    {
        var indexName = DatabaseContext.ColdArchiveBatchLookupIndexName;
        var createIndex = FindIndexStatement(statements, indexName);
        if (createIndex is null)
        {
            return;
        }

        using var transaction = connection.BeginTransaction();
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            CREATE TRIGGER IF NOT EXISTS "TR_ColdArchives_InvalidateLookupBatch"
            AFTER UPDATE OF "ObjectKey" ON "ColdArchives"
            WHEN OLD."ObjectKey" IS NOT NEW."ObjectKey" AND NEW."lookup_batch_id" IS NOT NULL
            BEGIN
                UPDATE "ColdArchives" SET "lookup_batch_id" = NULL WHERE "Id" = NEW."Id";
            END;
            """;
        command.ExecuteNonQuery();

        command.CommandText = "SELECT 1 FROM sqlite_schema WHERE type = 'index' AND name = @name";
        var index = command.CreateParameter();
        index.ParameterName = "@name";
        index.Value = indexName;
        command.Parameters.Add(index);
        if (command.ExecuteScalar() is null)
        {
            var updated = Backfill(connection, transaction);
            command.Parameters.Clear();
            command.CommandText = createIndex;
            command.ExecuteNonQuery();
            logger.LogInformation("Schema reconcile: indexed cold archive batch lookup ({Rows} ledger rows)", updated);
        }

        command.Parameters.Clear();
        foreach (var secondaryIndex in new[] { DatabaseContext.ColdArchiveExpiryIndexName, DatabaseContext.ColdArchiveObjectKeyIndexName, DatabaseContext.ColdArchivePendingDeleteIndexName })
        {
            var statement = FindIndexStatement(statements, secondaryIndex);
            if (statement is not null)
            {
                command.CommandText = "CREATE INDEX IF NOT EXISTS " + statement[CreateIndexPrefix.Length..];
                command.ExecuteNonQuery();
            }
        }

        transaction.Commit();
    }

    private static string? FindIndexStatement(string[] statements, string indexName) =>
        Array.Find(statements, statement => statement.StartsWith($"{CreateIndexPrefix}\"{indexName}\" ON ", StringComparison.Ordinal));

    private static int Backfill(DbConnection connection, DbTransaction transaction)
    {
        using var scan = connection.CreateCommand();
        scan.Transaction = transaction;
        scan.CommandText = """
            SELECT "Id", "ObjectKey" FROM "ColdArchives"
            WHERE "Id" > @after AND "lookup_batch_id" IS NULL AND "ObjectKey" IS NOT NULL
            ORDER BY "Id" LIMIT @size
            """;
        var after = scan.CreateParameter();
        after.ParameterName = "@after";
        after.Value = long.MinValue;
        scan.Parameters.Add(after);
        var size = scan.CreateParameter();
        size.ParameterName = "@size";
        size.Value = BackfillPageSize;
        scan.Parameters.Add(size);

        using var write = connection.CreateCommand();
        write.Transaction = transaction;
        write.CommandText = """UPDATE "ColdArchives" SET "lookup_batch_id" = @batch WHERE "Id" = @id""";
        var batch = write.CreateParameter();
        batch.ParameterName = "@batch";
        batch.DbType = DbType.String;
        write.Parameters.Add(batch);
        var id = write.CreateParameter();
        id.ParameterName = "@id";
        id.DbType = DbType.Int64;
        write.Parameters.Add(id);
        write.Prepare();

        var updated = 0;
        var page = new List<(long Id, string ObjectKey)>(BackfillPageSize);
        while (true)
        {
            page.Clear();
            using (var reader = scan.ExecuteReader())
            {
                while (reader.Read())
                {
                    page.Add((reader.GetInt64(0), reader.GetString(1)));
                }
            }

            foreach (var row in page)
            {
                var lookup = ColdArchiveEntity.FindLookupBatchId(row.ObjectKey);
                if (lookup is not null)
                {
                    batch.Value = lookup;
                    id.Value = row.Id;
                    updated += write.ExecuteNonQuery();
                }
            }

            if (page.Count < BackfillPageSize)
            {
                return updated;
            }

            after.Value = page[^1].Id;
        }
    }
}
