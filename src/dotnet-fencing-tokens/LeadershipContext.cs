// Copyright (c) 2026 Vladyslav Zaiets. Licensed under the MIT License.

namespace DotnetFencingTokens;

/// <summary>Passed to leader work: the current lease, its fencing token and a token cancelled on step-down.</summary>
public sealed class LeadershipContext
{
    private Lease _lease;

    internal LeadershipContext(Lease lease, CancellationToken cancellationToken)
    {
        _lease = lease;
        CancellationToken = cancellationToken;
    }

    /// <summary>Latest renewed lease.</summary>
    public Lease Lease => Volatile.Read(ref _lease);

    /// <summary>Fencing token of this leadership term. Pass it to every downstream write.</summary>
    public long FencingToken => Lease.Token;

    /// <summary>Cancelled when leadership is lost or the elector shuts down.</summary>
    public CancellationToken CancellationToken { get; }

    internal void Update(Lease lease) => Volatile.Write(ref _lease, lease);
}
