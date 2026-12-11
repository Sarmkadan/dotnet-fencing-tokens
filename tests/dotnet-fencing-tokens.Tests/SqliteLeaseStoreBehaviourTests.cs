// Copyright (c) 2026 Vladyslav Zaiets. Licensed under the MIT License.

using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Time.Testing;

namespace DotnetFencingTokens.Tests;

public class SqliteLeaseStoreBehaviourTests : IDisposable
{
    private static readonly TimeSpan Ttl = TimeSpan.FromSeconds(10);

    private readonly FakeTimeProvider _clock = TestTime.NewClock();
    private readonly string _path = Path.Combine(AppContext.BaseDirectory, $"sqlite-behaviour-{Guid.NewGuid():N}.db");
    private readonly string _connectionString;

    public SqliteLeaseStoreBehaviourTests()
    {
        _connectionString = $"Data Source={_path};Default Timeout=30";
    }

    public static TheoryData<string> SpecialNames => new()
    {
        "o'brien",
        "x\"; DROP TABLE fencing_leases; --",
        "заказы/шард-7",
        "🔒lock",
        "  spaced  ",
        "UPPER",
        new string('L', 200),
    };

    [Fact]
    public async Task Token_SurvivesNewStoreInstanceOnSameFile()
    {
        var first = new SqliteLeaseStore(_connectionString, timeProvider: _clock);
        await first.EnsureSchemaAsync();
        var acquired = await first.TryAcquireAsync("shard-1", "a", Ttl);
        Assert.Equal(1, acquired!.Token);
        Assert.True(await first.ReleaseAsync(acquired));

        SqliteConnection.ClearAllPools();
        var restarted = new SqliteLeaseStore(_connectionString, timeProvider: _clock);
        var second = await restarted.TryAcquireAsync("shard-1", "b", Ttl);

        Assert.Equal(2, second!.Token);
        var seen = await first.GetAsync("shard-1");
        Assert.Equal("b", seen!.Holder);
        Assert.Equal(2, seen.Token);
    }

    [Fact]
    public async Task Token_SurvivesReleaseAndExpiryCycles()
    {
        var store = new SqliteLeaseStore(_connectionString, timeProvider: _clock);
        await store.EnsureSchemaAsync();

        for (var cycle = 1; cycle <= 10; cycle++)
        {
            var lease = await store.TryAcquireAsync("shard-1", "a", Ttl);
            Assert.NotNull(lease);
            Assert.Equal(cycle, lease.Token);

            if (cycle % 2 == 1)
            {
                Assert.True(await store.ReleaseAsync(lease));
            }
            else
            {
                _clock.Advance(Ttl);
            }
        }
    }

    [Fact]
    public async Task CustomTableName_IsCreatedAndUsed()
    {
        var store = new SqliteLeaseStore(_connectionString, "my_leases", _clock);
        await store.EnsureSchemaAsync();
        Assert.NotNull(await store.TryAcquireAsync("shard-1", "a", Ttl));

        await using var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync();
        Assert.Equal(1L, await ScalarAsync(connection, "SELECT COUNT(*) FROM my_leases"));
        Assert.Equal(0L, await ScalarAsync(connection,
            "SELECT COUNT(*) FROM sqlite_master WHERE type = 'table' AND name = 'fencing_leases'"));
    }

    [Fact]
    public async Task SchemaQualifiedName_MainSchema_Works()
    {
        var store = new SqliteLeaseStore(_connectionString, "main.leases", _clock);
        await store.EnsureSchemaAsync();

        var lease = await store.TryAcquireAsync("shard-1", "a", Ttl);
        Assert.NotNull(lease);
        Assert.NotNull(await store.TryRenewAsync(lease, Ttl));
        Assert.True(await store.ReleaseAsync(lease));
        var current = await store.GetAsync("shard-1");
        Assert.Equal("", current!.Holder);
        Assert.Equal(1, current.Token);
    }

