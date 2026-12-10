// Copyright (c) 2026 Vladyslav Zaiets. Licensed under the MIT License.

using Microsoft.Extensions.Hosting;

namespace DotnetFencingTokens;

/// <summary>
/// Hosted-service adapter: competes for a lease and runs <typeparamref name="T"/> while leader. When the leader work
/// fails or completes, the <see cref="LeaderRestartOptions"/> decide whether to re-enter the election or stop the host.
/// </summary>
internal sealed class LeaderElectedHostedService<T> : BackgroundService
    where T : ILeaderElectedService
{
    private readonly T _service;
    private readonly LeaderElector _elector;
    private readonly string _leaseName;
    private readonly LeaderRestartOptions _restart;
    private readonly TimeProvider _time;
    private readonly IHostApplicationLifetime? _lifetime;

    public LeaderElectedHostedService(
        T service,
        LeaderElector elector,
        string leaseName,
        LeaderRestartOptions restart,
        TimeProvider time,
        IHostApplicationLifetime? lifetime)
    {
        _service = service;
        _elector = elector;
        _leaseName = leaseName;
        _restart = restart;
        _time = time;
        _lifetime = lifetime;
    }

    public LeaderElector Elector => _elector;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var consecutiveFailures = 0;
        var pause = TimeSpan.Zero;

        while (true)
        {
            if (pause > TimeSpan.Zero)
            {
                try
                {
                    await Task.Delay(pause, _time, stoppingToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                {
                    return;
                }
            }

            DateTimeOffset? termStart = null;
            try
            {
                await _elector.RunWhenLeaderAsync(
                    _leaseName,
                    context =>
                    {
                        termStart = _time.GetUtcNow();
                        return _service.RunAsLeaderAsync(context);
                    },
                    stoppingToken).ConfigureAwait(false);
            }
            catch (Exception) when (!stoppingToken.IsCancellationRequested)
            {
                if (_restart.Mode == LeaderRestartMode.StopHost)
                {
                    StopHost();
                    return;
                }

                if (termStart is { } started && _time.GetUtcNow() - started >= _restart.MaxBackoff)
                {
                    consecutiveFailures = 0;
                }

                consecutiveFailures++;
                if (consecutiveFailures >= _restart.MaxAttempts)
                {
                    StopHost();
                    return;
                }

                pause = BackoffFor(consecutiveFailures);
                continue;
            }

            if (stoppingToken.IsCancellationRequested)
            {
                return;
            }

            // Normal completion: the work is done, so compete again after the initial backoff, or stop the host.
            if (_restart.Mode == LeaderRestartMode.StopHost)
            {
                StopHost();
                return;
            }

            consecutiveFailures = 0;
            pause = _restart.InitialBackoff;
        }
    }

    private TimeSpan BackoffFor(int failures)
    {
        var milliseconds = _restart.InitialBackoff.TotalMilliseconds * Math.Pow(2, failures - 1);
        return TimeSpan.FromMilliseconds(Math.Min(milliseconds, _restart.MaxBackoff.TotalMilliseconds));
    }

    private void StopHost()
    {
        if (_lifetime is null)
        {
            throw new InvalidOperationException("Leader restart policy needs IHostApplicationLifetime to stop the host, but none is registered.");
        }

        _lifetime.StopApplication();
    }
}
