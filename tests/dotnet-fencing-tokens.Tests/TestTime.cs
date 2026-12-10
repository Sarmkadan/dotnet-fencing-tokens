// Copyright (c) 2026 Vladyslav Zaiets. Licensed under the MIT License.

using Microsoft.Extensions.Time.Testing;

namespace DotnetFencingTokens.Tests;

internal static class TestTime
{
    public static FakeTimeProvider NewClock() => new(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));

    /// <summary>Advances fake time in small steps, yielding real time so async continuations run, until the condition holds.</summary>
    public static async Task PumpUntilAsync(FakeTimeProvider clock, Func<bool> condition, TimeSpan step, int maxSteps = 400)
    {
        for (var i = 0; i < maxSteps; i++)
        {
            if (condition())
            {
                return;
            }

            clock.Advance(step);
            await Task.Delay(3);
        }

        if (!condition())
        {
            throw new TimeoutException("Condition was not reached while pumping fake time.");
        }
    }

    public static async Task PumpForAsync(FakeTimeProvider clock, TimeSpan total, TimeSpan step)
    {
        var end = clock.GetUtcNow() + total;
        while (clock.GetUtcNow() < end)
        {
            clock.Advance(step);
            await Task.Delay(3);
        }
    }

    public static LeaderElectionOptions Options(string holder) => new()
    {
        HolderId = holder,
        LeaseDuration = TimeSpan.FromSeconds(10),
        RenewInterval = TimeSpan.FromSeconds(3),
        RetryInterval = TimeSpan.FromSeconds(1),
        ClockSkewMargin = TimeSpan.FromSeconds(2),
        JitterFraction = 0,
    };
}
