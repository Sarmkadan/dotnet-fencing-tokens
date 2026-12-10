// Copyright (c) 2026 Vladyslav Zaiets. Licensed under the MIT License.

namespace DotnetFencingTokens.Tests;

/// <summary>Decorator that simulates an unreachable database or a paused process for selected calls.</summary>
internal sealed class FaultyLeaseStore(ILeaseStore inner) : ILeaseStore
{
    public volatile bool FailAcquire;
    public volatile bool FailRenew;
    public int AcquireAttempts;
    public int RenewAttempts;
    public volatile Exception? RenewError;

    public Task<Lease?> TryAcquireAsync(string name, string holder, TimeSpan duration, CancellationToken cancellationToken = default)
    {
        Interlocked.Increment(ref AcquireAttempts);
        return FailAcquire ? throw new TimeoutException("store unreachable") : inner.TryAcquireAsync(name, holder, duration, cancellationToken);
    }

    public Task<Lease?> TryRenewAsync(Lease lease, TimeSpan duration, CancellationToken cancellationToken = default)
    {
        Interlocked.Increment(ref RenewAttempts);
        return FailRenew ? throw (RenewError ?? new TimeoutException("store unreachable")) : inner.TryRenewAsync(lease, duration, cancellationToken);
    }

    public Task<bool> ReleaseAsync(Lease lease, CancellationToken cancellationToken = default) => inner.ReleaseAsync(lease, cancellationToken);

    public Task<Lease?> GetAsync(string name, CancellationToken cancellationToken = default) => inner.GetAsync(name, cancellationToken);
}
