// Copyright (c) 2026 Vladyslav Zaiets. Licensed under the MIT License.

namespace DotnetFencingTokens;

/// <summary>
/// Tracks the highest fencing token seen by one downstream resource and rejects anything older.
/// Equal tokens are accepted (same leader, several writes). Lock-free and thread-safe.
/// </summary>
public sealed class FencingTokenValidator
{
    private long _highest;

    /// <summary>Creates a validator, optionally seeded with a token persisted from a previous run.</summary>
    public FencingTokenValidator(long initialHighestToken = 0)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(initialHighestToken);
        _highest = initialHighestToken;
    }

    /// <summary>Highest token accepted so far.</summary>
    public long HighestToken => Interlocked.Read(ref _highest);

    /// <summary>Accepts <paramref name="token"/> if it is not older than the highest seen; returns false otherwise.</summary>
    public bool TryAccept(long token)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(token);
        while (true)
        {
            var current = Interlocked.Read(ref _highest);
            if (token < current)
            {
                return false;
            }

            if (token == current || Interlocked.CompareExchange(ref _highest, token, current) == current)
            {
                return true;
            }
        }
    }

    /// <summary>Accepts <paramref name="token"/> or throws <see cref="StaleFencingTokenException"/>.</summary>
    public void EnsureFresh(long token)
    {
        if (!TryAccept(token))
        {
            throw new StaleFencingTokenException(token, HighestToken);
        }
    }
}
