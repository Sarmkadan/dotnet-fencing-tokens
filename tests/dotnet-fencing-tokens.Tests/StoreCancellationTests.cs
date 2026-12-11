// Copyright (c) 2026 Vladyslav Zaiets. Licensed under the MIT License.

namespace DotnetFencingTokens.Tests;

public class StoreCancellationTests
{
    private static readonly TimeSpan Step = TimeSpan.FromMilliseconds(500);

    [Fact]
    public async Task AcquireTimeout_AsTaskCanceled_ElectorKeepsRetrying()
    {
        var clock = TestTime.NewClock();
        var store = new TimeoutInjectingStore(new InMemoryLeaseStore(clock)) { TimeoutOnAcquire = true };
        var elector = new LeaderElector(store, TestTime.Options("a"), clock);
        var entered = 0;

        var run = elector.RunWhenLeaderAsync("job", (LeadershipContext _) =>
        {
            Interlocked.Increment(ref entered);
            return Task.CompletedTask;
        });

        await TestTime.PumpForAsync(clock, TimeSpan.FromSeconds(5), Step);
        Assert.False(run.IsCompleted);
        Assert.Equal(0, Volatile.Read(ref entered));

        store.TimeoutOnAcquire = false;
        await TestTime.PumpUntilAsync(clock, () => run.IsCompleted, Step, 400);

        await run;
        Assert.Equal(1, Volatile.Read(ref entered));
    }

    [Fact]
    public async Task RenewTimeout_Transient_LeadershipIsKept()
    {
        var clock = TestTime.NewClock();
        var store = new TimeoutInjectingStore(new InMemoryLeaseStore(clock)) { TimeoutOnRenew = true };
        var elector = new LeaderElector(store, TestTime.Options("a"), clock);
        using var cts = new CancellationTokenSource();
        var entered = 0;
        var cancelled = 0;

        var run = elector.RunWhenLeaderAsync("job", async (LeadershipContext ctx) =>
        {
            Interlocked.Increment(ref entered);
            ctx.CancellationToken.Register(() => Interlocked.Increment(ref cancelled));
            await Task.Delay(Timeout.Infinite, ctx.CancellationToken);
        }, cts.Token);

        await TestTime.PumpForAsync(clock, TimeSpan.FromSeconds(4), Step);
        store.TimeoutOnRenew = false;
        await TestTime.PumpForAsync(clock, TimeSpan.FromSeconds(30), Step);

        Assert.Equal(1, Volatile.Read(ref entered));
        Assert.Equal(0, Volatile.Read(ref cancelled));
        Assert.False(run.IsFaulted);
        Assert.False(run.IsCompleted);

        await cts.CancelAsync();
        await run.WaitAsync(TimeSpan.FromSeconds(10));
    }

    [Fact]
    public async Task RenewTimeout_Persistent_WorkCancelledBeforeStoreExpiry()
    {
        var clock = TestTime.NewClock();
        var options = TestTime.Options("a");
        var store = new TimeoutInjectingStore(new InMemoryLeaseStore(clock)) { TimeoutOnRenew = true };
        var elector = new LeaderElector(store, options, clock);
        using var watchCts = new CancellationTokenSource();
        using var cts = new CancellationTokenSource();
        var events = elector.WatchAsync(watchCts.Token);
        var lostSeen = new TaskCompletionSource();
        var reader = Task.Run(async () =>
        {
            await foreach (var change in events)
            {
                if (change.Kind == LeadershipChangeKind.Lost)
                {
                    lostSeen.TrySetResult();
                    break;
                }
            }
        });

        var cancelledAt = new TaskCompletionSource<DateTimeOffset>(TaskCreationOptions.RunContinuationsAsynchronously);
        var deadline = new TaskCompletionSource<DateTimeOffset>(TaskCreationOptions.RunContinuationsAsynchronously);
        var run = elector.RunWhenLeaderAsync("job", async (LeadershipContext ctx) =>
        {
            // The local deadline is the store expiry minus the clock-skew margin.
            deadline.TrySetResult(ctx.Lease.ExpiresAt - options.ClockSkewMargin);
            ctx.CancellationToken.Register(() => cancelledAt.TrySetResult(clock.GetUtcNow()));
            await Task.Delay(Timeout.Infinite, ctx.CancellationToken);
        }, cts.Token);

        await TestTime.PumpUntilAsync(clock, () => cancelledAt.Task.IsCompleted, Step, 400);

        var at = await cancelledAt.Task;
        var localDeadline = await deadline.Task;
        Assert.True(at <= localDeadline, $"Work cancelled at {at:O}, after local deadline {localDeadline:O}.");
        Assert.False(run.IsFaulted);

        await lostSeen.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await reader.WaitAsync(TimeSpan.FromSeconds(5));

        await cts.CancelAsync();
        await run.WaitAsync(TimeSpan.FromSeconds(10));
    }

