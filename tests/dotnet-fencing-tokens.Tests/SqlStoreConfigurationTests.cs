// Copyright (c) 2026 Vladyslav Zaiets. Licensed under the MIT License.

using Npgsql;

namespace DotnetFencingTokens.Tests;

public class SqlStoreConfigurationTests
{
    [Theory]
    [InlineData("leases; DROP TABLE users")]
    [InlineData("1leases")]
    [InlineData("a.b.c")]
    [InlineData("fencing_leases\n")]
    [InlineData("leases\r\n")]
    [InlineData("schema.\n")]
    [InlineData(" leases")]
    [InlineData("leases ")]
    [InlineData("sch ema.leases")]
    [InlineData("\"leases\"")]
    public void Ctor_InvalidTableName_Throws(string tableName)
    {
        Assert.Throws<ArgumentException>(() => new SqliteLeaseStore("Data Source=file:config-tests?mode=memory&cache=shared", tableName));
    }

    [Fact]
    public void Ctor_TableNamePartLongerThan63_Throws()
    {
        foreach (var tableName in new[] { new string('a', 64), "s." + new string('a', 64) })
        {
            var ex = Assert.Throws<ArgumentException>(() => new SqliteLeaseStore("Data Source=file:config-tests?mode=memory&cache=shared", tableName));

            Assert.Equal("tableName", ex.ParamName);
        }
    }

    [Fact]
    public void Ctor_TableNamePartOf63_IsAccepted()
    {
        var plain = new string('a', 63);
        var qualified = new string('s', 63) + "." + new string('t', 63);

        Assert.Equal(plain, new SqliteLeaseStore("Data Source=file:config-tests?mode=memory&cache=shared", plain).TableName);
        Assert.Equal(qualified, new SqliteLeaseStore("Data Source=file:config-tests?mode=memory&cache=shared", qualified).TableName);
    }

    [Fact]
    public void Ctor_InvalidTableName_MessageIsBounded()
    {
        var tableName = new string('x', 5000) + ";";

        var ex = Assert.Throws<ArgumentException>(() => new SqliteLeaseStore("Data Source=file:config-tests?mode=memory&cache=shared", tableName));

        Assert.True(ex.Message.Length < 300, $"Message length was {ex.Message.Length}.");
    }

    [Fact]
    public void Ctor_RandomNames_AcceptedOnlyWhenPlainIdentifier()
    {
        const string alphabet = "aZ09_.;'\"- \n";
        var random = new Random(42);

        for (var i = 0; i < 2000; i++)
        {
            var length = random.Next(1, 21);
            var chars = new char[length];
            for (var j = 0; j < length; j++)
            {
                chars[j] = alphabet[random.Next(alphabet.Length)];
            }

            var name = new string(chars);
            var accepted = TryConstruct(name);

            Assert.True(accepted == IsPlainIdentifier(name), $"Mismatch for name '{name.Replace("\n", "\\n", StringComparison.Ordinal)}': accepted={accepted}.");
        }
    }

    private static bool TryConstruct(string tableName)
    {
        try
        {
            _ = new SqliteLeaseStore("Data Source=file:config-tests?mode=memory&cache=shared", tableName);
            return true;
        }
        catch (ArgumentException)
        {
            return false;
        }
    }

    private static bool IsPlainIdentifier(string name)
    {
        var parts = name.Split('.');
        if (parts.Length is not (1 or 2))
        {
            return false;
        }

        return parts.All(part =>
            part.Length > 0
            && (char.IsAsciiLetter(part[0]) || part[0] == '_')
            && part.All(c => char.IsAsciiLetterOrDigit(c) || c == '_'));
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
