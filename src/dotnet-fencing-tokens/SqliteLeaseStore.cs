// Copyright (c) 2026 Vladyslav Zaiets. Licensed under the MIT License.

using System.Data.Common;
using Microsoft.Data.Sqlite;

namespace DotnetFencingTokens;

/// <summary>SQLite lease store (requires SQLite 3.35+ for UPSERT ... RETURNING).</summary>
public sealed class SqliteLeaseStore : SqlLeaseStore
{
    private readonly string _connectionString;

    /// <summary>Creates a store for the given connection string and table.</summary>
    public SqliteLeaseStore(string connectionString, string tableName = "fencing_leases", TimeProvider? timeProvider = null)
        : base(tableName, timeProvider)
    {
        ArgumentException.ThrowIfNullOrEmpty(connectionString);
        _connectionString = connectionString;
    }

    /// <inheritdoc />
    protected override async ValueTask<DbConnection> OpenConnectionAsync(CancellationToken cancellationToken)
    {
        var connection = new SqliteConnection(_connectionString);
        try
        {
            await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
            await using (var pragma = connection.CreateCommand())
            {
                pragma.CommandText = "PRAGMA busy_timeout = 5000;";
                await pragma.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }

            return connection;
        }
        catch
        {
            await connection.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }
}
