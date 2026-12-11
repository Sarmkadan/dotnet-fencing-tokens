// Copyright (c) 2026 Vladyslav Zaiets. Licensed under the MIT License.

using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Time.Testing;

namespace DotnetFencingTokens.Tests;

/// <summary>
/// Seeded differential fuzzing: drives <see cref="InMemoryLeaseStore"/> and <see cref="SqliteLeaseStore"/> with the same
/// random operation sequence on one fake clock, and fails when their results differ or a lease invariant breaks.
/// </summary>
public sealed class LeaseStoreDifferentialTests
{
    private const int OperationCount = 200;
    private const int LogTailLength = 20;
    private const int MaxAdvanceMs = 12000;
    private static readonly string[] Names = ["s1", "s2", "s3"];
    private static readonly string[] Holders = ["a", "b", "c"];
    private static readonly TimeSpan[] Durations = [TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(10)];

    public static IEnumerable<object[]> Seeds() => Enumerable.Range(1, 20).Select(seed => new object[] { seed });

    [Theory]
    [MemberData(nameof(Seeds))]
    public async Task RandomOperations_InMemoryAndSqlite_Agree(int seed)
    {
        var clock = TestTime.NewClock();
        var path = Path.Combine(AppContext.BaseDirectory, $"diff-{Guid.NewGuid():N}.db");
        try
        {
            var sqlite = new SqliteLeaseStore($"Data Source={path};Default Timeout=30", timeProvider: clock);
            await sqlite.EnsureSchemaAsync();
            await new DifferentialRun(seed, clock, new InMemoryLeaseStore(clock), sqlite, "in-memory", "sqlite").ExecuteAsync();
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            File.Delete(path);
        }
    }

    [Fact]
    public async Task Generator_SameSeed_ProducesSameOperationLog()
    {
        var first = await RunInMemoryOnlyAsync(7);
        var second = await RunInMemoryOnlyAsync(7);

        Assert.Equal(OperationCount, first.Count);
        Assert.Equal(first, second);
    }

    private static async Task<IReadOnlyList<string>> RunInMemoryOnlyAsync(int seed)
    {
        var clock = TestTime.NewClock();
        return await new DifferentialRun(seed, clock, new InMemoryLeaseStore(clock), new InMemoryLeaseStore(clock), "memory-1", "memory-2")
            .ExecuteAsync();
    }

    private static string Seconds(TimeSpan duration) => $"{duration.TotalSeconds:0}s";

    private sealed class DifferentialFailureException(string message, Exception? inner) : Exception(message, inner);

