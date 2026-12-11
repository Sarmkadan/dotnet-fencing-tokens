// Copyright (c) 2026 Vladyslav Zaiets. Licensed under the MIT License.

namespace DotnetFencingTokens.Tests;

public class LeaderElectorHangTests
{
    private static readonly TimeSpan Step = TimeSpan.FromMilliseconds(500);

    [Fact]
    public async Task RenewHangs_WorkTokenCancelledAndLostPublishedAtDeadline()
    {
        var clock = TestTime.NewClock();
        var store = new RenewInterceptingStore(new InMemoryLeaseStore(clock))
        {
            RenewBehaviour = HangForever,
        };
        var elector = new LeaderElector(store, TestTime.Options("a"), clock);
        using var watchCts = new CancellationTokenSource();
        var start = clock.GetUtcNow();
        var lostTask = WaitForAsync(elector.WatchAsync(watchCts.Token), LeadershipChangeKind.Lost);

        var workCancelled = new TaskCompletionSource();
        using var cts = new CancellationTokenSource();
        var run = elector.RunWhenLeaderAsync("job", async (LeadershipContext ctx) =>
        {
            try
            {
                await Task.Delay(Timeout.Infinite, ctx.CancellationToken);
            }
            finally
            {
                workCancelled.TrySetResult();
            }
        }, cts.Token);

        await TestTime.PumpUntilAsync(clock, () => lostTask.IsCompleted, Step, 400);
        var lost = await lostTask;

        // Deadline is expiry (10 s) minus clock-skew margin (2 s); the Lost event must not arrive later than one step past it.
        var elapsed = lost.At - start;
        Assert.True(elapsed >= TimeSpan.FromSeconds(8), $"Lost published too early at {elapsed}.");
        Assert.True(elapsed <= TimeSpan.FromSeconds(9), $"Lost published too late at {elapsed}.");
        await workCancelled.Task.WaitAsync(TimeSpan.FromSeconds(5));

        await cts.CancelAsync();
        await run.WaitAsync(TimeSpan.FromSeconds(10));
    }

    [Fact]
    public async Task RenewHangs_WorkIgnoresToken_LostPublishedBeforeWorkFinishes()
    {
        var clock = TestTime.NewClock();
        var store = new RenewInterceptingStore(new InMemoryLeaseStore(clock))
        {
            RenewBehaviour = HangForever,
        };
        var elector = new LeaderElector(store, TestTime.Options("a"), clock);
        using var watchCts = new CancellationTokenSource();
        var lostTask = WaitForAsync(elector.WatchAsync(watchCts.Token), LeadershipChangeKind.Lost);

        var gate = new TaskCompletionSource();
        using var cts = new CancellationTokenSource();
        var run = elector.RunWhenLeaderAsync("job", (LeadershipContext _) => gate.Task, cts.Token);

        await TestTime.PumpUntilAsync(clock, () => lostTask.IsCompleted, Step, 400);
        await lostTask;

        Assert.False(run.IsCompleted);
        Assert.False(gate.Task.IsCompleted);

        // Release the work and end the run so the test does not leak a blocked task.
        await cts.CancelAsync();
        gate.SetResult();
        await run.WaitAsync(TimeSpan.FromSeconds(10));
    }

    [Fact]
    public async Task NormalRenewals_KeepLeadershipWithoutLostOrWorkCancellation()
    {
        var clock = TestTime.NewClock();
        var store = new RenewInterceptingStore(new InMemoryLeaseStore(clock));
        var elector = new LeaderElector(store, TestTime.Options("a"), clock);
        using var cts = new CancellationTokenSource();
        CancellationToken workToken = default;
        var started = new TaskCompletionSource();

        var run = elector.RunWhenLeaderAsync("job", async (LeadershipContext ctx) =>
        {
            workToken = ctx.CancellationToken;
            started.TrySetResult();
            await Task.Delay(Timeout.Infinite, ctx.CancellationToken);
        }, cts.Token);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(10));

        await TestTime.PumpForAsync(clock, TimeSpan.FromSeconds(60), Step);

        Assert.True(Volatile.Read(ref store.RenewCalls) >= 15);
        Assert.False(workToken.IsCancellationRequested);
        Assert.False(run.IsCompleted);
        var lease = await store.GetAsync("job");
        Assert.Equal("a", lease!.Holder);
        Assert.True(lease.IsHeldAt(clock.GetUtcNow()));

        await cts.CancelAsync();
        await run.WaitAsync(TimeSpan.FromSeconds(10));
    }

    /// <summary>Simulates a store call that never completes on its own and only ends when its token is cancelled.</summary>
    private static async Task<Lease?> HangForever(Lease _, CancellationToken ct)
    {
        await Task.Delay(Timeout.Infinite, ct);
        return null;
    }

    private static async Task<LeadershipChange> WaitForAsync(IAsyncEnumerable<LeadershipChange> events, LeadershipChangeKind kind)
    {
        await foreach (var change in events)
        {
            if (change.Kind == kind)
            {
                return change;
            }
        }

        throw new InvalidOperationException($"Watch ended before {kind}.");
    }

    /// <summary>Decorator that counts renewals and lets a test replace their behaviour; other calls go to the inner store.</summary>
    private sealed class RenewInterceptingStore(ILeaseStore inner) : ILeaseStore
    {
        public Func<Lease, CancellationToken, Task<Lease?>>? RenewBehaviour { get; set; }

        public int RenewCalls;

        public Task<Lease?> TryAcquireAsync(string name, string holder, TimeSpan duration, CancellationToken cancellationToken = default) =>
            inner.TryAcquireAsync(name, holder, duration, cancellationToken);

        public Task<Lease?> TryRenewAsync(Lease lease, TimeSpan duration, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref RenewCalls);
            return RenewBehaviour is { } behaviour
                ? behaviour(lease, cancellationToken)
                : inner.TryRenewAsync(lease, duration, cancellationToken);
        }

        public Task<bool> ReleaseAsync(Lease lease, CancellationToken cancellationToken = default) =>
            inner.ReleaseAsync(lease, cancellationToken);

        public Task<Lease?> GetAsync(string name, CancellationToken cancellationToken = default) =>
            inner.GetAsync(name, cancellationToken);
    }
}
