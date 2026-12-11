// Copyright (c) 2026 Vladyslav Zaiets. Licensed under the MIT License.

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Time.Testing;

namespace DotnetFencingTokens.Tests;

public class HostedServiceRegistrationTests
{
    private class RecordingService : ILeaderElectedService
    {
        public TaskCompletionSource<LeadershipContext> Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task RunAsLeaderAsync(LeadershipContext context)
        {
            Started.TrySetResult(context);
            await Task.Delay(Timeout.Infinite, context.CancellationToken);
        }
    }

    private sealed class BillingService : RecordingService
    {
    }

    private static async Task StopAllAsync(params IHostedService[] hosted)
    {
        foreach (var service in hosted)
        {
            await service.StopAsync(CancellationToken.None);
        }
    }

    private static void ShortLeaseOptions(LeaderElectionOptions options)
    {
        options.LeaseDuration = TimeSpan.FromSeconds(2);
        options.RenewInterval = TimeSpan.FromMilliseconds(300);
        options.RetryInterval = TimeSpan.FromMilliseconds(100);
        options.ClockSkewMargin = TimeSpan.FromMilliseconds(300);
    }

    [Fact]
    public void AddLeaderElectedService_NullServices_ThrowsArgumentNullException()
    {
        IServiceCollection services = null!;

        Assert.Throws<ArgumentNullException>(() => services.AddLeaderElectedService<RecordingService>("reports"));
    }

    [Fact]
    public void AddLeaderElectedService_EmptyLeaseName_ThrowsArgumentException()
    {
        var services = new ServiceCollection();

        var ex = Assert.Throws<ArgumentException>(() => services.AddLeaderElectedService<RecordingService>(string.Empty));
        Assert.Equal("leaseName", ex.ParamName);
    }

    [Fact]
    public void AddLeaderElectedService_MissingLeaseStore_ThrowsInvalidOperationWhenHostedServiceIsResolved()
    {
        var services = new ServiceCollection().AddLeaderElectedService<RecordingService>("reports");
        using var provider = services.BuildServiceProvider();

        var ex = Assert.Throws<InvalidOperationException>(() => provider.GetServices<IHostedService>().ToList());
        Assert.Contains("ILeaseStore", ex.Message);
    }

    [Fact]
    public async Task AddLeaderElectedService_UsesTimeProviderFromContainer()
    {
        var clock = TestTime.NewClock();
        var store = new InMemoryLeaseStore(clock);
        var services = new ServiceCollection()
            .AddSingleton<TimeProvider>(clock)
            .AddSingleton<ILeaseStore>(store)
            .AddLeaderElectedService<RecordingService>("reports", o => o.HolderId = "node-1");
        await using var provider = services.BuildServiceProvider();

        var hosted = provider.GetServices<IHostedService>().Single();
        var service = provider.GetRequiredService<RecordingService>();

        try
        {
            await hosted.StartAsync(CancellationToken.None);
            await service.Started.Task.WaitAsync(TimeSpan.FromSeconds(10));

            var acquired = (await store.GetAsync("reports"))!;
            Assert.Equal(clock.GetUtcNow() + TimeSpan.FromSeconds(15), acquired.ExpiresAt);

            await TestTime.PumpForAsync(clock, TimeSpan.FromSeconds(6), TimeSpan.FromMilliseconds(100));

            var renewed = acquired;
            for (var i = 0; i < 100 && renewed.ExpiresAt <= acquired.ExpiresAt; i++)
            {
                await Task.Delay(10);
                renewed = (await store.GetAsync("reports"))!;
            }

            Assert.True(renewed.ExpiresAt > acquired.ExpiresAt, $"expected renewal to extend {acquired.ExpiresAt}, got {renewed.ExpiresAt}");
            Assert.Equal(acquired.Token, renewed.Token);
        }
        finally
        {
            await StopAllAsync(hosted);
        }
    }

    [Fact]
    public void AddLeaderElectedService_ConfigureCallback_IsApplied()
    {
        var services = new ServiceCollection()
            .AddSingleton<ILeaseStore>(new InMemoryLeaseStore())
            .AddLeaderElectedService<RecordingService>("reports", o => o.HolderId = "node-x");
        using var provider = services.BuildServiceProvider();

        var hosted = (LeaderElectedHostedService<RecordingService>)provider.GetServices<IHostedService>().Single();

        Assert.Equal("node-x", hosted.Elector.HolderId);
    }

    [Fact]
    public void AddLeaderElectedService_DefaultHolderId_IsGeneratedPerRegistration()
    {
        var services = new ServiceCollection()
            .AddSingleton<ILeaseStore>(new InMemoryLeaseStore())
            .AddLeaderElectedService<RecordingService>("reports")
            .AddLeaderElectedService<BillingService>("billing");
        using var provider = services.BuildServiceProvider();

        var hosted = provider.GetServices<IHostedService>().ToList();
        var reports = (LeaderElectedHostedService<RecordingService>)hosted[0];
        var billing = (LeaderElectedHostedService<BillingService>)hosted[1];

        Assert.False(string.IsNullOrEmpty(reports.Elector.HolderId));
        Assert.False(string.IsNullOrEmpty(billing.Elector.HolderId));
        Assert.NotEqual(reports.Elector.HolderId, billing.Elector.HolderId);
    }

