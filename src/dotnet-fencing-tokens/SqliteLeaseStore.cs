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
        ValidateConnectionString(connectionString);
        _connectionString = connectionString;
    }

    private static void ValidateConnectionString(string connectionString)
    {
        SqliteConnectionStringBuilder builder;
        try
        {
            builder = new SqliteConnectionStringBuilder(connectionString);
        }
        catch (ArgumentException ex)
        {
            throw new ArgumentException("Connection string is malformed.", nameof(connectionString), ex);
        }

        if (builder.Mode == SqliteOpenMode.ReadOnly)
        {
            throw new ArgumentException(
                "Read-only connections cannot acquire or release leases. Use a read-write Mode (ReadWrite or ReadWriteCreate).",
                nameof(connectionString));
        }

        if (IsPrivateInMemory(builder))
        {
            throw new ArgumentException(
                "A private in-memory database is separate for every connection, so the schema created by EnsureSchemaAsync "
                + "is not visible to later operations ('no such table'). Use a named shared-cache database with "
                + "Mode=Memory;Cache=Shared, e.g. 'Data Source=file:leases?mode=memory&cache=shared', or a file path.",
                nameof(connectionString));
        }
    }

    private static bool IsPrivateInMemory(SqliteConnectionStringBuilder builder)
    {
        var dataSource = builder.DataSource;
        var path = dataSource;
        var query = string.Empty;
        var isUri = dataSource.StartsWith("file:", StringComparison.OrdinalIgnoreCase);
        if (isUri)
        {
            var rest = dataSource["file:".Length..];
            var queryStart = rest.IndexOf('?', StringComparison.Ordinal);
            path = queryStart < 0 ? rest : rest[..queryStart];
            query = queryStart < 0 ? string.Empty : rest[(queryStart + 1)..];
        }

        if (builder.Cache == SqliteCacheMode.Shared || HasQueryParameter(query, "cache", "shared"))
        {
            return false;
        }

        return path.Length == 0
            || path == ":memory:"
            || builder.Mode == SqliteOpenMode.Memory
            || HasQueryParameter(query, "mode", "memory");
    }

    private static bool HasQueryParameter(string query, string key, string value)
    {
        foreach (var pair in query.Split('&'))
        {
            var separator = pair.IndexOf('=', StringComparison.Ordinal);
            if (separator > 0
                && pair[..separator].Equals(key, StringComparison.OrdinalIgnoreCase)
                && pair[(separator + 1)..].Equals(value, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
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
