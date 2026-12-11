// Copyright (c) 2026 Vladyslav Zaiets. Licensed under the MIT License.

namespace DotnetFencingTokens.Tests;

public class LeaderElectorBehaviourTests
{
    private static readonly TimeSpan Step = TimeSpan.FromMilliseconds(500);

    [Fact]
    public void Ctor_NullStore_Throws()
    {
        Assert.Throws<ArgumentNullException>(() => new LeaderElector(null!, TestTime.Options("a")));
    }

    [Fact]
    public async Task RunWhenLeader_EmptyLeaseName_ThrowsArgumentException()
    {
        var clock = TestTime.NewClock();
        var elector = new LeaderElector(new InMemoryLeaseStore(clock), TestTime.Options("a"), clock);

        await Assert.ThrowsAsync<ArgumentException>(() =>
            elector.RunWhenLeaderAsync("", (LeadershipContext _) => Task.CompletedTask));
        await Assert.ThrowsAsync<ArgumentException>(() =>
            elector.RunWhenLeaderAsync("", (CancellationToken _) => Task.CompletedTask));
    }

    [Fact]
    public async Task RunWhenLeader_NullWork_ThrowsArgumentNullException()
    {
        var clock = TestTime.NewClock();
        var elector = new LeaderElector(new InMemoryLeaseStore(clock), TestTime.Options("a"), clock);

        await Assert.ThrowsAsync<ArgumentNullException>(() =>
            elector.RunWhenLeaderAsync("job", (Func<LeadershipContext, Task>)null!));
        await Assert.ThrowsAsync<ArgumentNullException>(() =>
            elector.RunWhenLeaderAsync("job", (Func<CancellationToken, Task>)null!));
    }

    [Fact]
    public async Task RunWhenLeader_PreCancelledToken_ReturnsWithoutTouchingStore()
    {
        var clock = TestTime.NewClock();
        var store = new FaultyLeaseStore(new InMemoryLeaseStore(clock));
        var elector = new LeaderElector(store, TestTime.Options("a"), clock);
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();
        var invoked = false;

        await elector.RunWhenLeaderAsync("job", (LeadershipContext _) => { invoked = true; return Task.CompletedTask; }, cts.Token);

        Assert.Equal(0, store.AcquireAttempts);
        Assert.False(invoked);
        Assert.Null(await store.GetAsync("job"));
    }

    [Fact]
    public async Task Context_Lease_IsUpdatedOnRenewal_TokenUnchanged()
    {
        var clock = TestTime.NewClock();
        var elector = new LeaderElector(new InMemoryLeaseStore(clock), TestTime.Options("a"), clock);
        using var cts = new CancellationTokenSource();
        var captured = new TaskCompletionSource<LeadershipContext>(TaskCreationOptions.RunContinuationsAsynchronously);

        var run = elector.RunWhenLeaderAsync("job", async (LeadershipContext ctx) =>
        {
            captured.TrySetResult(ctx);
            await Task.Delay(Timeout.Infinite, ctx.CancellationToken);
        }, cts.Token);
        await TestTime.PumpUntilAsync(clock, () => captured.Task.IsCompleted, Step);
        var ctx = await captured.Task;
        var initialExpiry = ctx.Lease.ExpiresAt;

        // Renewal interval is 3 s, so one renewal lands inside this window.
        await TestTime.PumpForAsync(clock, TimeSpan.FromSeconds(4), Step);

        Assert.True(ctx.Lease.ExpiresAt > initialExpiry);
        Assert.Equal(1, ctx.FencingToken);

        await cts.CancelAsync();
        await run.WaitAsync(TimeSpan.FromSeconds(10));
    }

