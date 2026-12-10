// Copyright (c) 2026 Vladyslav Zaiets. Licensed under the MIT License.

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace DotnetFencingTokens.Tests;

public class HostedServiceTests
{
    private sealed class RecordingService : ILeaderElectedService
    {
        public TaskCompletionSource<long> Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public bool Cancelled { get; private set; }

        public async Task RunAsLeaderAsync(LeadershipContext context)
        {
            Started.TrySetResult(context.FencingToken);
            try
            {
                await Task.Delay(Timeout.Infinite, context.CancellationToken);
            }
            finally
            {
                Cancelled = true;
            }
        }
    }

    [Fact]
    public async Task AddLeaderElectedService_RunsWhenLeader_AndStepsDownOnStop()
    {
        var store = new InMemoryLeaseStore();
        var services = new ServiceCollection()
            .AddSingleton<ILeaseStore>(store)
            .AddLeaderElectedService<RecordingService>("reports", o => o.HolderId = "node-1");
        await using var provider = services.BuildServiceProvider();

        var hosted = provider.GetServices<IHostedService>().Single();
        var service = provider.GetRequiredService<RecordingService>();

        await hosted.StartAsync(CancellationToken.None);
        var token = await service.Started.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(1, token);
        Assert.Equal("node-1", (await store.GetAsync("reports"))!.Holder);

        await hosted.StopAsync(CancellationToken.None);
        Assert.True(service.Cancelled);
        Assert.Equal(string.Empty, (await store.GetAsync("reports"))!.Holder);
    }

    private sealed class FailFirstRunService : ILeaderElectedService
    {
        private int _runs;

        public long FirstToken { get; private set; }

        public TaskCompletionSource<long> SecondRunStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task RunAsLeaderAsync(LeadershipContext context)
        {
            if (Interlocked.Increment(ref _runs) == 1)
            {
                FirstToken = context.FencingToken;
                throw new InvalidOperationException("first run fails");
            }

            SecondRunStarted.TrySetResult(context.FencingToken);
            await Task.Delay(Timeout.Infinite, context.CancellationToken);
        }
    }

    private sealed class FailingService : ILeaderElectedService
    {
        private int _runs;

        public int Runs => Volatile.Read(ref _runs);

        public Task RunAsLeaderAsync(LeadershipContext context)
        {
            Interlocked.Increment(ref _runs);
            throw new InvalidOperationException("always fails");
        }
    }

    private sealed class RecordingLifetime : IHostApplicationLifetime
    {
        private int _stopCalls;

        public TaskCompletionSource StopRequested { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public int StopCalls => Volatile.Read(ref _stopCalls);

        public CancellationToken ApplicationStarted => CancellationToken.None;

        public CancellationToken ApplicationStopping => CancellationToken.None;

        public CancellationToken ApplicationStopped => CancellationToken.None;

        public void StopApplication()
        {
            Interlocked.Increment(ref _stopCalls);
            StopRequested.TrySetResult();
        }
    }

    [Fact]
    public async Task AddLeaderElectedService_ThrowingFirstRun_ReElectsWithHigherToken()
    {
        var clock = TestTime.NewClock();
        var services = new ServiceCollection()
            .AddSingleton<TimeProvider>(clock)
            .AddSingleton<ILeaseStore>(new InMemoryLeaseStore(clock))
            .AddLeaderElectedService<FailFirstRunService>(
                "reports",
                o => o.HolderId = "node-1",
                r => r.InitialBackoff = TimeSpan.FromSeconds(1));
        await using var provider = services.BuildServiceProvider();

        var hosted = provider.GetServices<IHostedService>().Single();
        var service = provider.GetRequiredService<FailFirstRunService>();

        await hosted.StartAsync(CancellationToken.None);
        await TestTime.PumpUntilAsync(clock, () => service.SecondRunStarted.Task.IsCompleted, TimeSpan.FromSeconds(1));
        var secondToken = await service.SecondRunStarted.Task;

        Assert.Equal(1, service.FirstToken);
        Assert.True(secondToken > service.FirstToken, $"expected a higher token than {service.FirstToken}, got {secondToken}");

        await hosted.StopAsync(CancellationToken.None);
    }

    [Fact]
    public async Task AddLeaderElectedService_StopHostPolicy_StopsApplicationWhenWorkFails()
    {
        var lifetime = new RecordingLifetime();
        var services = new ServiceCollection()
            .AddSingleton<ILeaseStore>(new InMemoryLeaseStore())
            .AddSingleton<IHostApplicationLifetime>(lifetime)
            .AddLeaderElectedService<FailingService>(
                "reports",
                o => o.HolderId = "node-1",
                r => r.Mode = LeaderRestartMode.StopHost);
        await using var provider = services.BuildServiceProvider();

        var hosted = provider.GetServices<IHostedService>().Single();

        await hosted.StartAsync(CancellationToken.None);
        await lifetime.StopRequested.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await hosted.StopAsync(CancellationToken.None);

        Assert.Equal(1, lifetime.StopCalls);
    }

    [Fact]
    public async Task AddLeaderElectedService_RestartPolicy_StopsHostAfterMaxAttempts()
    {
        var clock = TestTime.NewClock();
        var lifetime = new RecordingLifetime();
        var services = new ServiceCollection()
            .AddSingleton<TimeProvider>(clock)
            .AddSingleton<ILeaseStore>(new InMemoryLeaseStore(clock))
            .AddSingleton<IHostApplicationLifetime>(lifetime)
            .AddLeaderElectedService<FailingService>(
                "reports",
                o => o.HolderId = "node-1",
                r =>
                {
                    r.InitialBackoff = TimeSpan.FromSeconds(1);
                    r.MaxAttempts = 2;
                });
        await using var provider = services.BuildServiceProvider();

        var hosted = provider.GetServices<IHostedService>().Single();
        var service = provider.GetRequiredService<FailingService>();

        await hosted.StartAsync(CancellationToken.None);
        await TestTime.PumpUntilAsync(clock, () => lifetime.StopCalls > 0, TimeSpan.FromSeconds(1));

        Assert.Equal(2, service.Runs);
        Assert.Equal(1, lifetime.StopCalls);

        await hosted.StopAsync(CancellationToken.None);
    }

    [Fact]
    public void AddLeaderElectedService_InvalidOptions_ThrowsAtRegistration()
    {
        var services = new ServiceCollection();
        Assert.Throws<ArgumentException>(() =>
            services.AddLeaderElectedService<RecordingService>("reports", o => o.LeaseDuration = TimeSpan.FromSeconds(1)));
    }
}
