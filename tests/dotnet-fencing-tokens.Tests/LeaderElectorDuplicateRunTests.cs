// Copyright (c) 2026 Vladyslav Zaiets. Licensed under the MIT License.

using System.Collections.Concurrent;

namespace DotnetFencingTokens.Tests;

public class LeaderElectorDuplicateRunTests
{
    private static readonly TimeSpan Step = TimeSpan.FromMilliseconds(500);

    [Fact]
    public async Task SecondRunWithSameName_WhileFirstIsActive_ThrowsAndFirstKeepsLeadership()
    {
        var clock = TestTime.NewClock();
        var store = new InMemoryLeaseStore(clock);
        var elector = new LeaderElector(store, TestTime.Options("a"), clock);
        using var cts = new CancellationTokenSource();
        var first = elector.RunWhenLeaderAsync("shard-1", (LeadershipContext ctx) => Task.Delay(Timeout.Infinite, ctx.CancellationToken), cts.Token);

        await TestTime.PumpForAsync(clock, TimeSpan.FromSeconds(5), Step);
        var before = await store.GetAsync("shard-1");
        Assert.Equal(1, before!.Token);

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            elector.RunWhenLeaderAsync("shard-1", (LeadershipContext _) => Task.CompletedTask));
        Assert.Equal("Lease 'shard-1' is already being run by this elector.", ex.Message);

        // Several renewals happen after the rejected call; the first run must keep the lease with the same token.
        await TestTime.PumpForAsync(clock, TimeSpan.FromSeconds(30), Step);
        var after = await store.GetAsync("shard-1");
        Assert.Equal(1, after!.Token);
        Assert.True(after.ExpiresAt > before.ExpiresAt);
        Assert.False(first.IsCompleted);

        await cts.CancelAsync();
        await first.WaitAsync(TimeSpan.FromSeconds(10));
    }

    [Fact]
    public async Task SameName_CanRunAgainAfterFirstRunIsCancelledAndAwaited()
    {
        var clock = TestTime.NewClock();
        var store = new InMemoryLeaseStore(clock);
        var elector = new LeaderElector(store, TestTime.Options("a"), clock);
        using var cts = new CancellationTokenSource();
        var first = elector.RunWhenLeaderAsync("shard-1", (LeadershipContext ctx) => Task.Delay(Timeout.Infinite, ctx.CancellationToken), cts.Token);

        await TestTime.PumpForAsync(clock, TimeSpan.FromSeconds(5), Step);
        await cts.CancelAsync();
        await first.WaitAsync(TimeSpan.FromSeconds(10));

        var ran = 0;
        await elector.RunWhenLeaderAsync("shard-1", (LeadershipContext _) =>
        {
            Interlocked.Increment(ref ran);
            return Task.CompletedTask;
        }).WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(1, ran);
    }

    [Fact]
    public async Task DifferentNames_RunConcurrentlyOnOneElector()
    {
        var clock = TestTime.NewClock();
        var store = new InMemoryLeaseStore(clock);
        var elector = new LeaderElector(store, TestTime.Options("a"), clock);
        using var cts = new CancellationTokenSource();
        var started = new ConcurrentBag<string>();

        Task Start(string name, CancellationToken ct)
        {
            started.Add(name);
            return Task.Delay(Timeout.Infinite, ct);
        }

        var one = elector.RunWhenLeaderAsync("shard-1", (LeadershipContext ctx) => Start("shard-1", ctx.CancellationToken), cts.Token);
        var two = elector.RunWhenLeaderAsync("shard-2", (LeadershipContext ctx) => Start("shard-2", ctx.CancellationToken), cts.Token);

        await TestTime.PumpUntilAsync(clock, () => started.Count == 2, Step);

        Assert.Equal("a", (await store.GetAsync("shard-1"))!.Holder);
        Assert.Equal("a", (await store.GetAsync("shard-2"))!.Holder);
        Assert.False(one.IsCompleted);
        Assert.False(two.IsCompleted);

        await cts.CancelAsync();
        await Task.WhenAll(one, two).WaitAsync(TimeSpan.FromSeconds(10));
    }

    [Fact]
    public async Task EntryIsRemoved_WhenWorkThrows()
    {
        var clock = TestTime.NewClock();
        var store = new InMemoryLeaseStore(clock);
        var elector = new LeaderElector(store, TestTime.Options("a"), clock);

        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            elector.RunWhenLeaderAsync("job", (LeadershipContext _) => throw new InvalidOperationException("boom")));
        Assert.Equal("boom", failure.Message);

        var ran = 0;
        await elector.RunWhenLeaderAsync("job", (LeadershipContext _) =>
        {
            Interlocked.Increment(ref ran);
            return Task.CompletedTask;
        }).WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(1, ran);
    }
}
