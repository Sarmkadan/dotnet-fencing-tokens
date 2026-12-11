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
    public async Task TryAcquire_SubSecondDuration_RoundTripsWithinOneMillisecond()
    {
        var duration = TimeSpan.FromMilliseconds(1500);
        await Store.TryAcquireAsync("shard-1", "a", duration);

        var stored = await Store.GetAsync("shard-1");
        var drift = stored!.ExpiresAt - (Clock.GetUtcNow() + duration);
        Assert.True(Math.Abs(drift.TotalMilliseconds) <= 1, $"ExpiresAt drifted by {drift.TotalMilliseconds} ms");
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
    public async Task Expiry_AtExactInstant_LeaseIsTakeableAndNotRenewable()
    {
        var old = await Store.TryAcquireAsync("shard-1", "a", Ttl);
        Clock.Advance(Ttl);

        Assert.Null(await Store.TryRenewAsync(old!, Ttl));
        var next = await Store.TryAcquireAsync("shard-1", "b", Ttl);
        Assert.NotNull(next);
        Assert.Equal(2, next.Token);
    }

    [Fact]
    public async Task Expiry_OneMillisecondBeforeExpiry_LeaseIsStillHeld()
    {
        var lease = await Store.TryAcquireAsync("shard-1", "a", Ttl);
        Clock.Advance(Ttl - TimeSpan.FromMilliseconds(1));

        Assert.Null(await Store.TryAcquireAsync("shard-1", "b", Ttl));
        Assert.NotNull(await Store.TryRenewAsync(lease!, Ttl));
    }

    [Fact]
    public async Task TryRenew_UnknownName_ReturnsNull()
    {
        var ghost = new Lease("never-existed", "a", 1, Clock.GetUtcNow() + Ttl);
        Assert.Null(await Store.TryRenewAsync(ghost, Ttl));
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
    public async Task Release_SnapshotOfReleasedLease_ReturnsFalseAndKeepsExpiry()
    {
        var lease = await Store.TryAcquireAsync("shard-1", "a", Ttl);
        Assert.True(await Store.ReleaseAsync(lease!));

        var released = await Store.GetAsync("shard-1");
        Clock.Advance(TimeSpan.FromSeconds(5));
        Assert.False(await Store.ReleaseAsync(released!));

        var current = await Store.GetAsync("shard-1");
        Assert.Equal(released!.ExpiresAt, current!.ExpiresAt);
    }

    [Fact]
    public async Task Release_Twice_SecondCallReturnsFalse()
    {
        var lease = await Store.TryAcquireAsync("shard-1", "a", Ttl);
        Assert.True(await Store.ReleaseAsync(lease!));
        Assert.False(await Store.ReleaseAsync(lease!));
    }

    [Fact]
    public async Task Release_LeaseWithEmptyName_ThrowsArgumentException()
    {
        await Assert.ThrowsAsync<ArgumentException>(() => Store.ReleaseAsync(new Lease("", "a", 1, Clock.GetUtcNow())));
    }

    [Fact]
    public async Task Release_NullLease_ThrowsArgumentNullException()
    {
        await Assert.ThrowsAsync<ArgumentNullException>(() => Store.ReleaseAsync(null!));
    }

    [Fact]
    public async Task Release_ByOtherHolderSameToken_ReturnsFalse()
    {
        var lease = await Store.TryAcquireAsync("shard-1", "a", Ttl);
        Assert.False(await Store.ReleaseAsync(lease! with { Holder = "b" }));
        Assert.True((await Store.GetAsync("shard-1"))!.IsHeldAt(Clock.GetUtcNow()));
    }

    [Fact]
    public async Task Release_ExpiredButNotTakenOver_ReturnsTrueAndTokenKept()
    {
        var lease = await Store.TryAcquireAsync("shard-1", "a", Ttl);
        Clock.Advance(Ttl);
        Assert.True(await Store.ReleaseAsync(lease!));
        Assert.Equal(lease!.Token, (await Store.GetAsync("shard-1"))!.Token);
    }

    [Fact]
    public async Task Release_ExpiredButNotTakenOver_LeaseReadsAsUnheld()
    {
        var lease = await Store.TryAcquireAsync("shard-1", "a", Ttl);
        Clock.Advance(Ttl);
        Assert.True(await Store.ReleaseAsync(lease!));

        var stored = await Store.GetAsync("shard-1");
        Assert.Equal(string.Empty, stored!.Holder);
        Assert.False(stored.IsHeldAt(Clock.GetUtcNow()));
    }

    [Theory]
    [InlineData("TryAcquire")]
    [InlineData("TryRenew")]
    [InlineData("Release")]
    [InlineData("Get")]
    public async Task AllOperations_PreCancelledToken_ThrowOperationCanceled(string operation)
    {
        var detached = new Lease("shard-1", "a", 1, Clock.GetUtcNow() + Ttl);
        var canceled = new CancellationToken(canceled: true);
        Func<CancellationToken, Task> act = operation switch
        {
            "TryAcquire" => ct => Store.TryAcquireAsync("shard-1", "a", Ttl, ct),
            "TryRenew" => ct => Store.TryRenewAsync(detached, Ttl, ct),
            "Release" => ct => Store.ReleaseAsync(detached, ct),
            "Get" => ct => Store.GetAsync("shard-1", ct),
            _ => throw new ArgumentOutOfRangeException(nameof(operation), operation, null),
        };

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => act(canceled));
        Assert.Null(await Store.GetAsync("shard-1"));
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

    [Fact]
    public async Task TryAcquire_NullName_ThrowsArgumentNullException()
    {
        await Assert.ThrowsAsync<ArgumentNullException>(() => Store.TryAcquireAsync(null!, "a", Ttl));
    }

    [Fact]
    public async Task TryAcquire_EmptyName_ThrowsArgumentException()
    {
        await Assert.ThrowsAsync<ArgumentException>(() => Store.TryAcquireAsync("", "a", Ttl));
    }

    [Fact]
    public async Task TryAcquire_NullHolder_ThrowsArgumentNullException()
    {
        await Assert.ThrowsAsync<ArgumentNullException>(() => Store.TryAcquireAsync("shard-1", null!, Ttl));
    }

    [Fact]
    public async Task TryAcquire_EmptyHolder_ThrowsArgumentException()
    {
        await Assert.ThrowsAsync<ArgumentException>(() => Store.TryAcquireAsync("shard-1", "", Ttl));
    }

    [Theory]
    [InlineData(0L)]
    [InlineData(-1L)]
    [InlineData(-TimeSpan.TicksPerHour)]
    public async Task TryAcquire_NonPositiveDuration_ThrowsArgumentOutOfRangeException(long ticks)
    {
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => Store.TryAcquireAsync("shard-1", "a", TimeSpan.FromTicks(ticks)));
    }

    [Fact]
    public async Task TryRenew_NullLease_ThrowsArgumentNullException()
    {
        await Assert.ThrowsAsync<ArgumentNullException>(() => Store.TryRenewAsync(null!, Ttl));
    }

    [Theory]
    [InlineData("x'; DROP TABLE fencing_leases;--", "h'; DELETE FROM fencing_leases;--", "x'; DROP TABLE fencing_leases;-")]
    [InlineData("a\"b", "c\"d", "a\"c")]
    [InlineData("50%_off", "100%_x", "50Zoff")]
    public async Task TryAcquire_InjectionLikeNamesAndHolders_RoundTripUnchanged(string name, string holder, string otherName)
    {
        var lease = await Store.TryAcquireAsync(name, holder, Ttl);
        Assert.NotNull(lease);
        Assert.Equal(1, lease.Token);

        var otherLease = await Store.TryAcquireAsync(otherName, "other", Ttl);
        Assert.NotNull(otherLease);
        Assert.Equal(1, otherLease.Token);

        var stored = await Store.GetAsync(name);
        Assert.NotNull(stored);
        Assert.Equal(name, stored.Name);
        Assert.Equal(holder, stored.Holder);
        Assert.Equal(1, stored.Token);

        var storedOther = await Store.GetAsync(otherName);
        Assert.NotNull(storedOther);
        Assert.Equal(otherName, storedOther.Name);
        Assert.Equal("other", storedOther.Holder);
    }

    [Fact]
    public async Task TryAcquire_NamesDifferingByCaseOrNormalization_AreIndependentLeases()
    {
        // Precomposed U+00E9 and decomposed 'e' + U+0301 render identically but are different strings.
        // The stores compare names ordinally, so each spelling must get its own lease with token 1.
        var names = new[] { "Shard", "shard", "caf\u00E9", "cafe\u0301" };

        var leases = new List<Lease>();
        for (var i = 0; i < names.Length; i++)
        {
            var lease = await Store.TryAcquireAsync(names[i], $"holder-{i}", Ttl);
            Assert.NotNull(lease);
            Assert.Equal(1, lease.Token);
            leases.Add(lease);
        }

        for (var i = 0; i < names.Length; i++)
        {
            var stored = await Store.GetAsync(names[i]);
            Assert.NotNull(stored);
            Assert.Equal(names[i], stored.Name);
            Assert.Equal($"holder-{i}", stored.Holder);
        }
    }

    [Fact]
    public async Task TryAcquire_NonAsciiHolder_RoundTripsAndCanRenew()
    {
        var lease = await Store.TryAcquireAsync("shard-1", "жук-🚀", Ttl);
        Assert.NotNull(lease);
        Assert.Equal("жук-🚀", lease.Holder);

        var stored = await Store.GetAsync("shard-1");
        Assert.Equal("жук-🚀", stored!.Holder);

        var renewed = await Store.TryRenewAsync(lease, Ttl);
        Assert.NotNull(renewed);
        Assert.Equal(lease.Token, renewed.Token);
    }

    [Fact]
    public async Task TryAcquire_200CharacterNameAndHolder_RoundTrip()
    {
        var name = new string('N', 200);
        var holder = new string('H', 200);

        var lease = await Store.TryAcquireAsync(name, holder, Ttl);
        Assert.NotNull(lease);
        Assert.Equal(1, lease.Token);

        var stored = await Store.GetAsync(name);
        Assert.NotNull(stored);
        Assert.Equal(name, stored.Name);
        Assert.Equal(holder, stored.Holder);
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
