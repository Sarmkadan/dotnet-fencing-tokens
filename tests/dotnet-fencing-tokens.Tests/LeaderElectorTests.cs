// Copyright (c) 2026 Vladyslav Zaiets. Licensed under the MIT License.

using Microsoft.Data.Sqlite;

namespace DotnetFencingTokens.Tests;

public class LeaderElectorTests
{
    private static readonly TimeSpan Step = TimeSpan.FromMilliseconds(500);

    [Fact]
    public async Task RunWhenLeader_WorkCompletes_LeaseIsReleasedAndEventsPublished()
    {
        var clock = TestTime.NewClock();
        var store = new InMemoryLeaseStore(clock);
        var elector = new LeaderElector(store, TestTime.Options("a"), clock);
        using var watchCts = new CancellationTokenSource();
        var events = elector.WatchAsync(watchCts.Token);

        long seenToken = 0;
        await elector.RunWhenLeaderAsync("job", ctx => { seenToken = ctx.FencingToken; return Task.CompletedTask; });

        Assert.Equal(1, seenToken);
        Assert.False((await store.GetAsync("job"))!.IsHeldAt(clock.GetUtcNow()));

        var kinds = new List<LeadershipChangeKind>();
        await foreach (var change in events)
        {
            kinds.Add(change.Kind);
            if (kinds.Count == 2)
            {
                break;
            }
        }

        Assert.Equal([LeadershipChangeKind.Acquired, LeadershipChangeKind.Released], kinds);
    }

    [Fact]
    public async Task TwoCandidates_OnlyOneRunsWorkWhileRenewalsSucceed()
    {
        var clock = TestTime.NewClock();
        var store = new InMemoryLeaseStore(clock);
        var active = 0;
        var maxActive = 0;
        var entered = 0;
        using var cts = new CancellationTokenSource();

        async Task Work(CancellationToken ct)
        {
            var now = Interlocked.Increment(ref active);
            Interlocked.Increment(ref entered);
            InterlockedMax(ref maxActive, now);
            try
            {
                await Task.Delay(Timeout.Infinite, ct);
            }
            finally
            {
                Interlocked.Decrement(ref active);
            }
        }

        var a = new LeaderElector(store, TestTime.Options("a"), clock).RunWhenLeaderAsync("job", Work, cts.Token);
        var b = new LeaderElector(store, TestTime.Options("b"), clock).RunWhenLeaderAsync("job", Work, cts.Token);

        await TestTime.PumpForAsync(clock, TimeSpan.FromSeconds(60), Step);
        Assert.Equal(1, Volatile.Read(ref entered));
        Assert.Equal(1, maxActive);

        await cts.CancelAsync();
        await Task.WhenAll(a, b).WaitAsync(TimeSpan.FromSeconds(10));
    }

