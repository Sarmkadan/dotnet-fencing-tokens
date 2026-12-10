// Copyright (c) 2026 Vladyslav Zaiets. Licensed under the MIT License.

namespace DotnetFencingTokens;

/// <summary>Work that must run on exactly one instance at a time, hosted via <c>AddLeaderElectedService</c>.</summary>
public interface ILeaderElectedService
{
    /// <summary>Runs while this instance is leader. Must stop promptly when the context token is cancelled.</summary>
    Task RunAsLeaderAsync(LeadershipContext context);
}
