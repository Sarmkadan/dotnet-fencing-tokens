// Copyright (c) 2026 Vladyslav Zaiets. Licensed under the MIT License.

using Microsoft.Extensions.Time.Testing;

namespace DotnetFencingTokens.Tests;

/// <summary>Seeded randomized schedules: three electors share one lease under store faults, clock jumps and restarts.</summary>
public sealed class LeaderElectionSimulationTests
{
    private const int ScheduleCount = 200;
    private const int BaseSeed = 20261211;
    private const int NodeCount = 3;
    private const int MinEvents = 8;
    private const int MaxEvents = 14;
    private const int MaxDrainSteps = 10;
    private const string LeaseName = "simulation";
    private static readonly TimeSpan Step = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan WriteInterval = TimeSpan.FromSeconds(1);

    [Fact]
    public async Task RandomizedSchedules_NeverOverlapLeadersAndTokensNeverRegress()
    {
        var master = new Random(BaseSeed);
        for (var index = 0; index < ScheduleCount; index++)
        {
            var seed = master.Next();
            try
            {
                using var simulation = new Simulation(seed);
                await simulation.RunAsync();
            }
            catch (Exception ex)
            {
                throw new InvalidOperationException($"Schedule {index} failed; reproduce with seed {seed}: {ex.Message}", ex);
            }
        }
    }

    private enum EventKind
    {
        Tick,
        RenewFault,
        AcquireFault,
        ClockJump,
        Cancel,
        Restart,
    }

    private readonly record struct SimEvent(EventKind Kind, int Node, bool Enable, TimeSpan Jump, int PumpSteps);

    private sealed class Node(LeaderElector elector, FaultyLeaseStore store)
    {
        public LeaderElector Elector { get; } = elector;

        public FaultyLeaseStore Store { get; } = store;

        public CancellationTokenSource Cts { get; set; } = new();

        public Task Run { get; set; } = Task.CompletedTask;

        /// <summary>Leadership context while the work is running; null otherwise.</summary>
        public volatile LeadershipContext? Active;
    }

    private sealed class Simulation : IDisposable
    {
        private readonly int _seed;
        private readonly FakeTimeProvider _clock = TestTime.NewClock();
        private readonly List<long> _accepted = [];
        private readonly FencedResource<List<long>> _resource;
        private readonly Node[] _nodes = new Node[NodeCount];
        private readonly TimeSpan _margin = TestTime.Options("probe").ClockSkewMargin;
        private int _checked;
        private long _lastToken;

        public Simulation(int seed)
        {
            _seed = seed;
            _resource = new FencedResource<List<long>>(_accepted);
            var shared = new InMemoryLeaseStore(_clock);
            for (var i = 0; i < NodeCount; i++)
            {
                var store = new FaultyLeaseStore(shared);
                var options = TestTime.Options($"node-{i}");
                options.JitterFraction = 0.1;
                _nodes[i] = new Node(new LeaderElector(store, options, _clock, new Random(seed + i + 1)), store);
            }
        }

        public async Task RunAsync()
        {
            try
            {
                foreach (var node in _nodes)
                {
                    Start(node);
                }

                foreach (var ev in BuildSchedule(new Random(_seed)))
                {
                    Apply(ev);
                    Check();
                    for (var step = 0; step < ev.PumpSteps; step++)
                    {
                        await TestTime.PumpForAsync(_clock, Step, Step);
                        Check();
                    }
                }

                foreach (var node in _nodes)
                {
                    node.Cts.Cancel();
                }

                for (var step = 0; !_nodes.All(n => n.Run.IsCompleted); step++)
                {
                    var pending = _nodes.Count(n => !n.Run.IsCompleted);
                    if (step == MaxDrainSteps)
                    {
                        throw new TimeoutException($"{pending} RunWhenLeaderAsync task(s) still running after {MaxDrainSteps} pump steps.");
                    }

                    await TestTime.PumpForAsync(_clock, Step, Step);
                    Check();
                }

                Check();
            }
            finally
            {
                foreach (var node in _nodes)
                {
                    node.Cts.Cancel();
                }
            }
        }