    [Fact]
    public async Task RenewTimeout_Persistent_ThenRecovered_ReacquiresWithHigherToken()
    {
        var clock = TestTime.NewClock();
        var store = new TimeoutInjectingStore(new InMemoryLeaseStore(clock)) { TimeoutOnRenew = true };
        var elector = new LeaderElector(store, TestTime.Options("a"), clock);
        using var cts = new CancellationTokenSource();
        var tokens = new List<long>();
        var cancelled = 0;

        var run = elector.RunWhenLeaderAsync("job", async (LeadershipContext ctx) =>
        {
            lock (tokens)
            {
                tokens.Add(ctx.FencingToken);
            }

            ctx.CancellationToken.Register(() => Interlocked.Increment(ref cancelled));
            await Task.Delay(Timeout.Infinite, ctx.CancellationToken);
        }, cts.Token);

        await TestTime.PumpUntilAsync(clock, () => Volatile.Read(ref cancelled) > 0, Step, 400);

        store.TimeoutOnRenew = false;
        await TestTime.PumpUntilAsync(clock, () => { lock (tokens) { return tokens.Count >= 2; } }, Step, 400);

        lock (tokens)
        {
            Assert.Equal(1, tokens[0]);
            Assert.Equal(2, tokens[1]);
        }

        Assert.False(run.IsFaulted);

        await cts.CancelAsync();
        await run.WaitAsync(TimeSpan.FromSeconds(10));
    }

    [Fact]
    public async Task CallerCancellation_StillReturnsWithoutThrowing()
    {
        var clock = TestTime.NewClock();
        var store = new InMemoryLeaseStore(clock);
        var elector = new LeaderElector(store, TestTime.Options("a"), clock);
        using var cts = new CancellationTokenSource();
        var entered = new TaskCompletionSource();

        var run = elector.RunWhenLeaderAsync("job", async (LeadershipContext ctx) =>
        {
            entered.TrySetResult();
            await Task.Delay(Timeout.Infinite, ctx.CancellationToken);
        }, cts.Token);

        await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await cts.CancelAsync();
        await run.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(string.Empty, (await store.GetAsync("job"))!.Holder);
    }

    /// <summary>Decorator that makes acquire or renew calls fail with TaskCanceledException, as a store-side timeout does.</summary>
    private sealed class TimeoutInjectingStore(ILeaseStore inner) : ILeaseStore
    {
        public volatile bool TimeoutOnAcquire;
        public volatile bool TimeoutOnRenew;

        public Task<Lease?> TryAcquireAsync(string name, string holder, TimeSpan duration, CancellationToken cancellationToken = default) =>
            TimeoutOnAcquire
                ? Task.FromException<Lease?>(new TaskCanceledException("store timeout"))
                : inner.TryAcquireAsync(name, holder, duration, cancellationToken);

        public Task<Lease?> TryRenewAsync(Lease lease, TimeSpan duration, CancellationToken cancellationToken = default) =>
            TimeoutOnRenew
                ? Task.FromException<Lease?>(new TaskCanceledException("store timeout"))
                : inner.TryRenewAsync(lease, duration, cancellationToken);

        public Task<bool> ReleaseAsync(Lease lease, CancellationToken cancellationToken = default) =>
            inner.ReleaseAsync(lease, cancellationToken);

        public Task<Lease?> GetAsync(string name, CancellationToken cancellationToken = default) =>
            inner.GetAsync(name, cancellationToken);
    }
}
