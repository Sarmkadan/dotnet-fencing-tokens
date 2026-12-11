// Copyright (c) 2026 Vladyslav Zaiets. Licensed under the MIT License.

namespace DotnetFencingTokens.Tests;

public class ReleaseTimeoutTests
{
    private static readonly TimeSpan Step = TimeSpan.FromMilliseconds(500);

    [Fact]
    public async Task Release_StoreHangsHonouringToken_RunCompletesAfterReleaseTimeout()
    {
        var clock = TestTime.NewClock();
        var store = new SwitchableReleaseStore(new InMemoryLeaseStore(clock))
        {
            ReleaseBehaviour = async (_, ct) =>
            {
                await Task.Delay(Timeout.Infinite, ct);
                return false;
            },
        };
        var elector = new LeaderElector(store, TestTime.Options("a"), clock);

        var run = elector.RunWhenLeaderAsync("job", (LeadershipContext _) => Task.CompletedTask);
        await TestTime.PumpUntilAsync(clock, () => run.IsCompleted, Step, 400);

        await run;
        Assert.Equal("a", (await store.GetAsync("job"))!.Holder);
    }

    [Fact]
    public async Task Release_StoreIgnoresToken_RunStillCompletes()
    {
        var clock = TestTime.NewClock();
        var store = new SwitchableReleaseStore(new InMemoryLeaseStore(clock))
        {
            ReleaseBehaviour = (_, _) => new TaskCompletionSource<bool>().Task,
        };
        var elector = new LeaderElector(store, TestTime.Options("a"), clock);

        var run = elector.RunWhenLeaderAsync("job", (LeadershipContext _) => Task.CompletedTask);
        await TestTime.PumpUntilAsync(clock, () => run.IsCompleted, Step, 400);

        await run;
    }

    [Fact]
    public async Task Release_StoreThrowsTaskCanceled_WorkExceptionIsPreserved()
    {
        var clock = TestTime.NewClock();
        var store = new SwitchableReleaseStore(new InMemoryLeaseStore(clock))
        {
            ReleaseBehaviour = (_, _) => Task.FromException<bool>(new TaskCanceledException()),
        };
        var elector = new LeaderElector(store, TestTime.Options("a"), clock);

        var run = elector.RunWhenLeaderAsync("job", (LeadershipContext _) => throw new InvalidOperationException("boom"));
        await TestTime.PumpUntilAsync(clock, () => run.IsCompleted, Step, 400);

        await Assert.ThrowsAsync<InvalidOperationException>(() => run);
    }

    [Fact]
    public async Task Release_Timeout_ReleasedEventStillPublished()
    {
        var clock = TestTime.NewClock();
        var store = new SwitchableReleaseStore(new InMemoryLeaseStore(clock))
        {
            ReleaseBehaviour = (_, _) => new TaskCompletionSource<bool>().Task,
        };
        var elector = new LeaderElector(store, TestTime.Options("a"), clock);
        using var watchCts = new CancellationTokenSource();
        var events = elector.WatchAsync(watchCts.Token);

        var kinds = new List<LeadershipChangeKind>();
        var reader = Task.Run(async () =>
        {
            await foreach (var change in events)
            {
                lock (kinds)
                {
                    kinds.Add(change.Kind);
                }

                if (kinds.Count == 2)
                {
                    break;
                }
            }
        });

        var run = elector.RunWhenLeaderAsync("job", (LeadershipContext _) => Task.CompletedTask);
        await TestTime.PumpUntilAsync(clock, () => run.IsCompleted, Step, 400);
        await run;
        await reader.WaitAsync(TimeSpan.FromSeconds(5));

        lock (kinds)
        {
            Assert.Equal([LeadershipChangeKind.Acquired, LeadershipChangeKind.Released], kinds);
        }
    }

    [Fact]
    public async Task Release_TimeoutDisabled_WaitsForStore()
    {
        var clock = TestTime.NewClock();
        var inner = new InMemoryLeaseStore(clock);
        var store = new SwitchableReleaseStore(inner)
        {
            ReleaseBehaviour = async (lease, ct) =>
            {
                await Task.Delay(TimeSpan.FromMilliseconds(200), ct);
                return await inner.ReleaseAsync(lease, ct);
            },
        };
        var options = TestTime.Options("a");
        options.ReleaseTimeout = Timeout.InfiniteTimeSpan;
        var elector = new LeaderElector(store, options, clock);

        await elector.RunWhenLeaderAsync("job", (LeadershipContext _) => Task.CompletedTask).WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(string.Empty, (await store.GetAsync("job"))!.Holder);
    }

    /// <summary>Decorator whose ReleaseAsync behaviour can be replaced per test; other calls go to the inner store.</summary>
    private sealed class SwitchableReleaseStore(ILeaseStore inner) : ILeaseStore
    {
        public Func<Lease, CancellationToken, Task<bool>>? ReleaseBehaviour { get; set; }

        public Task<Lease?> TryAcquireAsync(string name, string holder, TimeSpan duration, CancellationToken cancellationToken = default) =>
            inner.TryAcquireAsync(name, holder, duration, cancellationToken);

        public Task<Lease?> TryRenewAsync(Lease lease, TimeSpan duration, CancellationToken cancellationToken = default) =>
            inner.TryRenewAsync(lease, duration, cancellationToken);

        public Task<bool> ReleaseAsync(Lease lease, CancellationToken cancellationToken = default) =>
            ReleaseBehaviour is { } behaviour ? behaviour(lease, cancellationToken) : inner.ReleaseAsync(lease, cancellationToken);

        public Task<Lease?> GetAsync(string name, CancellationToken cancellationToken = default) =>
            inner.GetAsync(name, cancellationToken);
    }
}