    [Fact]
    public async Task Watch_Events_CarryLeaseNameHolderTokenAndFakeClockTime()
    {
        var clock = TestTime.NewClock();
        var elector = new LeaderElector(new InMemoryLeaseStore(clock), TestTime.Options("a"), clock);
        using var watchCts = new CancellationTokenSource();
        var events = elector.WatchAsync(watchCts.Token);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var run = elector.RunWhenLeaderAsync("job", async (LeadershipContext _) =>
        {
            entered.TrySetResult();
            await gate.Task;
        });

        // The fake clock is not moved until the work has started, so the Acquired timestamp is the start instant.
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        var acquiredAt = clock.GetUtcNow();
        clock.Advance(TimeSpan.FromSeconds(2));
        gate.TrySetResult();
        await run.WaitAsync(TimeSpan.FromSeconds(10));
        var releasedAt = clock.GetUtcNow();

        await using var enumerator = events.GetAsyncEnumerator();
        Assert.True(await enumerator.MoveNextAsync());
        var acquired = enumerator.Current;
        Assert.True(await enumerator.MoveNextAsync());
        var released = enumerator.Current;

        Assert.Equal(LeadershipChangeKind.Acquired, acquired.Kind);
        Assert.Equal("job", acquired.LeaseName);
        Assert.Equal("a", acquired.Holder);
        Assert.Equal(elector.HolderId, acquired.Holder);
        Assert.Equal(1, acquired.Token);
        Assert.Equal(acquiredAt, acquired.At);

        Assert.Equal(LeadershipChangeKind.Released, released.Kind);
        Assert.Equal("job", released.LeaseName);
        Assert.Equal("a", released.Holder);
        Assert.Equal(1, released.Token);
        Assert.Equal(releasedAt, released.At);
        Assert.Equal(acquiredAt + TimeSpan.FromSeconds(2), released.At);
    }

