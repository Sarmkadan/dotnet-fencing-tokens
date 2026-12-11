// Copyright (c) 2026 Vladyslav Zaiets. Licensed under the MIT License.

namespace DotnetFencingTokens.Tests;

public class FencingTokenValidatorModelTests
{
    private const int TokensPerRun = 500;
    private const int ParallelTasks = 8;
    private const int TokensPerTask = 20_000;

    public static IEnumerable<object[]> Seeds() => Enumerable.Range(1, 200).Select(seed => new object[] { seed });

    [Theory]
    [MemberData(nameof(Seeds))]
    public void TryAccept_MatchesReferenceModel(int seed)
    {
        var random = new Random(seed);
        long initial = random.NextInt64(0, 11);
        var validator = new FencingTokenValidator(initial);
        long max = initial;
        long previous = 0;
        Assert.Equal(max, validator.HighestToken);

        for (int i = 0; i < TokensPerRun; i++)
        {
            long token = NextToken(random, previous);
            previous = token;

            bool expectedAccept = token >= max;
            if (expectedAccept)
            {
                max = token;
            }

            bool accepted = validator.TryAccept(token);
            Assert.Equal(expectedAccept, accepted);
            Assert.Equal(max, validator.HighestToken);
        }
    }

    [Theory]
    [MemberData(nameof(Seeds))]
    public void EnsureFresh_ThrowsExactlyWhenModelRejects(int seed)
    {
        var random = new Random(seed);
        long initial = random.NextInt64(0, 11);
        var validator = new FencingTokenValidator(initial);
        long max = initial;
        long previous = 0;

        for (int i = 0; i < TokensPerRun; i++)
        {
            long token = NextToken(random, previous);
            previous = token;

            if (token >= max)
            {
                validator.EnsureFresh(token);
                max = token;
            }
            else
            {
                var ex = Assert.Throws<StaleFencingTokenException>(() => validator.EnsureFresh(token));
                Assert.Equal(token, ex.PresentedToken);
                Assert.Equal(max, ex.HighestToken);
                Assert.True(ex.HighestToken >= ex.PresentedToken);
            }

            Assert.Equal(max, validator.HighestToken);
        }
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(long.MinValue + 1)]
    [InlineData(long.MinValue)]
    public void NonPositiveToken_Throws_AndLeavesHighestUnchanged(long token)
    {
        var validator = new FencingTokenValidator(initialHighestToken: 7);

        Assert.Throws<ArgumentOutOfRangeException>(() => validator.TryAccept(token));
        Assert.Equal(7, validator.HighestToken);

        Assert.Throws<ArgumentOutOfRangeException>(() => validator.EnsureFresh(token));
        Assert.Equal(7, validator.HighestToken);

        Assert.True(validator.TryAccept(7));
        Assert.Equal(7, validator.HighestToken);
    }

    [Theory]
    [MemberData(nameof(Seeds))]
    public void RandomNonPositiveTokens_Throw_AndNeverMoveHighest(int seed)
    {
        var random = new Random(seed);
        var validator = new FencingTokenValidator(random.NextInt64(0, 11));
        long before = validator.HighestToken;

        for (int i = 0; i < 100; i++)
        {
            // Upper bound is exclusive, so this covers long.MinValue through 0.
            long bad = random.NextInt64(long.MinValue, 1);

            Assert.Throws<ArgumentOutOfRangeException>(() => validator.TryAccept(bad));
            Assert.Throws<ArgumentOutOfRangeException>(() => validator.EnsureFresh(bad));
            Assert.Equal(before, validator.HighestToken);
        }
    }

    [Fact]
    public async Task ConcurrentWriters_EachAcceptedSequenceIsMonotonic_AndHighestIsGlobalMax()
    {
        var validator = new FencingTokenValidator();

        var results = await Task.WhenAll(
            Enumerable.Range(1, ParallelTasks).Select(seed => Task.Run(() => RunWriter(validator, seed))));

        long expectedMax = results.Max(r => r.MaxInput);
        Assert.Equal(expectedMax, validator.HighestToken);
        Assert.Equal(expectedMax, results.SelectMany(r => r.Accepted).Max());

        foreach (var result in results)
        {
            Assert.Equal(0, result.Violations);
            for (int i = 1; i < result.Accepted.Count; i++)
            {
                Assert.True(
                    result.Accepted[i] >= result.Accepted[i - 1],
                    $"accepted {result.Accepted[i]} after {result.Accepted[i - 1]} in the same task");
            }
        }
    }

    // Small values, repeats of the previous token, and values near long.MaxValue.
    private static long NextToken(Random random, long previous)
    {
        int roll = random.Next(20);
        if (roll == 0)
        {
            return long.MaxValue - 3 + random.NextInt64(4);
        }

        if (roll <= 5 && previous > 0)
        {
            return previous;
        }

        return random.NextInt64(1, 21);
    }

    private sealed record WriterResult(List<long> Accepted, long MaxInput, int Violations);

    private static WriterResult RunWriter(FencingTokenValidator validator, int seed)
    {
        var random = new Random(seed);
        var accepted = new List<long>();
        long maxInput = 0;
        long previous = 0;
        int violations = 0;

        for (int i = 0; i < TokensPerTask; i++)
        {
            long token = NextToken(random, previous);
            previous = token;
            maxInput = Math.Max(maxInput, token);

            // The highest value only rises, so a read taken before the call is a lower bound
            // on the highest value at the moment of the decision.
            long observedBefore = validator.HighestToken;
            if (validator.TryAccept(token))
            {
                if (token < observedBefore)
                {
                    violations++;
                }

                accepted.Add(token);
            }
            else if (validator.HighestToken <= token)
            {
                // A rejection means token < highest at decision time, which is <= any later read.
                violations++;
            }
        }

        return new WriterResult(accepted, maxInput, violations);
    }
}
