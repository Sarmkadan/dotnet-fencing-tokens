// Copyright (c) 2026 Vladyslav Zaiets. Licensed under the MIT License.

namespace DotnetFencingTokens;

/// <summary>
/// A snapshot of a named lease: who holds it, the monotonic fencing token of the acquisition and when it expires.
/// </summary>
/// <param name="Name">Lease name, typically a shard or job identifier.</param>
/// <param name="Holder">Holder identity. Empty when the lease has been released.</param>
/// <param name="Token">Fencing token. Strictly increases with every acquisition and never goes back.</param>
/// <param name="ExpiresAt">Instant (store clock) at which the lease stops being valid unless renewed.</param>
public sealed record Lease(string Name, string Holder, long Token, DateTimeOffset ExpiresAt)
{
    /// <summary>Returns true when the lease is held by somebody and not yet expired at <paramref name="now"/>.</summary>
    public bool IsHeldAt(DateTimeOffset now) => Holder.Length > 0 && ExpiresAt > now;
}
