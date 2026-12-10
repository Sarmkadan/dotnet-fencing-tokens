// Copyright (c) 2026 Vladyslav Zaiets. Licensed under the MIT License.

namespace DotnetFencingTokens.Tests;

public class FencedResourceTests
{
    [Fact]
    public async Task UseAsync_StaleTokenAfterNewerWrite_IsRejectedAndOperationNotRun()
    {
        using var resource = new FencedResource<List<string>>([]);
        await resource.UseAsync(2, (list, _) => { list.Add("new"); return Task.CompletedTask; });

        var ran = false;
        await Assert.ThrowsAsync<StaleFencingTokenException>(() =>
            resource.UseAsync(1, (list, _) => { ran = true; list.Add("old"); return Task.CompletedTask; }));

        Assert.False(ran);
        var items = await resource.UseAsync(2, (list, _) => Task.FromResult(list.ToArray()));
        Assert.Equal(["new"], items);
    }

    [Fact]
    public async Task UseAsync_SerializesValidationWithOperation()
    {
        using var resource = new FencedResource<List<long>>([]);
        var tokens = Enumerable.Range(1, 200).Select(i => (long)i).OrderBy(_ => Random.Shared.Next()).ToArray();

        await Task.WhenAll(tokens.Select(t => Task.Run(async () =>
        {
            try
            {
                await resource.UseAsync(t, (list, _) => { list.Add(t); return Task.CompletedTask; });
            }
            catch (StaleFencingTokenException)
            {
            }
        })));

        var written = await resource.UseAsync(200, (list, _) => Task.FromResult(list.ToArray()));
        Assert.Equal(written.OrderBy(x => x), written);
    }
}
