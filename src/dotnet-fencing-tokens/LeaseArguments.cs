// Copyright (c) 2026 Vladyslav Zaiets. Licensed under the MIT License.

namespace DotnetFencingTokens;

internal static class LeaseArguments
{
    internal const int MaxIdentifierLength = 200;

    internal static readonly TimeSpan MaxDuration = TimeSpan.FromDays(365);

    public static void Validate(string name, string holder, TimeSpan duration)
    {
        ArgumentException.ThrowIfNullOrEmpty(name);
        ArgumentException.ThrowIfNullOrEmpty(holder);
        if (name.Length > MaxIdentifierLength)
        {
            throw new ArgumentException($"Lease name must be at most {MaxIdentifierLength} characters (actual length {name.Length}).", nameof(name));
        }

        if (holder.Length > MaxIdentifierLength)
        {
            throw new ArgumentException($"Lease holder must be at most {MaxIdentifierLength} characters (actual length {holder.Length}).", nameof(holder));
        }

        if (duration <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(duration), duration, "Lease duration must be positive.");
        }

        if (duration > MaxDuration)
        {
            throw new ArgumentOutOfRangeException(nameof(duration), duration, "Lease duration must not exceed 365 days.");
        }
    }
}
