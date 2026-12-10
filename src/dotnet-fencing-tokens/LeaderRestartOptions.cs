// Copyright (c) 2026 Vladyslav Zaiets. Licensed under the MIT License.

namespace DotnetFencingTokens;

/// <summary>What <see cref="LeaderRestartOptions"/> does when the leader work fails or completes.</summary>
public enum LeaderRestartMode
{
    /// <summary>Re-enter the election after an exponential backoff. Stops the host once <see cref="LeaderRestartOptions.MaxAttempts"/> failures happen in a row.</summary>
    Restart,

    /// <summary>Stop the host through <c>IHostApplicationLifetime</c> on the first failure or normal completion.</summary>
    StopHost,
}

/// <summary>Restart policy applied after the leader work of a hosted leader-elected service fails or completes.</summary>
public sealed class LeaderRestartOptions
{
    /// <summary>Policy applied when the leader work throws or returns. Default <see cref="LeaderRestartMode.Restart"/>.</summary>
    public LeaderRestartMode Mode { get; set; } = LeaderRestartMode.Restart;

    /// <summary>
    /// Delay before re-entering the election after the first failure; doubled for each further consecutive failure.
    /// Also the delay after a normal completion. Default 1 s.
    /// </summary>
    public TimeSpan InitialBackoff { get; set; } = TimeSpan.FromSeconds(1);

    /// <summary>
    /// Upper bound for the backoff between failed runs. A leader term that lasts at least this long before failing
    /// resets the consecutive-failure count. Default 1 min.
    /// </summary>
    public TimeSpan MaxBackoff { get; set; } = TimeSpan.FromMinutes(1);

    /// <summary>
    /// Number of consecutive failed leader runs that stops the host; must be at least 1. With 1 the first failure
    /// stops the host. Only used when <see cref="Mode"/> is <see cref="LeaderRestartMode.Restart"/>. Default 5.
    /// </summary>
    public int MaxAttempts { get; set; } = 5;

    /// <summary>Throws <see cref="ArgumentException"/> when the values cannot work.</summary>
    public void Validate()
    {
        if (!Enum.IsDefined(Mode))
        {
            throw new ArgumentException("Mode is not a defined LeaderRestartMode value.");
        }

        if (InitialBackoff <= TimeSpan.Zero || MaxBackoff < InitialBackoff)
        {
            throw new ArgumentException("InitialBackoff must be positive and MaxBackoff must not be shorter than InitialBackoff.");
        }

        if (MaxAttempts < 1)
        {
            throw new ArgumentException("MaxAttempts must be at least 1.");
        }
    }
}
