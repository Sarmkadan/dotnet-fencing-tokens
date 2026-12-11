// Copyright (c) 2026 Vladyslav Zaiets. Licensed under the MIT License.

using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Time.Testing;

namespace DotnetFencingTokens.Tests;

public abstract class LeaseStoreContractTests
{
    private static readonly TimeSpan Ttl = TimeSpan.FromSeconds(10);

    protected FakeTimeProvider Clock { get; } = TestTime.NewClock();

    protected abstract ILeaseStore Store { get; }

    [Fact]
    public async Task TryAcquire_FreshLease_ReturnsTokenOne()
    {
        var lease = await Store.TryAcquireAsync("shard-1", "a", Ttl);
        Assert.NotNull(lease);
        Assert.Equal(1, lease.Token);
        Assert.Equal("a", lease.Holder);
        Assert.Equal(Clock.GetUtcNow() + Ttl, lease.ExpiresAt);
    }

    [Fact]
    public async Task TryAcquire_SubMillisecondDuration_IsStillExclusiveAtSameInstant()
    {
        var first = await Store.TryAcquireAsync("shard-1", "a", TimeSpan.FromTicks(1));
        Assert.NotNull(first);
        Assert.Null(await Store.TryAcquireAsync("shard-1", "b", Ttl));

        Clock.Advance(TimeSpan.FromMilliseconds(1));
        var second = await Store.TryAcquireAsync("shard-1", "b", Ttl);
        Assert.Equal(2, second!.Token);
    }

    [Fact]
    public async Task TryAcquire_FractionalClock_ExpiryIsNotShorterThanRequested()
    {
        Clock.Advance(TimeSpan.FromTicks(5000));
        var lease = await Store.TryAcquireAsync("shard-1", "a", TimeSpan.FromSeconds(10));
        Assert.NotNull(lease);
        Assert.True(lease.ExpiresAt >= Clock.GetUtcNow() + TimeSpan.FromSeconds(10));
    }

    [Fact]
    public async Task TryAcquire_HeldByOther_ReturnsNull()
    {
        await Store.TryAcquireAsync("shard-1", "a", Ttl);
        Assert.Null(await Store.TryAcquireAsync("shard-1", "b", Ttl));
    }

    [Fact]
    public async Task TryAcquire_AfterExpiry_OtherHolderGetsHigherToken()
    {
        var first = await Store.TryAcquireAsync("shard-1", "a", Ttl);
        Clock.Advance(Ttl);
        var second = await Store.TryAcquireAsync("shard-1", "b", Ttl);
        Assert.NotNull(second);
        Assert.Equal(first!.Token + 1, second.Token);
    }

    [Fact]
    public async Task TryAcquire_SameHolderAgain_IncrementsToken()
    {
        var first = await Store.TryAcquireAsync("shard-1", "a", Ttl);
        var again = await Store.TryAcquireAsync("shard-1", "a", Ttl);
        Assert.Equal(first!.Token + 1, again!.Token);
    }

    [Fact]
    public async Task TryAcquire_DifferentNames_AreIndependent()
    {
        Assert.NotNull(await Store.TryAcquireAsync("shard-1", "a", Ttl));
        var other = await Store.TryAcquireAsync("shard-2", "b", Ttl);
        Assert.Equal(1, other!.Token);
    }

    [Fact]
    public async Task TryRenew_LiveLease_ExtendsExpiryAndKeepsToken()
    {
        var lease = await Store.TryAcquireAsync("shard-1", "a", Ttl);
        Clock.Advance(TimeSpan.FromSeconds(4));
        var renewed = await Store.TryRenewAsync(lease!, Ttl);
        Assert.NotNull(renewed);
        Assert.Equal(lease!.Token, renewed.Token);
        Assert.Equal(Clock.GetUtcNow() + Ttl, renewed.ExpiresAt);
    }

    [Fact]
    public async Task TryRenew_FractionalClock_ExpiryIsNotShorterThanRequested()
    {
        var lease = await Store.TryAcquireAsync("shard-1", "a", Ttl);
        Clock.Advance(TimeSpan.FromTicks(5000));
        var renewed = await Store.TryRenewAsync(lease!, TimeSpan.FromSeconds(10));
        Assert.NotNull(renewed);
        Assert.True(renewed.ExpiresAt >= Clock.GetUtcNow() + TimeSpan.FromSeconds(10));
    }

