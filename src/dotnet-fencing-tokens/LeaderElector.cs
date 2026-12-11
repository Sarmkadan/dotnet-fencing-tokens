// Copyright (c) 2026 Vladyslav Zaiets. Licensed under the MIT License.

using System.Runtime.CompilerServices;
using System.Threading.Channels;
using Microsoft.Data.Sqlite;
using Npgsql;

namespace DotnetFencingTokens;

/// <summary>
/// Lease-based leader election. Acquires a named lease, runs work while it is held, renews it with jitter and
/// cancels the work before the lease could be taken over by another holder (expiry minus clock-skew margin).
/// </summary>
public sealed class LeaderElector
{
    /// <summary>SQLITE_ERROR: generic SQL error such as a missing table or column, or invalid SQL.</summary>
    private const int SqliteGenericError = 1;

    /// <summary>Buffered changes per watch subscription; when full, the oldest buffered change is dropped.</summary>
    private const int WatchBufferCapacity = 256;

    private readonly ILeaseStore _store;
    private readonly LeaderElectionOptions _options;
    private readonly TimeProvider _time;
    private readonly Random _random;
    private readonly Lock _randomGate = new();
    private readonly Lock _subscribersGate = new();
    private readonly List<Channel<LeadershipChange>> _subscribers = [];
    private readonly Lock _activeLeasesGate = new();
    private readonly HashSet<string> _activeLeases = [];

    /// <summary>Creates an elector.</summary>
    /// <param name="store">Lease store shared by all candidates.</param>
    /// <param name="options">Timing options; validated on construction.</param>
    /// <param name="timeProvider">Clock used for delays and local deadlines.</param>
    /// <param name="random">Jitter source; pass a seeded instance for reproducible tests.</param>
    public LeaderElector(ILeaseStore store, LeaderElectionOptions? options = null, TimeProvider? timeProvider = null, Random? random = null)
    {
        ArgumentNullException.ThrowIfNull(store);
        _store = store;
        options ??= new LeaderElectionOptions();
        options.Validate();
        var holderId = options.HolderId;
        if (!string.IsNullOrEmpty(holderId))
        {
            if (string.IsNullOrWhiteSpace(holderId))
            {
                throw new ArgumentException("HolderId must not be whitespace-only.", nameof(options));
            }

            if (holderId.Length > LeaseArguments.MaxIdentifierLength)
            {
                throw new ArgumentException($"HolderId must be at most {LeaseArguments.MaxIdentifierLength} characters (actual length {holderId.Length}).", nameof(options));
            }

            if (holderId.Any(char.IsControl))
            {
                throw new ArgumentException("HolderId must not contain control characters.", nameof(options));
            }
        }

        _options = options.Clone();
        _time = timeProvider ?? TimeProvider.System;
        _random = random ?? Random.Shared;
        HolderId = string.IsNullOrEmpty(_options.HolderId)
            ? $"{Environment.MachineName}:{Environment.ProcessId}:{Guid.NewGuid():N}"
            : _options.HolderId;
    }

    /// <summary>Identity written into the lease when this elector holds it.</summary>
    public string HolderId { get; }

    /// <summary>
    /// Streams leadership changes of this elector from the moment of the call. The stream ends when
    /// <paramref name="cancellationToken"/> is cancelled. The subscription is released on cancellation even if the
    /// stream is never enumerated. Each subscription buffers at most 256 changes; a consumer that falls behind loses
    /// the oldest buffered changes rather than growing memory.
    /// </summary>
    public IAsyncEnumerable<LeadershipChange> WatchAsync(CancellationToken cancellationToken = default)
    {
        var channel = Channel.CreateBounded<LeadershipChange>(new BoundedChannelOptions(WatchBufferCapacity)
        {
            SingleReader = true,
            FullMode = BoundedChannelFullMode.DropOldest,
        });
        lock (_subscribersGate)
        {
            _subscribers.Add(channel);
        }

        // Registered outside the lock: an already-cancelled token runs the callback synchronously.
        var registration = cancellationToken.Register(() => Unsubscribe(channel));
        return ReadAsync(channel, registration, cancellationToken);
    }

