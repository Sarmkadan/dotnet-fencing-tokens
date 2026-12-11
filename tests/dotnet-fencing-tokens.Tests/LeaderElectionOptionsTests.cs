// Copyright (c) 2026 Vladyslav Zaiets. Licensed under the MIT License.

using System.Globalization;

namespace DotnetFencingTokens.Tests;

public class LeaderElectionOptionsTests
{
    public static TheoryData<string, TimeSpan> OutOfRangeValues => new()
    {
        { nameof(LeaderElectionOptions.LeaseDuration), TimeSpan.FromHours(25) },
        { nameof(LeaderElectionOptions.LeaseDuration), TimeSpan.MaxValue },
        { nameof(LeaderElectionOptions.RenewInterval), TimeSpan.FromTicks(1) },
        { nameof(LeaderElectionOptions.RenewInterval), TimeSpan.Zero },
        { nameof(LeaderElectionOptions.RetryInterval), TimeSpan.FromDays(60) },
        { nameof(LeaderElectionOptions.RetryInterval), TimeSpan.FromSeconds(-1) },
        { nameof(LeaderElectionOptions.ClockSkewMargin), TimeSpan.FromMilliseconds(-1) },
        { nameof(LeaderElectionOptions.ClockSkewMargin), TimeSpan.FromHours(25) },
    };

    [Fact]
    public void Validate_Defaults_Pass()
    {
        new LeaderElectionOptions().Validate();
    }

    [Theory]
    [MemberData(nameof(OutOfRangeValues))]
    public void Validate_IntervalOutOfRange_ThrowsNamingProperty(string property, TimeSpan value)
    {
        var options = new LeaderElectionOptions();
        switch (property)
        {
            case nameof(LeaderElectionOptions.LeaseDuration): options.LeaseDuration = value; break;
            case nameof(LeaderElectionOptions.RenewInterval): options.RenewInterval = value; break;
            case nameof(LeaderElectionOptions.RetryInterval): options.RetryInterval = value; break;
            case nameof(LeaderElectionOptions.ClockSkewMargin): options.ClockSkewMargin = value; break;
            default: throw new InvalidOperationException($"Unknown property {property}.");
        }

        var ex = Assert.Throws<ArgumentException>(options.Validate);
        Assert.Contains(property, ex.Message, StringComparison.Ordinal);
        Assert.Equal(property, ex.ParamName);
    }

    [Fact]
    public void Validate_JitterFraction_BoundariesInclusive()
    {
        var options = new LeaderElectionOptions();

        options.JitterFraction = 0;
        options.Validate();
        options.JitterFraction = 0.5;
        options.Validate();

        foreach (var invalid in new[] { -0.01, 0.51, double.NaN, double.PositiveInfinity })
        {
            options.JitterFraction = invalid;
            var ex = Assert.Throws<ArgumentException>(options.Validate);
            Assert.Equal(nameof(LeaderElectionOptions.JitterFraction), ex.ParamName);
        }
    }

    [Fact]
    public void Validate_RelationBoundary()
    {
        var options = new LeaderElectionOptions
        {
            LeaseDuration = TimeSpan.FromSeconds(10),
            RenewInterval = TimeSpan.FromSeconds(8),
            ClockSkewMargin = TimeSpan.FromSeconds(2),
            JitterFraction = 0,
        };
        Assert.Throws<ArgumentException>(options.Validate);

        options.RenewInterval = TimeSpan.FromSeconds(7.999);
        options.Validate();
    }

    [Fact]
    public void Validate_Message_IsCultureInvariant()
    {
        var previous = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = new CultureInfo("de-DE");
            var options = new LeaderElectionOptions { RetryInterval = TimeSpan.FromDays(1.5) };

            var ex = Assert.Throws<ArgumentException>(options.Validate);
            Assert.Contains("1.12:00:00", ex.Message, StringComparison.Ordinal);
        }
        finally
        {
            CultureInfo.CurrentCulture = previous;
        }
    }
}