    [Fact]
    public async Task TwoTablesInOneDatabase_AreIndependent()
    {
        var t1 = new SqliteLeaseStore(_connectionString, "t1", _clock);
        var t2 = new SqliteLeaseStore(_connectionString, "t2", _clock);
        await t1.EnsureSchemaAsync();
        await t2.EnsureSchemaAsync();

        var inT1 = await t1.TryAcquireAsync("job", "a", Ttl);
        var inT2 = await t2.TryAcquireAsync("job", "b", Ttl);

        Assert.Equal(1, inT1!.Token);
        Assert.Equal(1, inT2!.Token);
        Assert.Equal("a", (await t1.GetAsync("job"))!.Holder);
        Assert.Equal("b", (await t2.GetAsync("job"))!.Holder);
    }

    [Theory]
    [MemberData(nameof(SpecialNames))]
    public async Task LeaseNames_WithSpecialCharacters_RoundTrip(string name)
    {
        var store = new SqliteLeaseStore(_connectionString, timeProvider: _clock);
        await store.EnsureSchemaAsync();

        var acquired = await store.TryAcquireAsync(name, "holder", Ttl);
        Assert.NotNull(acquired);
        Assert.Equal(1, acquired.Token);

        var read = await store.GetAsync(name);
        Assert.NotNull(read);
        Assert.Equal("holder", read.Holder);
        Assert.Equal(1, read.Token);

        await using var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync();
        Assert.Equal(1L, await ScalarAsync(connection,
            "SELECT COUNT(*) FROM sqlite_master WHERE type = 'table' AND name = 'fencing_leases'"));
    }

    [Fact]
    public async Task LeaseNames_DifferingOnlyInCase_AreDistinctLeases()
    {
        var store = new SqliteLeaseStore(_connectionString, timeProvider: _clock);
        await store.EnsureSchemaAsync();

        var upper = await store.TryAcquireAsync("UPPER", "a", Ttl);
        var lower = await store.TryAcquireAsync("upper", "b", Ttl);

        Assert.Equal(1, upper!.Token);
        Assert.Equal(1, lower!.Token);
        Assert.Equal("a", (await store.GetAsync("UPPER"))!.Holder);
        Assert.Equal("b", (await store.GetAsync("upper"))!.Holder);
    }

    [Fact]
    public async Task HolderComparison_IsCaseSensitive()
    {
        var store = new SqliteLeaseStore(_connectionString, timeProvider: _clock);
        await store.EnsureSchemaAsync();
        Assert.NotNull(await store.TryAcquireAsync("shard-1", "Node", Ttl));

        Assert.Null(await store.TryAcquireAsync("shard-1", "node", Ttl));
    }

    [Fact]
    public async Task MissingSchema_TryAcquire_ThrowsSqliteException()
    {
        var store = new SqliteLeaseStore(_connectionString, timeProvider: _clock);

        var ex = await Assert.ThrowsAsync<SqliteException>(() => store.TryAcquireAsync("shard-1", "a", Ttl));

        Assert.Contains("no such table", ex.Message);
    }

    [Fact]
    public void Ctor_EmptyConnectionString_ThrowsArgumentException()
    {
        Assert.Throws<ArgumentException>(() => new SqliteLeaseStore(""));
    }

    [Fact]
    public void PostgresCtor_NullDataSource_ThrowsArgumentNullException()
    {
        Assert.Throws<ArgumentNullException>(() => new PostgresLeaseStore(null!));
    }

    [Fact]
    public async Task ExpiresAt_RoundTripsWithMillisecondPrecision()
    {
        _clock.Advance(TimeSpan.FromMilliseconds(1234));
        var store = new SqliteLeaseStore(_connectionString, timeProvider: _clock);
        await store.EnsureSchemaAsync();
        var expected = _clock.GetUtcNow() + TimeSpan.FromMilliseconds(2500);

        await store.TryAcquireAsync("shard-1", "a", TimeSpan.FromMilliseconds(2500));

        var read = await store.GetAsync("shard-1");
        Assert.Equal(expected, read!.ExpiresAt);
        Assert.Equal(TimeSpan.Zero, read.ExpiresAt.Offset);
    }

    private static async Task<long> ScalarAsync(SqliteConnection connection, string sql)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        return (long)(await command.ExecuteScalarAsync())!;
    }

    public void Dispose()
    {
        GC.SuppressFinalize(this);
        SqliteConnection.ClearAllPools();
        File.Delete(_path);
    }
}