    [Fact]
    public async Task TryRenew_AfterExpiry_Fails()
    {
        var lease = await Store.TryAcquireAsync("shard-1", "a", Ttl);
        Clock.Advance(Ttl);
        Assert.Null(await Store.TryRenewAsync(lease!, Ttl));
    }

    [Fact]
    public async Task TryRenew_PausedLeaderAfterTakeover_FailsAndDoesNotDisturbNewLeader()
    {
        var stale = await Store.TryAcquireAsync("shard-1", "a", Ttl);
        Clock.Advance(Ttl + TimeSpan.FromSeconds(1));
        var fresh = await Store.TryAcquireAsync("shard-1", "b", Ttl);

        Assert.Null(await Store.TryRenewAsync(stale!, Ttl));
        Assert.False(await Store.ReleaseAsync(stale!));

        var current = await Store.GetAsync("shard-1");
        Assert.Equal(fresh, current);
    }

    [Fact]
    public async Task Release_ThenAcquire_TokenStaysMonotonic()
    {
        var first = await Store.TryAcquireAsync("shard-1", "a", Ttl);
        Assert.True(await Store.ReleaseAsync(first!));

        var released = await Store.GetAsync("shard-1");
        Assert.False(released!.IsHeldAt(Clock.GetUtcNow()));
        Assert.Equal(first!.Token, released.Token);

        var second = await Store.TryAcquireAsync("shard-1", "b", Ttl);
        Assert.Equal(first.Token + 1, second!.Token);
    }

    [Fact]
    public async Task Release_WrongToken_ReturnsFalse()
    {
        var lease = await Store.TryAcquireAsync("shard-1", "a", Ttl);
        Assert.False(await Store.ReleaseAsync(lease! with { Token = 99 }));
        Assert.True((await Store.GetAsync("shard-1"))!.IsHeldAt(Clock.GetUtcNow()));
    }

    [Fact]
    public async Task Get_Unknown_ReturnsNull()
    {
        Assert.Null(await Store.GetAsync("nope"));
    }

    [Fact]
    public async Task Takeovers_ProduceStrictlyIncreasingTokens()
    {
        long last = 0;
        for (var i = 0; i < 20; i++)
        {
            var lease = await Store.TryAcquireAsync("shard-1", $"holder-{i % 3}", Ttl);
            Assert.NotNull(lease);
            Assert.True(lease.Token > last);
            last = lease.Token;
            Clock.Advance(Ttl);
        }
    }

    [Fact]
    public async Task SplitBrainRace_ParallelAcquiresOnExpiredLease_ExactlyOneWinner()
    {
        await Store.TryAcquireAsync("shard-1", "old", Ttl);
        Clock.Advance(Ttl);

        var results = await Task.WhenAll(Enumerable.Range(0, 16)
            .Select(i => Task.Run(() => Store.TryAcquireAsync("shard-1", $"candidate-{i}", Ttl))));

        var winners = results.Where(r => r is not null).ToArray();
        Assert.Single(winners);
        Assert.Equal(2, winners[0]!.Token);
    }
}

public sealed class InMemoryLeaseStoreTests : LeaseStoreContractTests
{
    public InMemoryLeaseStoreTests()
    {
        Store = new InMemoryLeaseStore(Clock);
    }

    protected override ILeaseStore Store { get; }
}

public sealed class SqliteLeaseStoreTests : LeaseStoreContractTests, IDisposable
{
    private readonly string _path = Path.Combine(AppContext.BaseDirectory, $"leases-{Guid.NewGuid():N}.db");

    public SqliteLeaseStoreTests()
    {
        var store = new SqliteLeaseStore($"Data Source={_path};Default Timeout=30", timeProvider: Clock);
        store.EnsureSchemaAsync().GetAwaiter().GetResult();
        Store = store;
    }

    protected override ILeaseStore Store { get; }

    [Fact]
    public async Task EnsureSchema_IsIdempotent()
    {
        await ((SqliteLeaseStore)Store).EnsureSchemaAsync();
        Assert.NotNull(await Store.TryAcquireAsync("x", "a", TimeSpan.FromSeconds(1)));
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        File.Delete(_path);
    }
}