    [Fact]
    public async Task TwoDifferentServices_DifferentLeases_BothRunConcurrently()
    {
        var store = new InMemoryLeaseStore();
        var services = new ServiceCollection()
            .AddSingleton<ILeaseStore>(store)
            .AddLeaderElectedService<RecordingService>("reports", o => o.HolderId = "node-1")
            .AddLeaderElectedService<BillingService>("billing", o => o.HolderId = "node-2");
        await using var provider = services.BuildServiceProvider();

        var hosted = provider.GetServices<IHostedService>().ToList();
        var reports = provider.GetRequiredService<RecordingService>();
        var billing = provider.GetRequiredService<BillingService>();

        try
        {
            foreach (var service in hosted)
            {
                await service.StartAsync(CancellationToken.None);
            }

            var reportsContext = await reports.Started.Task.WaitAsync(TimeSpan.FromSeconds(10));
            var billingContext = await billing.Started.Task.WaitAsync(TimeSpan.FromSeconds(10));

            Assert.Equal(1, reportsContext.FencingToken);
            Assert.Equal(1, billingContext.FencingToken);

            var reportsLease = (await store.GetAsync("reports"))!;
            var billingLease = (await store.GetAsync("billing"))!;
            Assert.Equal("node-1", reportsLease.Holder);
            Assert.Equal("node-2", billingLease.Holder);
        }
        finally
        {
            await StopAllAsync(hosted.ToArray());
        }
    }

    [Fact]
    public void SameServiceTypeRegisteredTwice_SharesSingletonAndCreatesTwoHostedServices()
    {
        var services = new ServiceCollection()
            .AddSingleton<ILeaseStore>(new InMemoryLeaseStore())
            .AddLeaderElectedService<RecordingService>("l1")
            .AddLeaderElectedService<RecordingService>("l2");
        using var provider = services.BuildServiceProvider();

        Assert.Equal(2, provider.GetServices<IHostedService>().Count());
        Assert.Same(provider.GetRequiredService<RecordingService>(), provider.GetRequiredService<RecordingService>());
    }

    [Fact]
    public async Task TwoProviders_SameLeaseAndStore_OnlyOneBecomesLeader_SecondTakesOverAfterStop()
    {
        var store = new InMemoryLeaseStore();
        var first = new ServiceCollection()
            .AddSingleton<ILeaseStore>(store)
            .AddLeaderElectedService<RecordingService>("reports", o =>
            {
                ShortLeaseOptions(o);
                o.HolderId = "node-a";
            });
        var second = new ServiceCollection()
            .AddSingleton<ILeaseStore>(store)
            .AddLeaderElectedService<RecordingService>("reports", o =>
            {
                ShortLeaseOptions(o);
                o.HolderId = "node-b";
            });
        await using var firstProvider = first.BuildServiceProvider();
        await using var secondProvider = second.BuildServiceProvider();

        var firstHosted = firstProvider.GetServices<IHostedService>().Single();
        var secondHosted = secondProvider.GetServices<IHostedService>().Single();
        var firstService = firstProvider.GetRequiredService<RecordingService>();
        var secondService = secondProvider.GetRequiredService<RecordingService>();

        try
        {
            await firstHosted.StartAsync(CancellationToken.None);
            var firstContext = await firstService.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(1, firstContext.FencingToken);

            await secondHosted.StartAsync(CancellationToken.None);
            await Task.Delay(500);
            Assert.False(secondService.Started.Task.IsCompleted);

            await firstHosted.StopAsync(CancellationToken.None);

            var secondContext = await secondService.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(2, secondContext.FencingToken);
        }
        finally
        {
            await StopAllAsync(firstHosted, secondHosted);
        }
    }

    [Fact]
    public async Task StopAsync_ReleasesLease_HolderIsEmpty()
    {
        var store = new InMemoryLeaseStore();
        var services = new ServiceCollection()
            .AddSingleton<ILeaseStore>(store)
            .AddLeaderElectedService<RecordingService>("custom-lease", o => o.HolderId = "node-1");
        await using var provider = services.BuildServiceProvider();

        var hosted = provider.GetServices<IHostedService>().Single();
        var service = provider.GetRequiredService<RecordingService>();

        try
        {
            await hosted.StartAsync(CancellationToken.None);
            await service.Started.Task.WaitAsync(TimeSpan.FromSeconds(10));

            Assert.Equal("node-1", (await store.GetAsync("custom-lease"))!.Holder);
        }
        finally
        {
            await StopAllAsync(hosted);
        }

        Assert.Equal(string.Empty, (await store.GetAsync("custom-lease"))!.Holder);
    }
}
