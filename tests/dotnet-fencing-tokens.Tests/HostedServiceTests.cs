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

    [Fact]
    public void AddLeaderElectedService_InvalidOptions_ThrowsAtRegistration()
    {
        var services = new ServiceCollection();
        Assert.Throws<ArgumentException>(() =>
            services.AddLeaderElectedService<RecordingService>("reports", o => o.LeaseDuration = TimeSpan.FromSeconds(1)));
    }
}
