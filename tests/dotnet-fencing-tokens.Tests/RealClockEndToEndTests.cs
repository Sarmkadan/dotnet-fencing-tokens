// Copyright (c) 2026 Vladyslav Zaiets. Licensed under the MIT License.

using System.Diagnostics;
using Microsoft.Data.Sqlite;

namespace DotnetFencingTokens.Tests;

[Trait("Category", "Slow")]
public sealed class RealClockEndToEndTests : IDisposable
{
    private const string LeaseName = "e2e";
    private static readonly TimeSpan StepDownAt = TimeSpan.FromMilliseconds(1500);
    private static readonly TimeSpan PauseAt = TimeSpan.FromMilliseconds(2500);
    private static readonly TimeSpan PauseDuration = TimeSpan.FromSeconds(2);

    // Later than the usual 4 s: the paused leader's write comes ~4.5 s, so the takeover must be well before it.
    private static readonly TimeSpan RunEnd = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan WriteInterval = TimeSpan.FromMilliseconds(20);
    private static readonly TimeSpan CompletionLimit = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan HardLimit = TimeSpan.FromSeconds(15);

    private readonly string _path = Path.Combine(Path.GetTempPath(), $"fencing-e2e-{Guid.NewGuid():N}.db");
    private readonly string _connectionString;

    public RealClockEndToEndTests()
    {
        _connectionString = $"Data Source={_path};Default Timeout=30";
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        foreach (var file in new[] { _path, _path + "-wal", _path + "-shm", _path + "-journal" })
        {
            File.Delete(file);
        }
    }

    [Fact]
    public async Task ThreeElectorsOnSharedSqliteFile_HandOversKeepTokensMonotonicAndWritersFenced()
    {
        await new SqliteLeaseStore(_connectionString).EnsureSchemaAsync();

        var recorder = new Recorder();
        using var resource = new FencedResource<Recorder>(recorder);
        var nodes = Enumerable.Range(0, 3).Select(i => CreateNode($"node-{i}")).ToArray();
        var outcomes = Array.Empty<Exception?>();
        Node? paused = null;
        var finalCancelTicks = 0L;
        try
        {
            var runs = nodes
                .Select(node => node.Elector.RunWhenLeaderAsync(LeaseName, ctx => WriteWhileLeaderAsync(ctx, node, resource), node.Cts.Token))
                .Select(AwaitOutcomeAsync)
                .ToArray();

            // Step down the current leader gracefully: its work is cancelled and the lease is released.
            await Task.Delay(StepDownAt);
            var stepDown = nodes.FirstOrDefault(n => n.Leading);
            Assert.NotNull(stepDown);
            await stepDown.Cts.CancelAsync();

            // Pause another leader: its renewals stall and its work ignores the token, so its lease expires.
            await Task.Delay(PauseAt - StepDownAt);
            paused = nodes.FirstOrDefault(n => n != stepDown && n.Leading);
            Assert.NotNull(paused);
            Interlocked.Exchange(ref paused.PauseRequested, 1);

            await Task.Delay(RunEnd - PauseAt);

            finalCancelTicks = Stopwatch.GetTimestamp();
            foreach (var node in nodes)
            {
                await node.Cts.CancelAsync();
            }

            outcomes = await Task.WhenAll(runs).WaitAsync(HardLimit);
            Assert.True(Stopwatch.GetElapsedTime(finalCancelTicks) < CompletionLimit,
                $"Electors took {Stopwatch.GetElapsedTime(finalCancelTicks)} to finish after the final cancellation.");

            Assert.True(paused!.ZombieRejected, "The paused leader's stale write was not rejected by the fence.");
        }
        finally
        {
            foreach (var node in nodes)
            {
                await node.Cts.CancelAsync();
            }
        }

        var unexpected = outcomes.OfType<Exception>().Where(e => e is not (OperationCanceledException or StaleFencingTokenException)).ToArray();
        Assert.Empty(unexpected);

        var log = recorder.Log.ToArray();
        Assert.NotEmpty(log);

        for (var i = 1; i < log.Length; i++)
        {
            Assert.True(log[i].Token >= log[i - 1].Token,
                $"Token regressed from {log[i - 1].Token} ({log[i - 1].NodeId}) to {log[i].Token} ({log[i].NodeId}) at write {i}.");
        }

        foreach (var group in log.GroupBy(entry => entry.Token))
        {
            Assert.True(group.Select(entry => entry.NodeId).Distinct().Count() == 1,
                $"Token {group.Key} was written by more than one node: {string.Join(", ", group.Select(entry => entry.NodeId).Distinct())}.");
        }

        var distinctTokens = log.Select(entry => entry.Token).Distinct().Count();
        Assert.True(distinctTokens >= 3, $"Expected at least 3 distinct tokens (two hand-overs), saw {distinctTokens}.");
    }

