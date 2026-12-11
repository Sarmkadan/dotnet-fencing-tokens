// Copyright (c) 2026 Vladyslav Zaiets. Licensed under the MIT License.

using System.Globalization;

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

    /// <summary>
    /// Maximum time to wait for the store when releasing the lease on step-down; zero, negative or
    /// <see cref="Timeout.InfiniteTimeSpan"/> disables the limit. A release that times out or fails leaves the lease to
    /// expire on its own. Default 5 s.
    /// </summary>
    public TimeSpan ReleaseTimeout { get; set; } = TimeSpan.FromSeconds(5);

    /// <summary>Random spread applied to renew/retry intervals, as a fraction in [0, 0.5]. Default 0.1.</summary>
    public double JitterFraction { get; set; } = 0.1;

    /// <summary>Holder identity. Defaults to machine name, process id and a random suffix.</summary>
    public string? HolderId { get; set; }

    /// <summary>
    /// Classifies an exception thrown by a renewal. Return true for a permanent error (for example invalid SQL or a
    /// missing table): the leader cancels its work, releases the lease and RunWhenLeaderAsync rethrows the exception.
    /// Any other failure is retried after a backoff of about a quarter of <see cref="RetryInterval"/>, still bounded by
    /// the local deadline. When null, the built-in rule applies: SQLite error code 1 (SQLITE_ERROR) and PostgreSQL
    /// SQLSTATE class 42 are permanent, everything else is transient.
    /// </summary>
    public Func<Exception, bool>? IsPermanentRenewFailure { get; set; }

    /// <summary>Throws <see cref="ArgumentException"/> when a value is out of range or the combination of values cannot work.</summary>
    public void Validate()
    {
        var minInterval = TimeSpan.FromMilliseconds(1);
        var maxSpan = TimeSpan.FromHours(24);

        ValidateTimeSpanRange(nameof(LeaseDuration), LeaseDuration, minInterval, maxSpan);
        ValidateTimeSpanRange(nameof(RenewInterval), RenewInterval, minInterval, maxSpan);
        ValidateTimeSpanRange(nameof(RetryInterval), RetryInterval, minInterval, maxSpan);
        ValidateTimeSpanRange(nameof(ClockSkewMargin), ClockSkewMargin, TimeSpan.Zero, maxSpan);

        if (JitterFraction is < 0 or > 0.5 || double.IsNaN(JitterFraction))
        {
            throw new ArgumentException(
                $"JitterFraction must be within [0, 0.5] (was {JitterFraction.ToString(CultureInfo.InvariantCulture)}).",
                nameof(JitterFraction));
        }

        var maxRenew = RenewInterval * (1 + JitterFraction);
        if (maxRenew + ClockSkewMargin >= LeaseDuration)
        {
            throw new ArgumentException(
                "RenewInterval (with jitter) plus ClockSkewMargin must be shorter than LeaseDuration " +
                $"(RenewInterval {Format(RenewInterval)}, JitterFraction {JitterFraction.ToString(CultureInfo.InvariantCulture)}, " +
                $"ClockSkewMargin {Format(ClockSkewMargin)}, LeaseDuration {Format(LeaseDuration)}).");
        }
    }

    private static void ValidateTimeSpanRange(string name, TimeSpan value, TimeSpan min, TimeSpan max)
    {
        if (value < min || value > max)
        {
            throw new ArgumentException(
                $"{name} must be between {Format(min)} and {Format(max)} (was {Format(value)}).",
                name);
        }
    }

    private static string Format(TimeSpan value) => value.ToString("c", CultureInfo.InvariantCulture);

    /// <summary>Returns a shallow copy with the same property values, so later changes to either instance do not affect the other.</summary>
    internal LeaderElectionOptions Clone() => (LeaderElectionOptions)MemberwiseClone();
}
