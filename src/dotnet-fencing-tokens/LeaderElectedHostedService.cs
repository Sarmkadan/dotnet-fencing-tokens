// Copyright (c) 2026 Vladyslav Zaiets. Licensed under the MIT License.

using Microsoft.Extensions.Hosting;

namespace DotnetFencingTokens;

/// <summary>Hosted-service adapter: competes for a lease and runs <typeparamref name="T"/> while leader.</summary>
internal sealed class LeaderElectedHostedService<T> : BackgroundService
    where T : ILeaderElectedService
{
    private readonly T _service;
    private readonly LeaderElector _elector;
    private readonly string _leaseName;

    public LeaderElectedHostedService(T service, LeaderElector elector, string leaseName)
    {
        _service = service;
        _elector = elector;
        _leaseName = leaseName;
    }

    public LeaderElector Elector => _elector;

    protected override Task ExecuteAsync(CancellationToken stoppingToken) =>
        _elector.RunWhenLeaderAsync(_leaseName, _service.RunAsLeaderAsync, stoppingToken);
}
