// Copyright (c) 2026 Vladyslav Zaiets. Licensed under the MIT License.

using Npgsql;

namespace DotnetFencingTokens.Tests;

public class SqlStoreConfigurationTests
{
    [Theory]
    [InlineData("leases; DROP TABLE users")]
    [InlineData("1leases")]
    [InlineData("a.b.c")]
    public void Ctor_InvalidTableName_Throws(string tableName)
    {
        Assert.Throws<ArgumentException>(() => new SqliteLeaseStore("Data Source=:memory:", tableName));
    }

    [Fact]
    public void PostgresStore_SchemaQualifiedTable_UsesItInEveryStatement()
    {
        using var dataSource = NpgsqlDataSource.Create("Host=127.0.0.1;Database=unused");
        var store = new PostgresLeaseStore(dataSource, "locks.fencing_leases");

        Assert.Contains("locks.fencing_leases", store.CreateTableSql, StringComparison.Ordinal);
        Assert.Contains("locks.fencing_leases.token + 1", store.AcquireSql, StringComparison.Ordinal);
        Assert.Contains("AND token = @token", store.RenewSql, StringComparison.Ordinal);
        Assert.Contains("AND token = @token", store.ReleaseSql, StringComparison.Ordinal);
    }
}
