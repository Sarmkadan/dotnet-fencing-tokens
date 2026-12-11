// Copyright (c) 2026 Vladyslav Zaiets. Licensed under the MIT License.

namespace DotnetFencingTokens;

/// <summary>
/// Wraps a resource so every use is validated against a fencing token. Validation and the operation run under
/// one gate, so a stale writer can never slip in between a newer writer's check and its write.
/// </summary>
public sealed class FencedResource<T> : IDisposable
{
    private readonly T _resource;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private int _disposed;

    /// <summary>Creates a fenced wrapper around <paramref name="resource"/>.</summary>
    public FencedResource(T resource, FencingTokenValidator? validator = null)
    {
        _resource = resource;
        Validator = validator ?? new FencingTokenValidator();
    }

    /// <summary>Validator holding the high-water mark for this resource.</summary>
    public FencingTokenValidator Validator { get; }

    /// <summary>Runs <paramref name="operation"/> if <paramref name="token"/> is fresh; throws <see cref="StaleFencingTokenException"/> otherwise.</summary>
    public async Task<TResult> UseAsync<TResult>(long token, Func<T, CancellationToken, Task<TResult>> operation, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(operation);
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        try
        {
            await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (ObjectDisposedException)
        {
            throw new ObjectDisposedException(nameof(FencedResource<T>));
        }

        try
        {
            // Dispose may have run while this caller was queued on the gate; refuse rather than run against a disposed wrapper.
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            Validator.EnsureFresh(token);
            return await operation(_resource, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            ReleaseGate();
        }
    }

    private void ReleaseGate()
    {
        try
        {
            _gate.Release();
        }
        catch (ObjectDisposedException) when (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        // The last holder to finish disposes the semaphore once Dispose has been requested.
        if (Volatile.Read(ref _disposed) != 0 && _gate.CurrentCount == 1)
        {
            _gate.Dispose();
        }
    }

    /// <summary>Runs <paramref name="operation"/> if <paramref name="token"/> is fresh.</summary>
    public Task UseAsync(long token, Func<T, CancellationToken, Task> operation, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(operation);
        return UseAsync<bool>(token, async (r, ct) =>
        {
            await operation(r, ct).ConfigureAwait(false);
            return true;
        }, cancellationToken);
    }

    /// <summary>
    /// Marks the wrapper disposed; safe to call more than once. An operation already running completes normally, and callers
    /// still queued on the gate get <see cref="ObjectDisposedException"/>. The gate is released once the last holder finishes.
    /// The wrapped resource is not disposed, even if it implements <see cref="IDisposable"/> or <see cref="IAsyncDisposable"/>.
    /// </summary>
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        if (_gate.CurrentCount == 1)
        {
            _gate.Dispose();
        }
    }
}
