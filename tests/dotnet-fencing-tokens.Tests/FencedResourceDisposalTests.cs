// Copyright (c) 2026 Vladyslav Zaiets. Licensed under the MIT License.

namespace DotnetFencingTokens.Tests;

public class FencedResourceDisposalTests
{
    [Fact]
    public void Dispose_CalledTwice_DoesNotThrow()
    {
        var resource = new FencedResource<int>(0);

        resource.Dispose();
        var ex = Record.Exception(resource.Dispose);

        Assert.Null(ex);
    }

    [Fact]
    public async Task UseAsync_AfterDispose_ThrowsObjectDisposedExceptionNamingFencedResource()
    {
        var resource = new FencedResource<int>(0);
        resource.Dispose();

        var ex = await Assert.ThrowsAsync<ObjectDisposedException>(() => resource.UseAsync(1, (_, _) => Task.FromResult(1)));

        Assert.Contains("FencedResource", ex.ObjectName);
    }

    [Fact]
    public async Task Dispose_WhileOperationRunning_OperationResultReturnedWithoutException()
    {
        var resource = new FencedResource<int>(0);
        var started = new TaskCompletionSource();
        var release = new TaskCompletionSource();
        var running = resource.UseAsync(1, async (_, _) =>
        {
            started.SetResult();
            await release.Task;
            return 42;
        });
        await started.Task;

        resource.Dispose();
        release.SetResult();

        Assert.Equal(42, await running.WaitAsync(TimeSpan.FromSeconds(5)));
    }

    [Fact]
    public async Task Dispose_WithCallerQueuedOnGate_QueuedCallerGetsObjectDisposedExceptionInsteadOfHanging()
    {
        var resource = new FencedResource<int>(0);
        var started = new TaskCompletionSource();
        var release = new TaskCompletionSource();
        var holder = resource.UseAsync(1, async (_, _) =>
        {
            started.SetResult();
            await release.Task;
            return 1;
        });
        await started.Task;

        var queued = resource.UseAsync(2, (_, _) => Task.FromResult(2));
        await Task.Delay(50); // give the second caller time to queue on the gate
        resource.Dispose();
        release.SetResult();

        Assert.Equal(1, await holder.WaitAsync(TimeSpan.FromSeconds(5)));
        var ex = await Assert.ThrowsAsync<ObjectDisposedException>(() => queued.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Contains("FencedResource", ex.ObjectName);
    }
}
