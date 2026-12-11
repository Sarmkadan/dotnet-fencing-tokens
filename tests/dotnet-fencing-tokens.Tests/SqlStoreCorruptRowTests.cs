// Copyright (c) 2026 Vladyslav Zaiets. Licensed under the MIT License.

using System.Globalization;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Time.Testing;

namespace DotnetFencingTokens.Tests;

public class SqlStoreCorruptRowTests : IDisposable
{
    private readonly string _path = Path.Combine(Path.GetTempPath(), $"corrupt-rows-{Guid.NewGuid():N}.db");
    private readonly string _connectionString;
    private readonly FakeTimeProvider _clock = TestTime.NewClock();
    private readonly SqliteLeaseStore _store;

    public SqlStoreCorruptRowTests()
    {
        _connectionString = $"Data Source={_path}";
        _store = new SqliteLeaseStore(_connectionString, timeProvider: _clock);
        _store.EnsureSchemaAsync().GetAwaiter().GetResult();
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        if (File.Exists(_path))
        {
            File.Delete(_path);
        }

        GC.SuppressFinalize(this);
    }

    [Fact]
    public async Task ExpiresAtMaxValue_ReadsAsNeverExpires()
    {
        await WriteRowAsync("forever", "a", 1, long.MaxValue);

        var lease = await _store.GetAsync("forever");

        Assert.NotNull(lease);
        Assert.Equal(DateTimeOffset.MaxValue, lease.ExpiresAt);
        Assert.True(lease.IsHeldAt(_clock.GetUtcNow()));
    }

    [Fact]
    public async Task ExpiresAtMinValue_ReadsAsLongExpired()
    {
        await WriteRowAsync("min", "a", 1, long.MinValue);

        var lease = await _store.GetAsync("min");

        Assert.NotNull(lease);
        Assert.Equal(DateTimeOffset.UnixEpoch, lease.ExpiresAt);
        Assert.False(lease.IsHeldAt(_clock.GetUtcNow()));
    }

    [Fact]
    public async Task ExpiresAtNegative_ReadsAsLongExpired()
    {
        await WriteRowAsync("negative", "a", 1, -5);

        var lease = await _store.GetAsync("negative");

        Assert.NotNull(lease);
        Assert.Equal(DateTimeOffset.UnixEpoch, lease.ExpiresAt);
        Assert.False(lease.IsHeldAt(_clock.GetUtcNow()));
    }

    [Theory]
    [InlineData(0L)]
    [InlineData(-3L)]
    public async Task NonPositiveToken_ThrowsCorruptionNamingLeaseAndColumn(long token)
    {
        await WriteRowAsync("shard-7", "a", token, 1_800_000_000_000);

        var ex = await Assert.ThrowsAsync<LeaseStoreCorruptionException>(() => _store.GetAsync("shard-7"));

        Assert.Contains("shard-7", ex.Message);
        Assert.Contains("token", ex.Message);
        Assert.Contains(token.ToString(CultureInfo.InvariantCulture), ex.Message);
    }

    [Fact]
    public async Task NormalRow_IsReadUnchanged()
    {
        var expiresMs = 1_800_000_000_123;
        await WriteRowAsync("normal", "holder-1", 42, expiresMs);

        var lease = await _store.GetAsync("normal");

        Assert.Equal(new Lease("normal", "holder-1", 42, DateTimeOffset.FromUnixTimeMilliseconds(expiresMs)), lease);
    }

    private async Task WriteRowAsync(string name, string holder, long token, long expiresAtMs)
    {
        await using var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = "INSERT OR REPLACE INTO fencing_leases (name, holder, token, expires_at_ms) VALUES (@name, @holder, @token, @expires)";
        command.Parameters.AddWithValue("@name", name);
        command.Parameters.AddWithValue("@holder", holder);
        command.Parameters.AddWithValue("@token", token);
        command.Parameters.AddWithValue("@expires", expiresAtMs);
        await command.ExecuteNonQueryAsync();
    }
}
