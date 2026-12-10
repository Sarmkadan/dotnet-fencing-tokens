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
    /// When the work throws or returns, <paramref name="configureRestart"/> decides whether the service re-enters the
    /// election (with backoff) or stops the host through <c>IHostApplicationLifetime</c>.
    /// </summary>
    public static IServiceCollection AddLeaderElectedService<T>(
        this IServiceCollection services,
        string leaseName,
        Action<LeaderElectionOptions>? configure = null,
        Action<LeaderRestartOptions>? configureRestart = null)
        where T : class, ILeaderElectedService
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentException.ThrowIfNullOrEmpty(leaseName);

        var options = new LeaderElectionOptions();
        configure?.Invoke(options);
        options.Validate();

        var restart = new LeaderRestartOptions();
        configureRestart?.Invoke(restart);
        restart.Validate();

        services.TryAddSingleton<T>();
        services.AddSingleton<IHostedService>(sp =>
        {
            var time = sp.GetService<TimeProvider>() ?? TimeProvider.System;
            return new LeaderElectedHostedService<T>(
                sp.GetRequiredService<T>(),
                new LeaderElector(sp.GetRequiredService<ILeaseStore>(), options, time),
                leaseName,
                restart,
                time,
                sp.GetService<IHostApplicationLifetime>());
        });
        return services;
    }
}
