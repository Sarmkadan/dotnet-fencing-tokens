// Copyright (c) 2026 Vladyslav Zaiets. Licensed under the MIT License.

using System.Collections.Concurrent;

namespace DotnetFencingTokens.Tests;

public class FencedResourceGateTests
{
    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(5);

    [Fact]
    public async Task UseAsync_OperationThrows_ReleasesGateForNextCaller()
    {
        using var resource = new FencedResource<int>(0);

        await Assert.ThrowsAsync<InvalidOperationException>(() => resource.UseAsync(1, async (_, _) =>
        {
            await Task.Yield();
            throw new InvalidOperationException("boom");
        }));

        var result = await resource.UseAsync(1, (_, _) => Task.FromResult(2)).WaitAsync(Bound);
        Assert.Equal(2, result);
    }

    [Fact]
    public async Task UseAsync_StaleToken_ThrowsAndReleasesGateWithoutRunningOperation()
    {
        using var resource = new FencedResource<int>(0);
        await resource.UseAsync(2, (_, _) => Task.CompletedTask).WaitAsync(Bound);

        var ran = false;
        await Assert.ThrowsAsync<StaleFencingTokenException>(() => resource.UseAsync(1, (_, _) =>
        {
            ran = true;
            return Task.CompletedTask;
        }).WaitAsync(Bound));

        Assert.False(ran);
        var result = await resource.UseAsync(2, (_, _) => Task.FromResult(3)).WaitAsync(Bound);
        Assert.Equal(3, result);
    }

    [Fact]
    public async Task UseAsync_CancelledWhileWaitingForGate_ThrowsWithoutRunningAndLeavesGateUsable()
    {
        using var resource = new FencedResource<int>(0);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var holder = resource.UseAsync(1, async (_, _) =>
        {
            started.SetResult();
            await release.Task;
        });
        await started.Task.WaitAsync(Bound);

        using var cts = new CancellationTokenSource();
        var secondRan = false;
        var second = resource.UseAsync(1, (_, _) =>
        {
            secondRan = true;
            return Task.CompletedTask;
        }, cts.Token);

        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => second.WaitAsync(Bound));
        Assert.False(secondRan);

        release.SetResult();
        await holder.WaitAsync(Bound);

        var third = await resource.UseAsync(1, (_, _) => Task.FromResult(3)).WaitAsync(Bound);
        Assert.Equal(3, third);
    }

    [Fact]
    public async Task UseAsync_OperationReceivesSameResourceCancellationTokenAndValidatedToken()
    {
        var list = new List<int>();
        using var resource = new FencedResource<List<int>>(list);
        using var cts = new CancellationTokenSource();

        await resource.UseAsync(7, (r, ct) =>
        {
            Assert.Same(list, r);
            Assert.Equal(cts.Token, ct);
            Assert.Equal(7, resource.Validator.HighestToken);
            return Task.CompletedTask;
        }, cts.Token).WaitAsync(Bound);
    }

    [Fact]
    public async Task UseAsync_Generic_ReturnsOperationResult()
    {
        using var resource = new FencedResource<int>(41);

        var result = await resource.UseAsync(1, (r, _) => Task.FromResult(r + 1)).WaitAsync(Bound);

        Assert.Equal(42, result);
    }

    [Fact]
    public async Task UseAsync_NonGeneric_CompletesOnlyAfterOperationFinishes()
    {
        using var resource = new FencedResource<int>(0);
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finished = false;

        var task = resource.UseAsync(1, async (_, _) =>
        {
            await done.Task;
            finished = true;
        });

        Assert.False(task.IsCompleted);
        done.SetResult();
        await task.WaitAsync(Bound);

        Assert.True(finished);
    }

    [Fact]
    public async Task Constructor_CustomValidator_IsUsedForFencingAndExposedUnchanged()
    {
        var validator = new FencingTokenValidator(initialHighestToken: 5);
        using var resource = new FencedResource<int>(0, validator);

        Assert.Same(validator, resource.Validator);
        await Assert.ThrowsAsync<StaleFencingTokenException>(() =>
            resource.UseAsync(4, (_, _) => Task.CompletedTask).WaitAsync(Bound));

        var result = await resource.UseAsync(5, (_, _) => Task.FromResult(5)).WaitAsync(Bound);
        Assert.Equal(5, result);
        Assert.Same(validator, resource.Validator);
    }

    [Fact]
    public async Task UseAsync_ConcurrentCallers_NeverOverlapAndAcceptedTokensAreNonDecreasing()
    {
        using var resource = new FencedResource<int>(0);
        var random = new Random(20260612);
        var tokens = Enumerable.Range(0, 100).Select(_ => random.NextInt64(1, 50)).ToArray();

        var inFlight = 0;
        var maxConcurrency = 0;
        var observed = new ConcurrentQueue<long>();
        var accepted = 0;
        var rejected = 0;

        var callers = tokens.Select(token => Task.Run(async () =>
        {
            try
            {
                await resource.UseAsync(token, async (_, _) =>
                {
                    var now = Interlocked.Increment(ref inFlight);
                    int seen;
                    do
                    {
                        seen = Volatile.Read(ref maxConcurrency);
                    }
                    while (now > seen && Interlocked.CompareExchange(ref maxConcurrency, now, seen) != seen);

                    await Task.Yield();
                    observed.Enqueue(resource.Validator.HighestToken);
                    Interlocked.Decrement(ref inFlight);
                });
                Interlocked.Increment(ref accepted);
            }
            catch (StaleFencingTokenException)
            {
                Interlocked.Increment(ref rejected);
            }
        })).ToArray();

        await Task.WhenAll(callers).WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(1, maxConcurrency);
        Assert.Equal(tokens.Length, accepted + rejected);
        Assert.Equal(accepted, observed.Count);
        var sequence = observed.ToArray();
        Assert.Equal(sequence.OrderBy(x => x), sequence);
    }
}
