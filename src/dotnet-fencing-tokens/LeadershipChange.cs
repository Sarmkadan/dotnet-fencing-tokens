// Copyright (c) 2026 Vladyslav Zaiets. Licensed under the MIT License.

namespace DotnetFencingTokens;

/// <summary>Kind of a leadership transition observed by the local elector.</summary>
public enum LeadershipChangeKind
{
    /// <summary>The lease was acquired and the work started.</summary>
    Acquired,

    /// <summary>The lease could not be renewed in time; the work was cancelled.</summary>
    Lost,

    /// <summary>The leader stepped down voluntarily (work finished, failed or shutdown).</summary>
    Released,
}

/// <summary>A leadership transition of this process for one lease.</summary>
public sealed record LeadershipChange(string LeaseName, string Holder, long Token, LeadershipChangeKind Kind, DateTimeOffset At);
