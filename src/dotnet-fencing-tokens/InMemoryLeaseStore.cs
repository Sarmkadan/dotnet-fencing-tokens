// Copyright (c) 2026 Vladyslav Zaiets. Licensed under the MIT License.

namespace DotnetFencingTokens;

/// <summary>
/// Thread-safe in-process lease store. Driven by a <see cref="TimeProvider"/>, so tests can use a fake clock.
/// </summary>
public sealed class InMemoryLeaseStore : ILeaseStore
{
    private readonly Dictionary<string, Lease> _leases = new(StringComparer.Ordinal);
    private readonly Lock _gate = new();
    private readonly TimeProvider _time;

    /// <summary>Creates a store using <paramref name="timeProvider"/> or the system clock.</summary>
    public InMemoryLeaseStore(TimeProvider? timeProvider = null)
    {
        _time = timeProvider ?? TimeProvider.System;
    }

    /// <inheritdoc />
    public Task<Lease?> TryAcquireAsync(string name, string holder, TimeSpan duration, CancellationToken cancellationToken = default)
    {
        LeaseArguments.Validate(name, holder, duration);
        cancellationToken.ThrowIfCancellationRequested();
        lock (_gate)
        {
            var now = _time.GetUtcNow();
            if (_leases.TryGetValue(name, out var current))
            {
                if (current.IsHeldAt(now) && !string.Equals(current.Holder, holder, StringComparison.Ordinal))
                {
                    return Task.FromResult<Lease?>(null);
                }

                var next = new Lease(name, holder, current.Token + 1, now + duration);
                _leases[name] = next;
                return Task.FromResult<Lease?>(next);
            }

            var first = new Lease(name, holder, 1, now + duration);
            _leases[name] = first;
            return Task.FromResult<Lease?>(first);
        }
    }

    /// <inheritdoc />
    public Task<Lease?> TryRenewAsync(Lease lease, TimeSpan duration, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(lease);
        LeaseArguments.Validate(lease.Name, lease.Holder, duration);
        cancellationToken.ThrowIfCancellationRequested();
        lock (_gate)
        {
            var now = _time.GetUtcNow();
            if (!_leases.TryGetValue(lease.Name, out var current) || !Matches(current, lease) || !current.IsHeldAt(now))
            {
                return Task.FromResult<Lease?>(null);
            }

            var renewed = current with { ExpiresAt = now + duration };
            _leases[lease.Name] = renewed;
            return Task.FromResult<Lease?>(renewed);
        }
    }

    /// <inheritdoc />
    public Task<bool> ReleaseAsync(Lease lease, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(lease);
        ArgumentException.ThrowIfNullOrEmpty(lease.Name);
        cancellationToken.ThrowIfCancellationRequested();
        if (string.IsNullOrEmpty(lease.Holder))
        {
            return Task.FromResult(false);
        }

        lock (_gate)
        {
            if (!_leases.TryGetValue(lease.Name, out var current) || !Matches(current, lease))
            {
                return Task.FromResult(false);
            }

            _leases[lease.Name] = current with { Holder = string.Empty, ExpiresAt = _time.GetUtcNow() };
            return Task.FromResult(true);
        }
    }

    /// <inheritdoc />
    public Task<Lease?> GetAsync(string name, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(name);
        cancellationToken.ThrowIfCancellationRequested();
        lock (_gate)
        {
            return Task.FromResult(_leases.TryGetValue(name, out var current) ? current : null);
        }
    }

    private static bool Matches(Lease stored, Lease expected) =>
        stored.Token == expected.Token && string.Equals(stored.Holder, expected.Holder, StringComparison.Ordinal);
}
