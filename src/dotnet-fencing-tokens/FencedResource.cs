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
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            Validator.EnsureFresh(token);
            return await operation(_resource, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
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

    /// <inheritdoc />
    public void Dispose() => _gate.Dispose();
}