    [Fact]
    public async Task PausedLeader_StepsDownBeforeStoreExpiry_AndFollowerTakesOverWithHigherToken()
    {
        var clock = TestTime.NewClock();
        var inner = new InMemoryLeaseStore(clock);
        var faultyA = new FaultyLeaseStore(inner);
        var options = TestTime.Options("a");
        var electorA = new LeaderElector(faultyA, options, clock);
        var electorB = new LeaderElector(inner, TestTime.Options("b"), clock);
        using var cts = new CancellationTokenSource();
        var changes = electorA.WatchAsync(cts.Token).GetAsyncEnumerator(cts.Token);

        long tokenA = 0, tokenB = 0;
        var aCancelled = false;
        var runA = electorA.RunWhenLeaderAsync("job", async ctx =>
        {
            tokenA = ctx.FencingToken;
            try
            {
                await Task.Delay(Timeout.Infinite, ctx.CancellationToken);
            }
            finally
            {
                aCancelled = true;
            }
        }, cts.Token);
        await TestTime.PumpUntilAsync(clock, () => tokenA != 0, Step);
        var expiry = (await inner.GetAsync("job"))!.ExpiresAt;

        faultyA.FailRenew = true;
        faultyA.FailAcquire = true;
        var runB = electorB.RunWhenLeaderAsync("job", async ctx =>
        {
            tokenB = ctx.FencingToken;
            await Task.Delay(Timeout.Infinite, ctx.CancellationToken);
        }, cts.Token);

        await TestTime.PumpUntilAsync(clock, () => aCancelled, TimeSpan.FromMilliseconds(100), 1000);
        Assert.True(clock.GetUtcNow() <= expiry - options.ClockSkewMargin + TimeSpan.FromMilliseconds(200));
        Assert.Equal(0, tokenB);

        await TestTime.PumpUntilAsync(clock, () => tokenB != 0, Step);
        Assert.True(tokenB > tokenA);

        Assert.True(await changes.MoveNextAsync());
        Assert.Equal(LeadershipChangeKind.Acquired, changes.Current.Kind);
        Assert.True(await changes.MoveNextAsync());
        Assert.Equal(LeadershipChangeKind.Lost, changes.Current.Kind);

        var validator = new FencingTokenValidator();
        validator.EnsureFresh(tokenB);
        Assert.Throws<StaleFencingTokenException>(() => validator.EnsureFresh(tokenA));

        await cts.CancelAsync();
        await Task.WhenAll(runA, runB).WaitAsync(TimeSpan.FromSeconds(10));
        await changes.DisposeAsync();
    }

    [Fact]
    public async Task GcPause_LeaseExpiresWithoutRenewal_StaleWriteIsRejected()
    {
        var clock = TestTime.NewClock();
        var store = new InMemoryLeaseStore(clock);
        using var resource = new FencedResource<List<string>>([]);

        var paused = await store.TryAcquireAsync("job", "a", TimeSpan.FromSeconds(10));
        clock.Advance(TimeSpan.FromSeconds(30));
        var fresh = await store.TryAcquireAsync("job", "b", TimeSpan.FromSeconds(10));
        await resource.UseAsync(fresh!.Token, (l, _) => { l.Add("b"); return Task.CompletedTask; });

        await Assert.ThrowsAsync<StaleFencingTokenException>(() =>
            resource.UseAsync(paused!.Token, (l, _) => { l.Add("a"); return Task.CompletedTask; }));
    }

    [Fact]
    public async Task LeaseStolen_RenewFails_WorkCancelledAndLeadershipRegained()
    {
        var clock = TestTime.NewClock();
        var store = new InMemoryLeaseStore(clock);
        var elector = new LeaderElector(store, TestTime.Options("a"), clock);
        using var cts = new CancellationTokenSource();
        var tokens = new List<long>();

        var run = elector.RunWhenLeaderAsync("job", async ctx =>
        {
            lock (tokens)
            {
                tokens.Add(ctx.FencingToken);
            }

            await Task.Delay(Timeout.Infinite, ctx.CancellationToken);
        }, cts.Token);
        await TestTime.PumpUntilAsync(clock, () => tokens.Count == 1, Step);

        var current = await store.GetAsync("job");
        await store.ReleaseAsync(current!);
        var intruder = await store.TryAcquireAsync("job", "intruder", TimeSpan.FromSeconds(3));
        Assert.NotNull(intruder);

        await TestTime.PumpUntilAsync(clock, () => { lock (tokens) { return tokens.Count == 2; } }, Step);
        Assert.True(tokens[1] > intruder.Token);

        await cts.CancelAsync();
        await run.WaitAsync(TimeSpan.FromSeconds(10));
    }

    [Fact]
    public async Task Cancellation_GracefulStepDown_ReleasesLeaseSoFollowerNeedNotWaitForExpiry()
    {
        var clock = TestTime.NewClock();
        var store = new InMemoryLeaseStore(clock);
        var elector = new LeaderElector(store, TestTime.Options("a"), clock);
        using var cts = new CancellationTokenSource();
        var started = new TaskCompletionSource();

        var run = elector.RunWhenLeaderAsync("job", async ct =>
        {
            started.TrySetResult();
            await Task.Delay(Timeout.Infinite, ct);
        }, cts.Token);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(10));

