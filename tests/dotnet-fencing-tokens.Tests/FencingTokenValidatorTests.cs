// Copyright (c) 2026 Vladyslav Zaiets. Licensed under the MIT License.

namespace DotnetFencingTokens.Tests;

public class FencingTokenValidatorTests
{
    [Fact]
    public void EnsureFresh_IncreasingTokens_AreAccepted()
    {
        var validator = new FencingTokenValidator();
        validator.EnsureFresh(1);
        validator.EnsureFresh(1);
        validator.EnsureFresh(5);
        Assert.Equal(5, validator.HighestToken);
    }

    [Fact]
    public void EnsureFresh_OlderToken_Throws()
    {
        var validator = new FencingTokenValidator();
        validator.EnsureFresh(7);
        var ex = Assert.Throws<StaleFencingTokenException>(() => validator.EnsureFresh(6));
        Assert.Equal(6, ex.PresentedToken);
        Assert.Equal(7, ex.HighestToken);
    }

    [Fact]
    public void Ctor_SeededHighWaterMark_RejectsOlderTokens()
    {
        var validator = new FencingTokenValidator(initialHighestToken: 42);
        Assert.False(validator.TryAccept(41));
        Assert.True(validator.TryAccept(42));
    }

    [Fact]
    public void TryAccept_NonPositiveToken_Throws()
    {
        var validator = new FencingTokenValidator();
        Assert.Throws<ArgumentOutOfRangeException>(() => validator.TryAccept(0));
    }

    [Fact]
    public async Task TryAccept_ConcurrentWriters_HighWaterMarkIsMaximum()
    {
        var validator = new FencingTokenValidator();
        await Task.WhenAll(Enumerable.Range(1, 2000).Select(i => Task.Run(() => validator.TryAccept(i))));
        Assert.Equal(2000, validator.HighestToken);
        Assert.False(validator.TryAccept(1999));
    }
}
