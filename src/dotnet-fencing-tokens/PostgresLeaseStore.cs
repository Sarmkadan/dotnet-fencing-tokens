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

    /// <inheritdoc />
    protected override async ValueTask<DbConnection> OpenConnectionAsync(CancellationToken cancellationToken) =>
        await _dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
}
