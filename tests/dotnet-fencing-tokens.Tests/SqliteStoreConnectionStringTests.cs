// Copyright (c) 2026 Vladyslav Zaiets. Licensed under the MIT License.

namespace DotnetFencingTokens.Tests;

public class SqliteStoreConnectionStringTests
{
    [Theory]
    [InlineData("Data Source=:memory:")]
    [InlineData("Data Source=x.db;Mode=ReadOnly")]
    [InlineData("Data Source=")]
    [InlineData("Data Source=:memory:;Cache=Private")]
    public void Ctor_PrivateOrReadOnlyConnectionString_ThrowsArgumentException(string connectionString)
    {
        var ex = Assert.Throws<ArgumentException>(() => new SqliteLeaseStore(connectionString));

        Assert.Equal("connectionString", ex.ParamName);
    }

    [Fact]
    public void Ctor_FileDatabase_IsAccepted()
    {
        var path = Path.Combine(Path.GetTempPath(), $"leases-{Guid.NewGuid():N}.db");

        var ex = Record.Exception(() => new SqliteLeaseStore($"Data Source={path}"));

        Assert.Null(ex);
    }

    [Theory]
    [InlineData("Data Source=file:shared1?mode=memory&cache=shared")]
    [InlineData("Data Source=shared2;Mode=Memory;Cache=Shared")]
    public void Ctor_NamedSharedCacheInMemoryDatabase_IsAccepted(string connectionString)
    {
        var ex = Record.Exception(() => new SqliteLeaseStore(connectionString));

        Assert.Null(ex);
    }

    [Fact]
    public void Ctor_MalformedConnectionString_ThrowsArgumentExceptionNamingParameter()
    {
        var ex = Assert.Throws<ArgumentException>(() => new SqliteLeaseStore("not a connection string"));

        Assert.Equal("connectionString", ex.ParamName);
    }
}