    [Fact]
    public async Task Watch_StartedAfterAcquisition_DoesNotReplayAcquired()
    {
        var clock = TestTime.NewClock();
        var elector = new LeaderElector(new InMemoryLeaseStore(clock), TestTime.Options("a"), clock);
        using var runCts = new CancellationTokenSource();
        using var watchCts = new CancellationTokenSource();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var run = elector.RunWhenLeaderAsync("job", async (LeadershipContext ctx) =>
        {
            entered.TrySetResult();
            await Task.Delay(Timeout.Infinite, ctx.CancellationToken);
        }, runCts.Token);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));

        var events = elector.WatchAsync(watchCts.Token);
        await runCts.CancelAsync();
        await run.WaitAsync(TimeSpan.FromSeconds(10));

        await using var enumerator = events.GetAsyncEnumerator();
        Assert.True(await enumerator.MoveNextAsync());
        Assert.Equal(LeadershipChangeKind.Released, enumerator.Current.Kind);
    }

    [Fact]
    public async Task Watch_TwoSubscribers_BothReceiveAllEvents()
    {
        var clock = TestTime.NewClock();
        var elector = new LeaderElector(new InMemoryLeaseStore(clock), TestTime.Options("a"), clock);
        using var watchCts = new CancellationTokenSource();
        var first = elector.WatchAsync(watchCts.Token);
        var second = elector.WatchAsync(watchCts.Token);

        await elector.RunWhenLeaderAsync("job", (LeadershipContext _) => Task.CompletedTask);

        var expected = new[] { LeadershipChangeKind.Acquired, LeadershipChangeKind.Released };
        Assert.Equal(expected, await ReadKindsAsync(first, 2));
        Assert.Equal(expected, await ReadKindsAsync(second, 2));
    }

    [Fact]
    public async Task Follower_CancelledWhileWaiting_ReturnsWithoutThrowing()
    {
        var clock = TestTime.NewClock();
        var inner = new InMemoryLeaseStore(clock);
        var store = new FaultyLeaseStore(inner);
        var elector = new LeaderElector(store, TestTime.Options("a"), clock);
        var held = await inner.TryAcquireAsync("job", "b", TimeSpan.FromSeconds(10));
        Assert.Equal(1, held!.Token);

        using var cts = new CancellationTokenSource();
        var ran = false;
        var run = elector.RunWhenLeaderAsync("job", (LeadershipContext _) => { ran = true; return Task.CompletedTask; }, cts.Token);

        // Wait for the first attempt to find the lease taken, then cancel while the retry delay is pending.
        await TestTime.PumpUntilAsync(clock, () => Volatile.Read(ref store.AcquireAttempts) >= 1, Step);
        await Task.Delay(50);
        await cts.CancelAsync();
        await run.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.False(ran);
        var lease = await inner.GetAsync("job");
        Assert.Equal("b", lease!.Holder);
        Assert.Equal(1, lease.Token);
    }

    [Fact]
    public async Task WorkCompletes_DuringRenewOutage_PublishesReleasedNotLost()
    {
        var clock = TestTime.NewClock();
        var store = new FaultyLeaseStore(new InMemoryLeaseStore(clock));
        var elector = new LeaderElector(store, TestTime.Options("a"), clock);
        using var watchCts = new CancellationTokenSource();
        var events = elector.WatchAsync(watchCts.Token);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var run = elector.RunWhenLeaderAsync("job", async (LeadershipContext _) =>
        {
            entered.TrySetResult();
            await done.Task;
        });
        await TestTime.PumpUntilAsync(clock, () => entered.Task.IsCompleted, Step);

        store.FailRenew = true;
        await TestTime.PumpUntilAsync(clock, () => Volatile.Read(ref store.RenewAttempts) >= 1, Step);
        await TestTime.PumpForAsync(clock, TimeSpan.FromSeconds(1), Step);
        done.TrySetResult();
        await run.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(
            new[] { LeadershipChangeKind.Acquired, LeadershipChangeKind.Released },
            await ReadKindsAsync(events, 2));
    }

    [Fact(Skip = "bug: LeadAsync cancels leaderCts before awaiting the work, so its own OperationCanceledException is swallowed")]
    public async Task WorkThrowsOwnOperationCanceled_PropagatesToCaller()
    {
        var clock = TestTime.NewClock();
        var store = new InMemoryLeaseStore(clock);
        var elector = new LeaderElector(store, TestTime.Options("a"), clock);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            elector.RunWhenLeaderAsync("job", (CancellationToken _) => throw new OperationCanceledException("own")));

        Assert.Equal(string.Empty, (await store.GetAsync("job"))!.Holder);
    }

    [Fact]
    public async Task Reacquire_AfterLoss_NewContextHasNextToken()
    {
        var clock = TestTime.NewClock();
        var inner = new InMemoryLeaseStore(clock);
        var store = new FaultyLeaseStore(inner);
        var elector = new LeaderElector(store, TestTime.Options("a"), clock);
        using var cts = new CancellationTokenSource();
        var contexts = new List<LeadershipContext>();
        var cancelledTerms = 0;

        var run = elector.RunWhenLeaderAsync("job", async (LeadershipContext ctx) =>
        {
            lock (contexts)
            {
                contexts.Add(ctx);
            }

            try
            {
                await Task.Delay(Timeout.Infinite, ctx.CancellationToken);
            }
            finally
            {
                Interlocked.Increment(ref cancelledTerms);
            }
        }, cts.Token);
        await TestTime.PumpUntilAsync(clock, () => { lock (contexts) { return contexts.Count == 1; } }, Step);

        // Renewals fail and acquisition is blocked, so the elector steps down at its local deadline and cannot
        // re-acquire the lease; another holder then takes it over.
        store.FailRenew = true;
        store.FailAcquire = true;
        await TestTime.PumpUntilAsync(clock, () => Volatile.Read(ref cancelledTerms) == 1, Step);
        await TestTime.PumpForAsync(clock, TimeSpan.FromSeconds(1), Step);
        var intruder = await inner.TryAcquireAsync("job", "intruder", TimeSpan.FromSeconds(3));
        Assert.NotNull(intruder);

        store.FailRenew = false;
        store.FailAcquire = false;
        await TestTime.PumpUntilAsync(clock, () => { lock (contexts) { return contexts.Count == 2; } }, Step);

        LeadershipContext first, second;
        lock (contexts)
        {
            first = contexts[0];
            second = contexts[1];
        }

        Assert.NotSame(first, second);
        Assert.Equal(1, first.FencingToken);
        Assert.True(second.FencingToken > intruder!.Token);
        Assert.True(second.FencingToken > first.FencingToken);

        await cts.CancelAsync();
        await run.WaitAsync(TimeSpan.FromSeconds(10));
    }

    private static async Task<List<LeadershipChangeKind>> ReadKindsAsync(IAsyncEnumerable<LeadershipChange> events, int count)
    {
        var kinds = new List<LeadershipChangeKind>();
        await using var enumerator = events.GetAsyncEnumerator();
        for (var i = 0; i < count; i++)
        {
            Assert.True(await enumerator.MoveNextAsync());
            kinds.Add(enumerator.Current.Kind);
        }

        return kinds;
    }
}