    private Node CreateNode(string id)
    {
        var store = new StallingLeaseStore(new SqliteLeaseStore(_connectionString));
        var options = new LeaderElectionOptions
        {
            HolderId = id,
            LeaseDuration = TimeSpan.FromMilliseconds(1200),
            RenewInterval = TimeSpan.FromMilliseconds(300),
            RetryInterval = TimeSpan.FromMilliseconds(150),
            ClockSkewMargin = TimeSpan.FromMilliseconds(300),
            JitterFraction = 0.1,
        };
        return new Node(id, store, new LeaderElector(store, options));
    }

    private static async Task<Exception?> AwaitOutcomeAsync(Task run)
    {
        try
        {
            await run.ConfigureAwait(false);
            return null;
        }
        catch (Exception ex)
        {
            return ex;
        }
    }

    private static async Task WriteWhileLeaderAsync(LeadershipContext ctx, Node node, FencedResource<Recorder> resource)
    {
        var ct = ctx.CancellationToken;
        node.Leading = true;
        try
        {
            while (!ct.IsCancellationRequested)
            {
                if (Interlocked.Exchange(ref node.PauseRequested, 0) == 1)
                {
                    // Simulated pause: stall renewals and ignore the token, then write with the stale token as a zombie would.
                    var staleToken = ctx.FencingToken;
                    node.Store.StallRenewals(PauseDuration);
                    await Task.Delay(PauseDuration).ConfigureAwait(false);
                    try
                    {
                        await WriteAsync(resource, node.Id, staleToken, CancellationToken.None).ConfigureAwait(false);
                    }
                    catch (StaleFencingTokenException)
                    {
                        node.ZombieRejected = true;
                    }

                    return;
                }

                try
                {
                    await WriteAsync(resource, node.Id, ctx.FencingToken, ct).ConfigureAwait(false);
                }
                catch (StaleFencingTokenException)
                {
                    // A newer term already wrote, so the fence rejected this stale leader. Expected during a takeover.
                    return;
                }

                await Task.Delay(WriteInterval, ct).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
        finally
        {
            node.Leading = false;
        }
    }

    private static Task WriteAsync(FencedResource<Recorder> resource, string nodeId, long token, CancellationToken ct) =>
        resource.UseAsync(token, (recorder, _) =>
        {
            recorder.Log.Add((nodeId, token));
            return Task.CompletedTask;
        }, ct);

    private sealed class Recorder
    {
        public List<(string NodeId, long Token)> Log { get; } = [];
    }

    private sealed class Node(string id, StallingLeaseStore store, LeaderElector elector)
    {
        public string Id { get; } = id;
        public StallingLeaseStore Store { get; } = store;
        public LeaderElector Elector { get; } = elector;
        public CancellationTokenSource Cts { get; } = new();
        public volatile bool Leading;
        public int PauseRequested;
        public volatile bool ZombieRejected;
    }

    /// <summary>Delegates to the real store, but can hold back renewals to imitate a paused process.</summary>
    private sealed class StallingLeaseStore(ILeaseStore inner) : ILeaseStore
    {
        private volatile Task _renewStall = Task.CompletedTask;

        public void StallRenewals(TimeSpan duration) => _renewStall = Task.Delay(duration);

        public Task<Lease?> TryAcquireAsync(string name, string holder, TimeSpan duration, CancellationToken cancellationToken = default) =>
            inner.TryAcquireAsync(name, holder, duration, cancellationToken);

        public async Task<Lease?> TryRenewAsync(Lease lease, TimeSpan duration, CancellationToken cancellationToken = default)
        {
            await _renewStall.WaitAsync(cancellationToken).ConfigureAwait(false);
            return await inner.TryRenewAsync(lease, duration, cancellationToken).ConfigureAwait(false);
        }

        public Task<bool> ReleaseAsync(Lease lease, CancellationToken cancellationToken = default) =>
            inner.ReleaseAsync(lease, cancellationToken);

        public Task<Lease?> GetAsync(string name, CancellationToken cancellationToken = default) =>
            inner.GetAsync(name, cancellationToken);
    }
}
