using System.Text.Json;
using DuckDB.NET.Data;
using SData.Store.QueryDsl;
using Xunit;

namespace SData.Store.Tests;

public class QueryDslLiteralMatchTests
{
    [Theory]
    [InlineData("disk%100_", "disk%100_ 文件", "diskXYZ100X")]
    [InlineData(@"C:\logs", @"from C:\logs", "from C:logs")]
    [InlineData("服务超时", "checkout 服务超时", "checkout 服务异常")]
    public async Task Logs_MatchBody_FindsLiteralWithoutTreatingItsCharactersAsWildcards(string needle, string matching, string other)
    {
        const string table = "logs_20200101";
        var day = new DateTimeOffset(2020, 1, 1, 0, 0, 0, TimeSpan.Zero);
        await using var connection = new DuckDBConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = $"CREATE TABLE {table} (id BIGINT, ts TIMESTAMP, service VARCHAR, severity VARCHAR, body VARCHAR, trace_id VARCHAR, span_id VARCHAR, attributes VARCHAR, resource VARCHAR, source VARCHAR)";
        await command.ExecuteNonQueryAsync();
        command.CommandText = $"INSERT INTO {table} (id, ts, body) VALUES (1, TIMESTAMP '2020-01-01 12:00:00', $hit), (2, TIMESTAMP '2020-01-01 12:00:00', $miss)";
        command.Parameters.Add(new DuckDBParameter("hit", matching));
        command.Parameters.Add(new DuckDBParameter("miss", other));
        await command.ExecuteNonQueryAsync();
        command.Parameters.Clear();

        var query = QueryDslCompiler.Compile(new QueryDslModel
        {
            Range = new QueryRange { From = day, To = day.AddDays(1) },
            Filters = [new QueryFilter { Field = "body", Op = "match", Value = JsonSerializer.SerializeToElement(needle) }],
        }, DataDomain.Logs, new ResolvedTables([table], []));
        command.CommandText = query.Sql;
        foreach (var parameter in query.Parameters)
        {
            command.Parameters.Add(parameter);
        }

        await using var reader = await command.ExecuteReaderAsync();
        Assert.True(await reader.ReadAsync());
        Assert.Equal(1, reader.GetInt64(reader.GetOrdinal("id")));
        Assert.False(await reader.ReadAsync());
    }
}
