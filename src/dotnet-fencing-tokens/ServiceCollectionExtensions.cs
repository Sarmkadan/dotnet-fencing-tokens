// Copyright (c) 2026 Vladyslav Zaiets. Licensed under the MIT License.

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;

namespace DotnetFencingTokens;

/// <summary>DI registration helpers.</summary>
public static class ServiceCollectionExtensions
{
    /// <summary>
    /// Registers <typeparamref name="T"/> as a singleton and a hosted service that runs it only while this instance
    /// holds <paramref name="leaseName"/>. Requires an <see cref="ILeaseStore"/> registration; uses a registered
    /// <see cref="TimeProvider"/> when present. On host shutdown the work is cancelled and the lease released.
    /// </summary>
    public static IServiceCollection AddLeaderElectedService<T>(this IServiceCollection services, string leaseName, Action<LeaderElectionOptions>? configure = null)
        where T : class, ILeaderElectedService
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentException.ThrowIfNullOrEmpty(leaseName);

        var options = new LeaderElectionOptions();
        configure?.Invoke(options);
        options.Validate();

        services.TryAddSingleton<T>();
        services.AddSingleton<IHostedService>(sp => new LeaderElectedHostedService<T>(
            sp.GetRequiredService<T>(),
            new LeaderElector(sp.GetRequiredService<ILeaseStore>(), options, sp.GetService<TimeProvider>()),
            leaseName));
        return services;
    }
}