        await cts.CancelAsync();
        await run.WaitAsync(TimeSpan.FromSeconds(10));

        var next = await store.TryAcquireAsync("job", "b", TimeSpan.FromSeconds(10));
        Assert.Equal(2, next!.Token);
    }

    [Fact]
    public async Task WorkThrows_ExceptionPropagates_AndLeaseReleased()
    {
        var clock = TestTime.NewClock();
        var store = new InMemoryLeaseStore(clock);
        var elector = new LeaderElector(store, TestTime.Options("a"), clock);

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            elector.RunWhenLeaderAsync("job", (CancellationToken _) => throw new InvalidOperationException("boom")));

        Assert.Equal(string.Empty, (await store.GetAsync("job"))!.Holder);
    }

    [Fact]
    public async Task StoreUnavailable_DuringAcquire_ElectorRetriesUntilItBecomesLeader()
    {
        var clock = TestTime.NewClock();
        var store = new FaultyLeaseStore(new InMemoryLeaseStore(clock)) { FailAcquire = true };
        var elector = new LeaderElector(store, TestTime.Options("a"), clock);
        var ran = false;

        var run = elector.RunWhenLeaderAsync("job", (CancellationToken _) => { ran = true; return Task.CompletedTask; });
        await TestTime.PumpUntilAsync(clock, () => Volatile.Read(ref store.AcquireAttempts) >= 3, Step);
        Assert.False(ran);

        store.FailAcquire = false;
        await TestTime.PumpUntilAsync(clock, () => run.IsCompleted, Step);
        await run;
        Assert.True(ran);
    }

    [Fact]
    public async Task TransientRenewFailure_WithinMargin_DoesNotLoseLeadership()
    {
        var clock = TestTime.NewClock();
        var store = new FaultyLeaseStore(new InMemoryLeaseStore(clock));
        var elector = new LeaderElector(store, TestTime.Options("a"), clock);
        using var cts = new CancellationTokenSource();
        var entered = 0;
        var cancelled = false;

        var run = elector.RunWhenLeaderAsync("job", async ct =>
        {
            Interlocked.Increment(ref entered);
            try
            {
                await Task.Delay(Timeout.Infinite, ct);
            }
            finally
            {
                cancelled = true;
            }
        }, cts.Token);
        await TestTime.PumpUntilAsync(clock, () => entered == 1, Step);

        store.FailRenew = true;
        await TestTime.PumpForAsync(clock, TimeSpan.FromSeconds(4), Step);
        store.FailRenew = false;
        await TestTime.PumpForAsync(clock, TimeSpan.FromSeconds(30), Step);

        Assert.False(cancelled);
        Assert.Equal(1, entered);
        await cts.CancelAsync();
        await run.WaitAsync(TimeSpan.FromSeconds(10));
    }

    [Fact]
    public async Task RenewFailure_RetriedWithinRetryIntervalQuarter_NotAfterRenewInterval()
    {
        var clock = TestTime.NewClock();
        var store = new FaultyLeaseStore(new InMemoryLeaseStore(clock));
        var options = TestTime.Options("a");
        var elector = new LeaderElector(store, options, clock);
        using var cts = new CancellationTokenSource();
        var entered = 0;
        var cancelled = false;

        var run = elector.RunWhenLeaderAsync("job", async ct =>
        {
            Interlocked.Increment(ref entered);
            try
            {
                await Task.Delay(Timeout.Infinite, ct);
            }
            finally
            {
                cancelled = true;
            }
        }, cts.Token);
        await TestTime.PumpUntilAsync(clock, () => entered == 1, Step);

        // Fine-grained pumping: the failing and retrying renewals are each observed within one 10 ms step.
        var fine = TimeSpan.FromMilliseconds(10);
        store.FailRenew = true;
        await TestTime.PumpUntilAsync(clock, () => Volatile.Read(ref store.RenewAttempts) == 1, fine, 1000);
        var failedAt = clock.GetUtcNow();
        store.FailRenew = false;
        await TestTime.PumpUntilAsync(clock, () => Volatile.Read(ref store.RenewAttempts) == 2, fine, 1000);
        var retriedAt = clock.GetUtcNow();

        Assert.True(retriedAt - failedAt <= options.RetryInterval / 4 + TimeSpan.FromMilliseconds(20));
        Assert.False(cancelled);
        Assert.Equal(1, entered);

        await cts.CancelAsync();
        await run.WaitAsync(TimeSpan.FromSeconds(10));
    }

    [Fact]
    public async Task PermanentRenewFailure_ReleasesLeaseAndRethrowsWithoutRetrying()
    {
        var clock = TestTime.NewClock();
        var inner = new InMemoryLeaseStore(clock);
        var store = new FaultyLeaseStore(inner) { RenewError = new InvalidOperationException("no such table: leases") };
        var options = TestTime.Options("a");
        options.IsPermanentRenewFailure = ex => ex is InvalidOperationException;
        var elector = new LeaderElector(store, options, clock);
        var entered = 0;
        var cancelled = false;

        var run = elector.RunWhenLeaderAsync("job", async ct =>
        {
            Interlocked.Increment(ref entered);
            try
            {
                await Task.Delay(Timeout.Infinite, ct);
            }
            finally
            {
                cancelled = true;
            }
        });
        await TestTime.PumpUntilAsync(clock, () => entered == 1, Step);

        store.FailRenew = true;
        await TestTime.PumpUntilAsync(clock, () => run.IsCompleted, Step);

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => run);
        Assert.Equal("no such table: leases", ex.Message);
        Assert.True(cancelled);
        Assert.Equal(1, Volatile.Read(ref store.RenewAttempts));
        Assert.Equal(string.Empty, (await inner.GetAsync("job"))!.Holder);
    }

    [Fact]
    public async Task RenewAgainstMissingTable_DefaultClassification_EndsRunWithSqliteError()
    {
        var clock = TestTime.NewClock();
        var path = Path.Combine(AppContext.BaseDirectory, $"leases-{Guid.NewGuid():N}.db");
        var connectionString = $"Data Source={path};Default Timeout=30";
        try
        {
            var store = new SqliteLeaseStore(connectionString, timeProvider: clock);
            await store.EnsureSchemaAsync();
            var elector = new LeaderElector(store, TestTime.Options("a"), clock);
            var entered = 0;

            var run = elector.RunWhenLeaderAsync("job", async ct =>
            {
                Interlocked.Increment(ref entered);
                await Task.Delay(Timeout.Infinite, ct);
            });
            await TestTime.PumpUntilAsync(clock, () => entered == 1, Step);

            await using (var connection = new SqliteConnection(connectionString))
            {
                await connection.OpenAsync();
                await using var command = connection.CreateCommand();
                command.CommandText = "DROP TABLE fencing_leases";
                await command.ExecuteNonQueryAsync();
            }

            await TestTime.PumpUntilAsync(clock, () => run.IsCompleted, Step);
            await Assert.ThrowsAsync<SqliteException>(() => run);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            File.Delete(path);
        }
    }

    [Fact]
    public async Task TransientRenewFailure_WithDefaultClassification_IsRetried()
    {
        var clock = TestTime.NewClock();
        var store = new FaultyLeaseStore(new InMemoryLeaseStore(clock))
        {
            RenewError = new InvalidOperationException("not a SQL error"),
        };
        var elector = new LeaderElector(store, TestTime.Options("a"), clock);
        using var cts = new CancellationTokenSource();
        var entered = 0;

        var run = elector.RunWhenLeaderAsync("job", async ct =>
        {
            Interlocked.Increment(ref entered);
            await Task.Delay(Timeout.Infinite, ct);
        }, cts.Token);
        await TestTime.PumpUntilAsync(clock, () => entered == 1, Step);

        store.FailRenew = true;
        await TestTime.PumpUntilAsync(clock, () => Volatile.Read(ref store.RenewAttempts) == 2, Step);
        store.FailRenew = false;
        await TestTime.PumpForAsync(clock, TimeSpan.FromSeconds(30), Step);

        Assert.False(run.IsCompleted);
        Assert.Equal(1, entered);
        await cts.CancelAsync();
        await run.WaitAsync(TimeSpan.FromSeconds(10));
    }

    [Fact]
    public void Jitter_StaysWithinConfiguredFraction()
    {
        var options = TestTime.Options("a");
        options.JitterFraction = 0.2;
        var elector = new LeaderElector(new InMemoryLeaseStore(), options, random: new Random(1234));

        for (var i = 0; i < 1000; i++)
        {
            var value = elector.Jitter(TimeSpan.FromSeconds(10));
            Assert.InRange(value, TimeSpan.FromSeconds(8), TimeSpan.FromSeconds(12));
        }
    }

    [Fact]
    public void Options_RenewTooCloseToExpiry_AreRejected()
    {
        var options = TestTime.Options("a");
        options.RenewInterval = TimeSpan.FromSeconds(9);
        Assert.Throws<ArgumentException>(() => new LeaderElector(new InMemoryLeaseStore(), options));
    }

    [Fact]
    public void HolderId_DefaultsToUniqueValue()
    {
        var a = new LeaderElector(new InMemoryLeaseStore());
        var b = new LeaderElector(new InMemoryLeaseStore());
        Assert.NotEqual(a.HolderId, b.HolderId);
        Assert.StartsWith(Environment.MachineName, a.HolderId, StringComparison.Ordinal);
    }

    [Fact]
    public async Task WatchNeverEnumerated_SubscriptionRemovedWhenTokenCancelled()
    {
        var clock = TestTime.NewClock();
        var elector = new LeaderElector(new InMemoryLeaseStore(clock), TestTime.Options("a"), clock);
        using var cts = new CancellationTokenSource();

        _ = elector.WatchAsync(cts.Token);
        Assert.Equal(1, elector.SubscriberCount);

        await cts.CancelAsync();
        Assert.Equal(0, elector.SubscriberCount);
    }

    [Fact]
    public async Task WatchNeverRead_ThousandPublishes_BufferKeepsOnlyNewest256()
    {
        var clock = TestTime.NewClock();
        var elector = new LeaderElector(new InMemoryLeaseStore(clock), TestTime.Options("a"), clock);
        using var cts = new CancellationTokenSource();
        var events = elector.WatchAsync(cts.Token);

        // Each uncontested run publishes Acquired and Released: 500 runs = 1000 publishes.
        for (var i = 0; i < 500; i++)
        {
            await elector.RunWhenLeaderAsync("job", (CancellationToken _) => Task.CompletedTask);
        }

        Assert.Equal(1, elector.SubscriberCount);

        // Buffer holds publishes 745..1000: Acquired of token 373 through Released of token 500.
        var retained = new List<LeadershipChange>();
        await using var enumerator = events.GetAsyncEnumerator(CancellationToken.None);
        for (var i = 0; i < 256; i++)
        {
            Assert.True(await enumerator.MoveNextAsync());
            retained.Add(enumerator.Current);
        }

        Assert.Equal(373, retained[0].Token);
        Assert.Equal(LeadershipChangeKind.Acquired, retained[0].Kind);
        Assert.Equal(500, retained[^1].Token);
        Assert.Equal(LeadershipChangeKind.Released, retained[^1].Kind);

        await cts.CancelAsync();
        Assert.False(await enumerator.MoveNextAsync());
        Assert.Equal(0, elector.SubscriberCount);
    }

    private static void InterlockedMax(ref int target, int value)
    {
        int current;
        while ((current = Volatile.Read(ref target)) < value && Interlocked.CompareExchange(ref target, value, current) != current)
        {
        }
    }
}
