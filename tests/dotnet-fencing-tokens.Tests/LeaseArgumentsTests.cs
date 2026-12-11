// Copyright (c) 2026 Vladyslav Zaiets. Licensed under the MIT License.

namespace DotnetFencingTokens.Tests;

public class LeaseArgumentsTests
{
    public static TheoryData<string> StoreKinds => new() { "InMemory", "Sqlite" };

    public static TheoryData<string, TimeSpan> StoreKindsWithOverMaxDuration()
    {
        var data = new TheoryData<string, TimeSpan>();
        foreach (var kind in new[] { "InMemory", "Sqlite" })
        {
            data.Add(kind, TimeSpan.MaxValue);
            data.Add(kind, TimeSpan.FromDays(366));
        }

        return data;
    }

    private static ILeaseStore CreateStore(string kind) => kind switch
    {
        "InMemory" => new InMemoryLeaseStore(),
        "Sqlite" => new SqliteLeaseStore("Data Source=file:config-tests?mode=memory&cache=shared"),
        _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, "Unknown store kind."),
    };

    [Theory]
    [MemberData(nameof(StoreKinds))]
    public async Task TryAcquire_NameOf201Chars_ThrowsArgumentException(string kind)
    {
        var store = CreateStore(kind);
        var ex = await Assert.ThrowsAsync<ArgumentException>(
            () => store.TryAcquireAsync(new string('n', 201), "a", TimeSpan.FromSeconds(10)));
        Assert.Equal("name", ex.ParamName);
    }

    [Theory]
    [MemberData(nameof(StoreKinds))]
    public async Task TryAcquire_HolderOf201Chars_ThrowsArgumentException(string kind)
    {
        var store = CreateStore(kind);
        var ex = await Assert.ThrowsAsync<ArgumentException>(
            () => store.TryAcquireAsync("shard-1", new string('h', 201), TimeSpan.FromSeconds(10)));
        Assert.Equal("holder", ex.ParamName);
    }

    [Fact]
    public async Task TryAcquire_NameOf200Chars_IsAccepted()
    {
        var store = new InMemoryLeaseStore();
        var lease = await store.TryAcquireAsync(new string('n', 200), "a", TimeSpan.FromSeconds(10));
        Assert.NotNull(lease);
        Assert.Equal(1, lease.Token);
    }

    [Theory]
    [MemberData(nameof(StoreKindsWithOverMaxDuration))]
    public async Task TryAcquire_DurationAboveMax_ThrowsArgumentOutOfRange(string kind, TimeSpan duration)
    {
        var store = CreateStore(kind);
        var ex = await Assert.ThrowsAsync<ArgumentOutOfRangeException>(
            () => store.TryAcquireAsync("shard-1", "a", duration));
        Assert.Equal("duration", ex.ParamName);
    }

    [Theory]
    [MemberData(nameof(StoreKinds))]
    public async Task TryRenew_LeaseWithOverlongName_ThrowsArgumentException(string kind)
    {
        var store = CreateStore(kind);
        var lease = new Lease(new string('n', 201), "a", 1, DateTimeOffset.UtcNow);
        var ex = await Assert.ThrowsAsync<ArgumentException>(
            () => store.TryRenewAsync(lease, TimeSpan.FromSeconds(10)));
        Assert.Equal("name", ex.ParamName);
    }
}