    private sealed class DifferentialRun(
        int seed,
        FakeTimeProvider clock,
        ILeaseStore leftStore,
        ILeaseStore rightStore,
        string leftName,
        string rightName)
    {
        private readonly Random _random = new(seed);
        private readonly DateTimeOffset _start = clock.GetUtcNow();
        private readonly List<string> _log = [];
        private readonly List<Lease> _leftLeases = [];
        private readonly List<Lease> _rightLeases = [];
        private Dictionary<string, Lease?> _leftState = new();
        private Dictionary<string, Lease?> _rightState = new();
        private int _operation;
        private string _pending = "(none)";

        public async Task<IReadOnlyList<string>> ExecuteAsync()
        {
            _leftState = await SnapshotAsync(leftStore);
            _rightState = await SnapshotAsync(rightStore);
            for (_operation = 0; _operation < OperationCount; _operation++)
            {
                try
                {
                    await StepAsync();
                }
                catch (Exception ex) when (ex is not DifferentialFailureException)
                {
                    throw Failure($"{ex.GetType().Name} escaped a store call: {ex.Message}", ex);
                }
            }

            return _log;
        }

        private async Task StepAsync()
        {
            var now = clock.GetUtcNow();
            var roll = _random.Next(100);
            if (roll < 25)
            {
                await AcquireAsync(now, Pick(Names), Pick(Holders), Pick(Durations));
            }
            else if (roll < 45)
            {
                await RenewAsync(now);
            }
            else if (roll < 60)
            {
                await ReleaseAsync(now);
            }
            else if (roll < 70)
            {
                await GetOperationAsync();
            }
            else
            {
                await AdvanceAsync(now);
            }
        }

        private async Task AcquireAsync(DateTimeOffset now, string name, string holder, TimeSpan duration)
        {
            _pending = $"Acquire({name}, {holder}, {Seconds(duration)})";
            var leftResult = await leftStore.TryAcquireAsync(name, holder, duration);
            var rightResult = await rightStore.TryAcquireAsync(name, holder, duration);
            Track(leftResult, rightResult);
            Log($"left={Describe(leftResult)} right={Describe(rightResult)}");

            RequireSame(leftResult, rightResult, "acquire result");
            CheckAcquire(leftName, name, holder, duration, now, _leftState[name], leftResult);
            CheckAcquire(rightName, name, holder, duration, now, _rightState[name], rightResult);
            await CheckStateAsync(name, tokenMustStay: false);
        }

        private async Task RenewAsync(DateTimeOffset now)
        {
            var name = Pick(Names);
            var holder = Pick(Holders);
            var duration = Pick(Durations);
            _pending = $"Renew({name}, {holder}, {Seconds(duration)})";

            var leftCandidates = Candidates(_leftLeases, name, holder);
            var rightCandidates = Candidates(_rightLeases, name, holder);
            Require(
                leftCandidates.Count == rightCandidates.Count,
                $"lease candidates diverged for {name}/{holder}: left={leftCandidates.Count}, right={rightCandidates.Count}");
            if (leftCandidates.Count == 0)
            {
                await AcquireAsync(now, name, holder, duration);
                return;
            }

            // Same index in both stores; includes stale leases returned before a takeover, release or expiry.
            var index = _random.Next(leftCandidates.Count);
            var leftLease = leftCandidates[index];
            var rightLease = rightCandidates[index];
            _pending = $"Renew({Describe(leftLease)}, {Seconds(duration)})";

            var leftResult = await leftStore.TryRenewAsync(leftLease, duration);
            var rightResult = await rightStore.TryRenewAsync(rightLease, duration);
            Track(leftResult, rightResult);
            Log($"left={Describe(leftResult)} right={Describe(rightResult)}");

            RequireSame(leftResult, rightResult, "renew result");
            CheckRenew(leftName, leftLease, leftResult, _leftState[name], duration, now);
            CheckRenew(rightName, rightLease, rightResult, _rightState[name], duration, now);
            await CheckStateAsync(name, tokenMustStay: true);
        }

        private async Task ReleaseAsync(DateTimeOffset now)
        {
            var name = Pick(Names);
            var holder = Pick(Holders);
            _pending = $"Release({name}, {holder})";

            var leftCandidates = Candidates(_leftLeases, name, holder);
            var rightCandidates = Candidates(_rightLeases, name, holder);
            Require(
                leftCandidates.Count == rightCandidates.Count,
                $"lease candidates diverged for {name}/{holder}: left={leftCandidates.Count}, right={rightCandidates.Count}");
            if (leftCandidates.Count == 0)
            {
                await AcquireAsync(now, name, holder, Pick(Durations));
                return;
            }

            var index = _random.Next(leftCandidates.Count);
            var leftLease = leftCandidates[index];
            var rightLease = rightCandidates[index];
            _pending = $"Release({Describe(leftLease)})";

            var leftReleased = await leftStore.ReleaseAsync(leftLease);
            var rightReleased = await rightStore.ReleaseAsync(rightLease);
            Log($"left={leftReleased} right={rightReleased}");

            Require(leftReleased == rightReleased, $"stores disagree on release result: left={leftReleased}, right={rightReleased}");
            CheckRelease(leftName, leftLease, leftReleased, _leftState[name]);
            CheckRelease(rightName, rightLease, rightReleased, _rightState[name]);
            await CheckStateAsync(name, tokenMustStay: true);
        }

        private async Task GetOperationAsync()
        {
            var name = Pick(Names);
            _pending = $"Get({name})";

            var leftResult = await leftStore.GetAsync(name);
            var rightResult = await rightStore.GetAsync(name);
            Log($"left={Describe(leftResult)} right={Describe(rightResult)}");

            RequireSame(leftResult, rightResult, $"Get({name})");
            RequireSame(leftResult, _leftState[name], $"Get({name}) against the state before the operation");
            await CheckStateAsync(null, tokenMustStay: false);
        }

        private async Task AdvanceAsync(DateTimeOffset now)
        {
            var milliseconds = ChooseAdvanceMs(now);
            _pending = $"Advance({milliseconds}ms)";
            clock.Advance(TimeSpan.FromMilliseconds(milliseconds));
            Log("ok");

            await CheckStateAsync(null, tokenMustStay: false);
        }

        // Boundary picks: 0 ms, exactly the remaining time to a live lease's expiry, and one ms either side of it.
        private int ChooseAdvanceMs(DateTimeOffset now)
        {
            var roll = _random.Next(100);
            if (roll < 10)
            {
                return 0;
            }

            if (roll < 45)
            {
                var name = Pick(Names);
                if (_leftState[name] is { } lease && lease.ExpiresAt > now)
                {
                    var remaining = (int)(lease.ExpiresAt - now).TotalMilliseconds;
                    return remaining + _random.Next(-1, 2);
                }
            }

            return _random.Next(0, MaxAdvanceMs + 1);
        }

        private void CheckAcquire(
            string store,
            string name,
            string holder,
            TimeSpan duration,
            DateTimeOffset now,
            Lease? before,
            Lease? result)
        {
            var blocked = before is not null && before.IsHeldAt(now) && before.Holder != holder;
            if (result is null)
            {
                Require(blocked, $"{store}: acquire by '{holder}' returned null but no other holder holds a live lease ({Describe(before)})");
                return;
            }

            Require(!blocked, $"{store}: acquire by '{holder}' succeeded while another holder held a live lease ({Describe(before)})");
            var expectedToken = (before?.Token ?? 0) + 1;
            Require(
                result.Token == expectedToken && result.Name == name && result.Holder == holder && result.ExpiresAt == now + duration,
                $"{store}: acquire returned {Describe(result)}, expected token {expectedToken} for '{holder}' expiring at {(now + duration - _start).TotalMilliseconds:0}ms");
        }

        private void CheckRenew(string store, Lease passed, Lease? result, Lease? before, TimeSpan duration, DateTimeOffset now)
        {
            var expected = before is not null
                && before.Token == passed.Token
                && before.Holder == passed.Holder
                && before.IsHeldAt(now);
            Require(
                (result is not null) == expected,
                $"{store}: renew of {Describe(passed)} returned {Describe(result)}, expected {(expected ? "success" : "null")} (state {Describe(before)})");

            if (result is not null)
            {
                Require(
                    result.Token == passed.Token && result.Name == passed.Name && result.Holder == passed.Holder && result.ExpiresAt == now + duration,
                    $"{store}: renew returned {Describe(result)} which does not match the renewed lease {Describe(passed)}");
            }
        }

        private void CheckRelease(string store, Lease passed, bool released, Lease? before)
        {
            var expected = passed.Holder.Length > 0
                && before is not null
                && before.Token == passed.Token
                && before.Holder == passed.Holder;
            Require(released == expected, $"{store}: release of {Describe(passed)} returned {released}, expected {expected} (state {Describe(before)})");
        }

        // Safety invariants on the state after an operation: both stores agree on every name, tokens never decrease,
        // untouched leases are unchanged, and a token only moves when the touched operation is an acquire.
        private async Task CheckStateAsync(string? touched, bool tokenMustStay)
        {
            var leftAfter = await SnapshotAsync(leftStore);
            var rightAfter = await SnapshotAsync(rightStore);
            foreach (var name in Names)
            {
                RequireSame(leftAfter[name], rightAfter[name], $"Get({name}) after the operation");
            }

            CheckMonotonic(leftName, _leftState, leftAfter, touched, tokenMustStay);
            CheckMonotonic(rightName, _rightState, rightAfter, touched, tokenMustStay);
            _leftState = leftAfter;
            _rightState = rightAfter;
        }

        private void CheckMonotonic(
            string store,
            Dictionary<string, Lease?> before,
            Dictionary<string, Lease?> after,
            string? touched,
            bool tokenMustStay)
        {
            foreach (var name in Names)
            {
                var previous = before[name];
                var current = after[name];
                if (name != touched)
                {
                    Require(Same(previous, current), $"{store}: untouched lease {name} changed from {Describe(previous)} to {Describe(current)}");
                    continue;
                }

                if (previous is null)
                {
                    continue;
                }

                if (current is null)
                {
                    throw Failure($"{store}: lease {name} disappeared after being {Describe(previous)}");
                }

                Require(current.Token >= previous.Token, $"{store}: token for {name} decreased from {previous.Token} to {current.Token}");
                Require(
                    !tokenMustStay || current.Token == previous.Token,
                    $"{store}: token for {name} changed from {previous.Token} to {current.Token} in an operation that must keep it");
            }
        }

        private void Track(Lease? leftResult, Lease? rightResult)
        {
            if (leftResult is not null)
            {
                _leftLeases.Add(leftResult);
            }

            if (rightResult is not null)
            {
                _rightLeases.Add(rightResult);
            }
        }

        private void Log(string outcome)
        {
            _log.Add($"[{_operation:D3}] +{(clock.GetUtcNow() - _start).TotalMilliseconds:0}ms {_pending} => {outcome}");
        }

        private void Require(bool condition, string reason)
        {
            if (!condition)
            {
                throw Failure(reason);
            }
        }

        private void RequireSame(Lease? leftValue, Lease? rightValue, string what) =>
            Require(Same(leftValue, rightValue), $"stores disagree on {what}: left={Describe(leftValue)}, right={Describe(rightValue)}");

        private DifferentialFailureException Failure(string reason, Exception? inner = null)
        {
            var lines = new List<string>
            {
                $"Lease store differential failure: seed={seed}, operation={_operation}, stores={leftName} vs {rightName}.",
                $"Reason: {reason}",
                $"Pending operation: {_pending}",
                $"Replay: RandomOperations_InMemoryAndSqlite_Agree with seed {seed}; failing operation index {_operation}.",
                $"Last {Math.Min(LogTailLength, _log.Count)} logged operations:",
            };
            lines.AddRange(_log.Skip(Math.Max(0, _log.Count - LogTailLength)));

            return new DifferentialFailureException(string.Join(Environment.NewLine, lines), inner);
        }

        private string Describe(Lease? lease) => lease is null
            ? "null"
            : $"{lease.Name}/'{lease.Holder}'#{lease.Token}@{(lease.ExpiresAt - _start).TotalMilliseconds:0}ms";

        private static bool Same(Lease? a, Lease? b) => EqualityComparer<Lease?>.Default.Equals(a, b);

        private static List<Lease> Candidates(List<Lease> leases, string name, string holder) =>
            leases.FindAll(lease => lease.Name == name && lease.Holder == holder);

        private static async Task<Dictionary<string, Lease?>> SnapshotAsync(ILeaseStore store)
        {
            var snapshot = new Dictionary<string, Lease?>(StringComparer.Ordinal);
            foreach (var name in Names)
            {
                snapshot[name] = await store.GetAsync(name);
            }

            return snapshot;
        }

        private T Pick<T>(T[] items) => items[_random.Next(items.Length)];
    }
}
