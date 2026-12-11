// Copyright (c) 2026 Vladyslav Zaiets. Licensed under the MIT License.

using Microsoft.Extensions.Time.Testing;

namespace DotnetFencingTokens.Tests;

public class LeaderElectorOptionsSnapshotTests
{
    [Fact]
    public async Task Ctor_OptionsMutatedAfterConstruction_ElectorKeepsOriginalValues()
    {
        var clock = TestTime.NewClock();
        var store = new RecordingLeaseStore(new InMemoryLeaseStore(clock));
        var options = TestTime.Options("a");
        var elector = new LeaderElector(store, options, clock);

        options.LeaseDuration = TimeSpan.FromSeconds(99);

        await elector.RunWhenLeaderAsync("job", (LeadershipContext _) => Task.CompletedTask);

        var duration = Assert.Single(store.AcquireDurations);
        Assert.Equal(TimeSpan.FromSeconds(10), duration);
    }

    [Fact]
    public async Task Ctor_HolderIdMutatedAfterConstruction_HolderIdUnchanged()
    {
        var clock = TestTime.NewClock();
        var inner = new InMemoryLeaseStore(clock);
        var options = TestTime.Options("a");
        var elector = new LeaderElector(inner, options, clock);

        options.HolderId = "b";

        Assert.Equal("a", elector.HolderId);

        string? leaseHolder = null;
        await elector.RunWhenLeaderAsync("job", ctx => { leaseHolder = ctx.Lease.Holder; return Task.CompletedTask; });

        Assert.Equal("a", leaseHolder);
    }

    [Theory]
    [InlineData("   ")]
    [InlineData("\t")]
    public void Ctor_WhitespaceHolderId_Throws(string holderId)
    {
        var options = TestTime.Options("a");
        options.HolderId = holderId;

        var ex = Assert.Throws<ArgumentException>(() => new LeaderElector(new InMemoryLeaseStore(), options));
        Assert.Equal("options", ex.ParamName);
    }

    [Fact]
    public void Ctor_HolderIdOf201Chars_Throws()
    {
        var options = TestTime.Options("a");
        options.HolderId = new string('h', 201);

        var ex = Assert.Throws<ArgumentException>(() => new LeaderElector(new InMemoryLeaseStore(), options));
        Assert.Equal("options", ex.ParamName);
    }

    [Fact]
    public void Ctor_HolderIdOf200Chars_IsAccepted()
    {
        var holderId = new string('h', 200);
        var options = TestTime.Options(holderId);

        var elector = new LeaderElector(new InMemoryLeaseStore(), options);

        Assert.Equal(holderId, elector.HolderId);
    }

    [Fact]
    public void Ctor_HolderIdWithNewline_Throws()
    {
        var options = TestTime.Options("node\n1");

        var ex = Assert.Throws<ArgumentException>(() => new LeaderElector(new InMemoryLeaseStore(), options));
        Assert.Equal("options", ex.ParamName);
    }

    [Fact]
    public void Ctor_EmptyHolderId_UsesGeneratedDefault()
    {
        var options = TestTime.Options("a");
        options.HolderId = string.Empty;

        var elector = new LeaderElector(new InMemoryLeaseStore(), options);

        Assert.StartsWith(Environment.MachineName, elector.HolderId, StringComparison.Ordinal);
    }

    /// <summary>Forwards to an inner store and records the duration passed to each <see cref="TryAcquireAsync"/> call.</summary>
    private sealed class RecordingLeaseStore(ILeaseStore inner) : ILeaseStore
    {
        public List<TimeSpan> AcquireDurations { get; } = [];

        public Task<Lease?> TryAcquireAsync(string name, string holder, TimeSpan duration, CancellationToken cancellationToken = default)
        {
            AcquireDurations.Add(duration);
            return inner.TryAcquireAsync(name, holder, duration, cancellationToken);
        }

        public Task<Lease?> TryRenewAsync(Lease lease, TimeSpan duration, CancellationToken cancellationToken = default) =>
            inner.TryRenewAsync(lease, duration, cancellationToken);

        public Task<bool> ReleaseAsync(Lease lease, CancellationToken cancellationToken = default) =>
            inner.ReleaseAsync(lease, cancellationToken);

        public Task<Lease?> GetAsync(string name, CancellationToken cancellationToken = default) =>
            inner.GetAsync(name, cancellationToken);
    }
}
