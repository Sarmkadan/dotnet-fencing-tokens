// Copyright (c) 2026 Vladyslav Zaiets. Licensed under the MIT License.

using System.Data.Common;
using Npgsql;

namespace DotnetFencingTokens;

/// <summary>PostgreSQL lease store backed by an <see cref="NpgsqlDataSource"/> (connection pooling included).</summary>
public sealed class PostgresLeaseStore : SqlLeaseStore
{
    private readonly NpgsqlDataSource _dataSource;

    /// <summary>Creates a store using an existing data source. The caller owns the data source.</summary>
    public PostgresLeaseStore(NpgsqlDataSource dataSource, string tableName = "fencing_leases", TimeProvider? timeProvider = null)
        : base(tableName, timeProvider)
    {
        ArgumentNullException.ThrowIfNull(dataSource);
        _dataSource = dataSource;
    }

    private const int MaxSchemaAttempts = 3;

    /// <inheritdoc />
    protected override async ValueTask<DbConnection> OpenConnectionAsync(CancellationToken cancellationToken) =>
        await _dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);

    /// <summary>
    /// Creates the lease table, retrying when a concurrent session creates it at the same moment.
    /// PostgreSQL's <c>CREATE TABLE IF NOT EXISTS</c> is not atomic across sessions: the loser can fail with
    /// SQLSTATE 23505 or 42P07, which is retried up to three times with a 50 ms * attempt delay. Other errors,
    /// and the conflict after the last attempt, are rethrown.
    /// </summary>
    /// <exception cref="OperationCanceledException">The <paramref name="cancellationToken"/> was canceled.</exception>
    public override async Task EnsureSchemaAsync(CancellationToken cancellationToken = default)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                await base.EnsureSchemaAsync(cancellationToken).ConfigureAwait(false);
                return;
            }
            catch (Exception ex) when (attempt < MaxSchemaAttempts && IsConcurrentCreateConflict(ex))
            {
                await Task.Delay(TimeSpan.FromMilliseconds(50 * attempt), cancellationToken).ConfigureAwait(false);
            }
        }
    }

    /// <summary>Returns <see langword="true"/> when <paramref name="ex"/> is a PostgreSQL duplicate-object conflict from concurrent CREATE TABLE.</summary>
    internal static bool IsConcurrentCreateConflict(Exception ex) =>
        ex is PostgresException pg && (pg.SqlState == "23505" || pg.SqlState == "42P07");
}