        public void Dispose() => _resource.Dispose();

        private void Start(Node node)
        {
            node.Cts = new CancellationTokenSource();
            node.Run = node.Elector.RunWhenLeaderAsync(LeaseName, ctx => WorkAsync(node, ctx), node.Cts.Token);
        }

        private async Task WorkAsync(Node node, LeadershipContext ctx)
        {
            node.Active = ctx;
            try
            {
                while (true)
                {
                    try
                    {
                        await _resource.UseAsync(ctx.FencingToken, (log, _) =>
                        {
                            lock (log)
                            {
                                log.Add(ctx.FencingToken);
                            }

                            return Task.CompletedTask;
                        }, ctx.CancellationToken);
                    }
                    catch (StaleFencingTokenException)
                    {
                        // A write from a superseded term is expected to be refused.
                    }

                    await Task.Delay(WriteInterval, _clock, ctx.CancellationToken);
                }
            }
            catch (OperationCanceledException) when (ctx.CancellationToken.IsCancellationRequested)
            {
            }
            finally
            {
                node.Active = null;
            }
        }

        private void Apply(SimEvent ev)
        {
            var node = _nodes[ev.Node];
            switch (ev.Kind)
            {
                case EventKind.RenewFault:
                    node.Store.FailRenew = ev.Enable;
                    break;
                case EventKind.AcquireFault:
                    node.Store.FailAcquire = ev.Enable;
                    break;
                case EventKind.ClockJump:
                    _clock.Advance(ev.Jump);
                    break;
                case EventKind.Cancel:
                    node.Cts.Cancel();
                    break;
                case EventKind.Restart when node.Run.IsCompleted:
                    Start(node);
                    break;
            }
        }

        private void Check()
        {
            var now = _clock.GetUtcNow();
            var leaders = _nodes
                .Where(n => n.Active is { } ctx && now < ctx.Lease.ExpiresAt - _margin)
                .Select(n => n.Elector.HolderId)
                .ToList();
            if (leaders.Count > 1)
            {
                throw new InvalidOperationException($"{leaders.Count} nodes were running leader work before their lease deadline at {now:O}: {string.Join(", ", leaders)}.");
            }

            foreach (var node in _nodes)
            {
                if (node.Run.IsFaulted)
                {
                    throw new InvalidOperationException($"{node.Elector.HolderId} faulted: {node.Run.Exception?.GetBaseException().Message}");
                }
            }

            lock (_accepted)
            {
                for (; _checked < _accepted.Count; _checked++)
                {
                    if (_accepted[_checked] < _lastToken)
                    {
                        throw new InvalidOperationException($"Accepted fencing token went back from {_lastToken} to {_accepted[_checked]}.");
                    }

                    _lastToken = _accepted[_checked];
                }
            }
        }

        private static List<SimEvent> BuildSchedule(Random random)
        {
            var events = new List<SimEvent>();
            var count = random.Next(MinEvents, MaxEvents + 1);
            for (var i = 0; i < count; i++)
            {
                var kind = random.Next(100) switch
                {
                    < 15 => EventKind.RenewFault,
                    < 30 => EventKind.AcquireFault,
                    < 45 => EventKind.ClockJump,
                    < 60 => EventKind.Cancel,
                    < 75 => EventKind.Restart,
                    _ => EventKind.Tick,
                };

                // Occasionally a GC-style pause of up to 2x LeaseDuration; otherwise a short jump.
                var jump = kind == EventKind.ClockJump
                    ? TimeSpan.FromMilliseconds(random.Next(3) == 0 ? random.Next(100, 20_001) : random.Next(100, 3_001))
                    : TimeSpan.Zero;
                events.Add(new SimEvent(kind, random.Next(NodeCount), random.Next(2) == 0, jump, random.Next(1, 3)));
            }

            return events;
        }
    }
}
