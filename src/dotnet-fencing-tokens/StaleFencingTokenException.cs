// Copyright (c) 2026 Vladyslav Zaiets. Licensed under the MIT License.

namespace DotnetFencingTokens;

/// <summary>Thrown when a write carries a fencing token older than one already accepted by the resource.</summary>
public sealed class StaleFencingTokenException : InvalidOperationException
{
    /// <summary>Creates the exception for a rejected token.</summary>
    public StaleFencingTokenException(long presentedToken, long highestToken)
        : base($"Fencing token {presentedToken} is stale; the resource already accepted token {highestToken}.")
    {
        PresentedToken = presentedToken;
        HighestToken = highestToken;
    }

    /// <summary>Token that was rejected.</summary>
    public long PresentedToken { get; }

    /// <summary>Highest token accepted so far.</summary>
    public long HighestToken { get; }
}
