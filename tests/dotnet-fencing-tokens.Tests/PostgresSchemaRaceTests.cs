// Copyright (c) 2026 Vladyslav Zaiets. Licensed under the MIT License.

using Microsoft.Data.Sqlite;
using Npgsql;

namespace DotnetFencingTokens.Tests;

public class PostgresSchemaRaceTests
{
    [Theory]
    [InlineData("23505")]
    [InlineData("42P07")]
    public void IsConcurrentCreateConflict_ConflictSqlState_ReturnsTrue(string sqlState)
    {
        var ex = new PostgresException("conflict", "ERROR", "ERROR", sqlState);

        Assert.True(PostgresLeaseStore.IsConcurrentCreateConflict(ex));
    }

    [Theory]
    [InlineData("42601")]
    public void IsConcurrentCreateConflict_OtherSqlState_ReturnsFalse(string sqlState)
    {
        var ex = new PostgresException("syntax error", "ERROR", "ERROR", sqlState);

        Assert.False(PostgresLeaseStore.IsConcurrentCreateConflict(ex));
    }

    [Fact]
    public void IsConcurrentCreateConflict_NonPostgresException_ReturnsFalse()
    {
        Assert.False(PostgresLeaseStore.IsConcurrentCreateConflict(new InvalidOperationException("boom")));
    }

    [Fact]
    public async Task SqliteEnsureSchema_CalledTwice_Succeeds()
    {
        var path = Path.Combine(Path.GetTempPath(), $"schema-{Guid.NewGuid():N}.db");
        try
        {
            var store = new SqliteLeaseStore($"Data Source={path};Default Timeout=30");

            await store.EnsureSchemaAsync();
            await store.EnsureSchemaAsync();

            Assert.NotNull(await store.TryAcquireAsync("x", "a", TimeSpan.FromSeconds(1)));
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            File.Delete(path);
        }
    }
}
