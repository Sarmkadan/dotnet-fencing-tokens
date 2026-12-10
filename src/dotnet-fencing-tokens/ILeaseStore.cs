// Copyright (c) 2026 Vladyslav Zaiets. Licensed under the MIT License.

namespace DotnetFencingTokens;

/// <summary>
/// Durable storage for leases. Every operation must be an atomic compare-and-swap.
/// </summary>
public interface ILeaseStore
{
    /// <summary>
    /// Acquires the lease when it is free, expired or already held by <paramref name="holder"/>.
    /// Every successful call increments the fencing token. Returns null when someone else holds a live lease.
    /// </summary>
    Task<Lease?> TryAcquireAsync(string name, string holder, TimeSpan duration, CancellationToken cancellationToken = default);

    /// <summary>
    /// Extends a live lease that is still held with the same holder and token. Returns null when the lease
    /// expired or was taken over; the token never changes on renewal.
    /// </summary>
    Task<Lease?> TryRenewAsync(Lease lease, TimeSpan duration, CancellationToken cancellationToken = default);

    /// <summary>Releases the lease if it is still held with the same holder and token. The token is kept.</summary>
    Task<bool> ReleaseAsync(Lease lease, CancellationToken cancellationToken = default);

    /// <summary>Reads the current row for the lease (possibly expired or released), or null if it never existed.</summary>
    Task<Lease?> GetAsync(string name, CancellationToken cancellationToken = default);
}
