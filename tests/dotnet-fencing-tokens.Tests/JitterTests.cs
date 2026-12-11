// Copyright (c) 2026 Vladyslav Zaiets. Licensed under the MIT License.

using System.Collections.Concurrent;

namespace DotnetFencingTokens.Tests;

public class JitterTests
{
    private static readonly TimeSpan BlockingBudget = TimeSpan.FromSeconds(2);

    [Fact]
    public async Task Jitter_DefaultRandom_DoesNotBlockWhenRandomSharedIsLocked()
    {
        var options = TestTime.Options("a");
        options.JitterFraction = 0.2;
        var elector = new LeaderElector(new InMemoryLeaseStore(), options);

        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var holder = StartLockHolder(Random.Shared, entered, release);
        try
        {
            Assert.True(entered.Wait(TimeSpan.FromSeconds(5)));

            var jitter = Task.Run(() => elector.Jitter(TimeSpan.FromSeconds(10)));

            await jitter.WaitAsync(BlockingBudget);
        }
        finally
        {
            release.Set();
            holder.Join();
        }
    }

    [Fact]
    public async Task Jitter_CustomRandom_DoesNotBlockWhenCallerLocksIt()
    {
        var random = new Random(7);
        var options = TestTime.Options("a");
        options.JitterFraction = 0.2;
        var elector = new LeaderElector(new InMemoryLeaseStore(), options, random: random);

        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var holder = StartLockHolder(random, entered, release);
        try
        {
            Assert.True(entered.Wait(TimeSpan.FromSeconds(5)));

            var jitter = Task.Run(() => elector.Jitter(TimeSpan.FromSeconds(10)));

            await jitter.WaitAsync(BlockingBudget);
        }
        finally
        {
            release.Set();
            holder.Join();
        }
    }

    [Fact]
    public void Jitter_SeededRandom_SequenceIsDeterministic()
    {
        var options = TestTime.Options("a");
        options.JitterFraction = 0.2;
        var first = new LeaderElector(new InMemoryLeaseStore(), options, random: new Random(99));
        var second = new LeaderElector(new InMemoryLeaseStore(), options, random: new Random(99));

        var firstValues = Enumerable.Range(0, 100).Select(_ => first.Jitter(TimeSpan.FromSeconds(10))).ToArray();
        var secondValues = Enumerable.Range(0, 100).Select(_ => second.Jitter(TimeSpan.FromSeconds(10))).ToArray();

        Assert.Equal(firstValues, secondValues);
    }

    [Fact]
    public async Task Jitter_CustomRandom_ConcurrentCallsStayInRange()
    {
        var options = TestTime.Options("a");
        options.JitterFraction = 0.5;
        var elector = new LeaderElector(new InMemoryLeaseStore(), options, random: new Random(5));
        var baseInterval = TimeSpan.FromSeconds(10);
        var values = new ConcurrentBag<TimeSpan>();

        var workers = Enumerable.Range(0, 8).Select(_ => Task.Run(() =>
        {
            for (var i = 0; i < 5000; i++)
            {
                values.Add(elector.Jitter(baseInterval));
            }
        }));

        await Task.WhenAll(workers);

        Assert.Equal(8 * 5000, values.Count);
        Assert.All(values, value => Assert.InRange(value, TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(15)));
    }

    [Fact]
    public void Jitter_ZeroFraction_ReturnsBaseInterval()
    {
        var options = TestTime.Options("a");
        options.JitterFraction = 0;
        var elector = new LeaderElector(new InMemoryLeaseStore(), options, random: new Random(3));
        var baseInterval = TimeSpan.FromSeconds(10);

        for (var i = 0; i < 100; i++)
        {
            Assert.Equal(baseInterval, elector.Jitter(baseInterval));
        }
    }

    /// <summary>Holds <paramref name="gate"/>'s monitor until <paramref name="release"/> is set.</summary>
    private static Thread StartLockHolder(object gate, ManualResetEventSlim entered, ManualResetEventSlim release)
    {
        var thread = new Thread(() =>
        {
            lock (gate)
            {
                entered.Set();
                release.Wait();
            }
        })
        {
            IsBackground = true,
        };
        thread.Start();
        return thread;
    }
}
