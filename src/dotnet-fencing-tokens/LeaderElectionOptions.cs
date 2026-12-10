// Copyright (c) 2026 Vladyslav Zaiets. Licensed under the MIT License.

namespace DotnetFencingTokens;

/// <summary>Timing configuration for <see cref="LeaderElector"/>.</summary>
public sealed class LeaderElectionOptions
{
    /// <summary>How long an acquired or renewed lease stays valid in the store. Default 15 s.</summary>
    public TimeSpan LeaseDuration { get; set; } = TimeSpan.FromSeconds(15);

    /// <summary>Base interval between renewals. Default 5 s.</summary>
    public TimeSpan RenewInterval { get; set; } = TimeSpan.FromSeconds(5);

    /// <summary>Base interval between acquisition attempts while a follower. Default 2 s.</summary>
    public TimeSpan RetryInterval { get; set; } = TimeSpan.FromSeconds(2);

    /// <summary>
    /// Safety margin subtracted from the lease expiry: the leader steps down locally this much earlier than the
    /// store would let somebody else take over, absorbing clock skew and drift. Default 2 s.
    /// </summary>
    public TimeSpan ClockSkewMargin { get; set; } = TimeSpan.FromSeconds(2);

    /// <summary>Random spread applied to renew/retry intervals, as a fraction in [0, 0.5]. Default 0.1.</summary>
    public double JitterFraction { get; set; } = 0.1;

    /// <summary>Holder identity. Defaults to machine name, process id and a random suffix.</summary>
    public string? HolderId { get; set; }

    /// <summary>Throws <see cref="ArgumentException"/> when the combination of values cannot work.</summary>
    public void Validate()
    {
        if (LeaseDuration <= TimeSpan.Zero || RenewInterval <= TimeSpan.Zero || RetryInterval <= TimeSpan.Zero)
        {
            throw new ArgumentException("LeaseDuration, RenewInterval and RetryInterval must be positive.");
        }

        if (ClockSkewMargin < TimeSpan.Zero)
        {
            throw new ArgumentException("ClockSkewMargin must not be negative.");
        }

        if (JitterFraction is < 0 or > 0.5 || double.IsNaN(JitterFraction))
        {
            throw new ArgumentException("JitterFraction must be within [0, 0.5].");
        }

        var maxRenew = RenewInterval * (1 + JitterFraction);
        if (maxRenew + ClockSkewMargin >= LeaseDuration)
        {
            throw new ArgumentException("RenewInterval (with jitter) plus ClockSkewMargin must be shorter than LeaseDuration.");
        }
    }
}