    /// <summary>Runs <paramref name="work"/> while this process is leader; see the context-based overload.</summary>
    public Task RunWhenLeaderAsync(string leaseName, Func<CancellationToken, Task> work, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(work);
        return RunWhenLeaderAsync(leaseName, ctx => work(ctx.CancellationToken), cancellationToken);
    }

    /// <summary>
    /// Competes for <paramref name="leaseName"/> and runs <paramref name="work"/> each time leadership is gained.
    /// If leadership is lost the work is cancelled and the elector goes back to competing. Completes when the
    /// work finishes on its own, or after a graceful step-down (work cancelled, lease released) when
    /// <paramref name="cancellationToken"/> is cancelled. Exceptions from the work are rethrown after release.
    /// </summary>
    public async Task RunWhenLeaderAsync(string leaseName, Func<LeadershipContext, Task> work, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(leaseName);
        ArgumentNullException.ThrowIfNull(work);

        // The store treats the same holder as already holding the lease, so a second loop on this elector for the
        // same name would silently fight the first one. Reject it instead.
        lock (_activeLeasesGate)
        {
            if (!_activeLeases.Add(leaseName))
            {
                throw new InvalidOperationException($"Lease '{leaseName}' is already being run by this elector.");
            }
        }

        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                Lease? lease = null;
                try
                {
                    lease = await _store.TryAcquireAsync(leaseName, HolderId, _options.LeaseDuration, cancellationToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    return;
                }
                catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
                {
                    // Store unavailable: treat as "not leader" and retry later.
                }

                if (lease is null)
                {
                    if (!await DelayAsync(Jitter(_options.RetryInterval), cancellationToken).ConfigureAwait(false))
                    {
                        return;
                    }

                    continue;
                }

                Publish(lease, LeadershipChangeKind.Acquired);
                var lost = await LeadAsync(lease, work, cancellationToken).ConfigureAwait(false);
                if (!lost)
                {
                    return;
                }
            }
        }
        finally
        {
            lock (_activeLeasesGate)
            {
                _activeLeases.Remove(leaseName);
            }
        }
    }

    private async Task<bool> LeadAsync(Lease lease, Func<LeadershipContext, Task> work, CancellationToken cancellationToken)
    {
        using var leaderCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var context = new LeadershipContext(lease, leaderCts.Token);
        var workTask = Task.Run(() => work(context), CancellationToken.None);
        var current = lease;
        var lost = false;
        var retryAfterFailure = false;
        Exception? renewFailure = null;

        while (!workTask.IsCompleted && !cancellationToken.IsCancellationRequested)
        {
            var deadline = current.ExpiresAt - _options.ClockSkewMargin;
            var baseWait = retryAfterFailure ? _options.RetryInterval / 4 : _options.RenewInterval;
            var wait = Min(Jitter(baseWait), deadline - _time.GetUtcNow());
            if (wait > TimeSpan.Zero)
            {
                using var delayCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                var delay = Task.Delay(wait, _time, delayCts.Token);
                await Task.WhenAny(workTask, delay).ConfigureAwait(false);
                delayCts.Cancel();
                if (workTask.IsCompleted || cancellationToken.IsCancellationRequested)
                {
                    break;
                }
            }

            if (_time.GetUtcNow() >= deadline)
            {
                lost = true;
                break;
            }

            // The local deadline also bounds an in-flight renewal, so a hung store cannot keep this node leading past it.
            using var renewCts = new CancellationTokenSource(deadline - _time.GetUtcNow(), _time);
            using var renewLinked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, renewCts.Token);
            try
            {
                var renewed = await _store.TryRenewAsync(current, _options.LeaseDuration, renewLinked.Token).ConfigureAwait(false);
                if (renewed is null)
                {
                    lost = true;
                    break;
                }

                current = renewed;
                context.Update(renewed);
                retryAfterFailure = false;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                break;
            }
            catch (OperationCanceledException) when (renewCts.IsCancellationRequested)
            {
                lost = true;
                break;
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                if (IsPermanentRenewFailure(ex))
                {
                    renewFailure = ex;
                    break;
                }

                // Transient store failure: retry after a short backoff, still bounded by the local deadline.
                retryAfterFailure = true;
            }
        }

        await leaderCts.CancelAsync().ConfigureAwait(false);
        if (lost)
        {
            // Published before waiting for the work so watchers learn of the step-down even if the work ignores its token.
            Publish(current, LeadershipChangeKind.Lost);
        }

        Exception? failure = null;
        try
        {
            await workTask.ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (leaderCts.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            failure = ex;
        }

        failure ??= renewFailure;
        if (lost)
        {
            await TryReleaseAsync(current).ConfigureAwait(false);
        }
        else
        {
            await TryReleaseAsync(current).ConfigureAwait(false);
            Publish(current, LeadershipChangeKind.Released);
        }

        if (failure is not null)
        {
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(failure);
        }

        return lost && !cancellationToken.IsCancellationRequested;
    }

    private async Task TryReleaseAsync(Lease lease)
    {
        try
        {
            var timeout = _options.ReleaseTimeout;
            if (timeout <= TimeSpan.Zero || timeout == Timeout.InfiniteTimeSpan)
            {
                await _store.ReleaseAsync(lease, CancellationToken.None).ConfigureAwait(false);
                return;
            }

            using var cts = new CancellationTokenSource(timeout, _time);
            var release = _store.ReleaseAsync(lease, cts.Token);
            var deadline = Task.Delay(timeout, _time);
            if (await Task.WhenAny(release, deadline).ConfigureAwait(false) == release)
            {
                await release.ConfigureAwait(false);
                return;
            }

            // The store ignored its token; abandon the release and observe its eventual failure.
            cts.Cancel();
            _ = release.ContinueWith(static t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously);
        }
        catch (Exception)
        {
            // The lease simply expires on its own if release fails, times out or is cancelled.
        }
    }

    private async Task<bool> DelayAsync(TimeSpan delay, CancellationToken cancellationToken)
    {
        try
        {
            await Task.Delay(delay, _time, cancellationToken).ConfigureAwait(false);
            return true;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return false;
        }
    }

    internal TimeSpan Jitter(TimeSpan baseInterval)
    {
        if (_options.JitterFraction == 0)
        {
            return baseInterval;
        }

        // Random.Shared is thread-safe and must not be locked: its monitor is public and other code may hold it.
        double sample;
        if (ReferenceEquals(_random, Random.Shared))
        {
            sample = _random.NextDouble();
        }
        else
        {
            lock (_randomGate)
            {
                sample = _random.NextDouble();
            }
        }

        var factor = 1 + (((sample * 2) - 1) * _options.JitterFraction);
        return baseInterval * factor;
    }

    private static TimeSpan Min(TimeSpan a, TimeSpan b) => a < b ? a : b;

    private bool IsPermanentRenewFailure(Exception ex) =>
        _options.IsPermanentRenewFailure is { } classify ? classify(ex) : IsPermanentSqlFailure(ex);

    private static bool IsPermanentSqlFailure(Exception ex) => ex switch
    {
        SqliteException sqlite => sqlite.SqliteErrorCode == SqliteGenericError,
        PostgresException postgres => postgres.SqlState.StartsWith("42", StringComparison.Ordinal),
        _ => false,
    };

    private void Publish(Lease lease, LeadershipChangeKind kind)
    {
        var change = new LeadershipChange(lease.Name, HolderId, lease.Token, kind, _time.GetUtcNow());
        lock (_subscribersGate)
        {
            foreach (var subscriber in _subscribers)
            {
                subscriber.Writer.TryWrite(change);
            }
        }
    }

    /// <summary>Number of live watch subscriptions. A subscription ends when its token is cancelled or its stream finishes.</summary>
    internal int SubscriberCount
    {
        get
        {
            lock (_subscribersGate)
            {
                return _subscribers.Count;
            }
        }
    }

    private void Unsubscribe(Channel<LeadershipChange> channel)
    {
        lock (_subscribersGate)
        {
            _subscribers.Remove(channel);
        }

        channel.Writer.TryComplete();
    }

    private async IAsyncEnumerable<LeadershipChange> ReadAsync(
        Channel<LeadershipChange> channel,
        CancellationTokenRegistration registration,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        try
        {
            while (true)
            {
                bool more;
                try
                {
                    more = await channel.Reader.WaitToReadAsync(cancellationToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    yield break;
                }

                if (!more)
                {
                    yield break;
                }

                while (channel.Reader.TryRead(out var change))
                {
                    yield return change;
                }
            }
        }
        finally
        {
            registration.Dispose();
            Unsubscribe(channel);
        }
    }
}
