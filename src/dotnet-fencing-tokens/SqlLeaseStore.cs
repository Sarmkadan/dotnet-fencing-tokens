// Copyright (c) 2026 Vladyslav Zaiets. Licensed under the MIT License.

using System.Data.Common;
using System.Text.RegularExpressions;

namespace DotnetFencingTokens;

/// <summary>
/// ADO.NET lease store. All state changes are single-statement compare-and-swap upserts/updates, so
/// correctness relies only on row-level atomicity of the database, not on application locks.
/// Rows are never deleted: the token column is the monotonic high-water mark for the lease.
/// </summary>
public abstract partial class SqlLeaseStore : ILeaseStore
{
    private static readonly long MaxExpiryMs = DateTimeOffset.MaxValue.ToUnixTimeMilliseconds();

    private readonly TimeProvider _time;

    /// <summary>Initializes the store for the given table.</summary>
    protected SqlLeaseStore(string tableName, TimeProvider? timeProvider)
    {
        ArgumentException.ThrowIfNullOrEmpty(tableName);
        if (!IdentifierPattern().IsMatch(tableName))
        {
            throw new ArgumentException($"Invalid table name '{Echo(tableName)}'. Use letters, digits, '_' and an optional schema prefix.", nameof(tableName));
        }

        foreach (var part in tableName.Split('.'))
        {
            if (part.Length > 63)
            {
                throw new ArgumentException($"Invalid table name '{Echo(tableName)}': each part of the table name must be at most 63 characters.", nameof(tableName));
            }
        }

        TableName = tableName;
        _time = timeProvider ?? TimeProvider.System;

        // Caps the echoed input at 64 characters and masks control characters so hostile values stay out of logs.
        static string Echo(string value)
        {
            var shown = value.Length > 64 ? value[..64] + "..." : value;
            var chars = shown.ToCharArray();
            for (var i = 0; i < chars.Length; i++)
            {
                if (char.IsControl(chars[i]))
                {
                    chars[i] = '?';
                }
            }

            return new string(chars);
        }
    }

    /// <summary>Name of the lease table.</summary>
    public string TableName { get; }

    /// <summary>Opens a new connection to the database.</summary>
    protected abstract ValueTask<DbConnection> OpenConnectionAsync(CancellationToken cancellationToken);

    internal string CreateTableSql =>
        $"CREATE TABLE IF NOT EXISTS {TableName} (name VARCHAR(200) NOT NULL PRIMARY KEY, holder VARCHAR(200) NOT NULL, token BIGINT NOT NULL, expires_at_ms BIGINT NOT NULL)";

    internal string AcquireSql =>
        $"INSERT INTO {TableName} (name, holder, token, expires_at_ms) VALUES (@name, @holder, 1, @expires) " +
        $"ON CONFLICT (name) DO UPDATE SET holder = excluded.holder, token = {TableName}.token + 1, expires_at_ms = excluded.expires_at_ms " +
        $"WHERE {TableName}.expires_at_ms <= @now OR {TableName}.holder = '' OR {TableName}.holder = @holder " +
        "RETURNING holder, token, expires_at_ms";

    internal string RenewSql =>
        $"UPDATE {TableName} SET expires_at_ms = @expires WHERE name = @name AND holder = @holder AND token = @token AND expires_at_ms > @now " +
        "RETURNING holder, token, expires_at_ms";

    internal string ReleaseSql =>
        $"UPDATE {TableName} SET holder = '', expires_at_ms = @now WHERE name = @name AND holder = @holder AND token = @token";

    internal string GetSql => $"SELECT holder, token, expires_at_ms FROM {TableName} WHERE name = @name";

    /// <summary>Creates the lease table if it does not exist.</summary>
    public virtual async Task EnsureSchemaAsync(CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = CreateTableSql;
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<Lease?> TryAcquireAsync(string name, string holder, TimeSpan duration, CancellationToken cancellationToken = default)
    {
        LeaseArguments.Validate(name, holder, duration);
        var now = _time.GetUtcNow();
        return await QuerySingleAsync(name, AcquireSql, cancellationToken,
            ("@name", name), ("@holder", holder), ("@expires", ToMsCeiling(now + duration)), ("@now", ToMs(now))).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<Lease?> TryRenewAsync(Lease lease, TimeSpan duration, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(lease);
        LeaseArguments.Validate(lease.Name, lease.Holder, duration);
        var now = _time.GetUtcNow();
        return await QuerySingleAsync(lease.Name, RenewSql, cancellationToken,
            ("@name", lease.Name), ("@holder", lease.Holder), ("@token", lease.Token),
            ("@expires", ToMsCeiling(now + duration)), ("@now", ToMs(now))).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<bool> ReleaseAsync(Lease lease, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(lease);
        ArgumentException.ThrowIfNullOrEmpty(lease.Name);
        cancellationToken.ThrowIfCancellationRequested();
        if (string.IsNullOrEmpty(lease.Holder))
        {
            return false;
        }

        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = ReleaseSql;
        AddParameters(command, ("@name", lease.Name), ("@holder", lease.Holder), ("@token", lease.Token), ("@now", ToMs(_time.GetUtcNow())));
        return await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false) > 0;
    }

    /// <inheritdoc />
    public Task<Lease?> GetAsync(string name, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(name);
        return QuerySingleAsync(name, GetSql, cancellationToken, ("@name", name));
    }

    private async Task<Lease?> QuerySingleAsync(string name, string sql, CancellationToken cancellationToken, params (string Name, object Value)[] parameters)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        AddParameters(command, parameters);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            return null;
        }

        var holder = reader.GetString(0);
        var token = reader.GetInt64(1);
        if (token <= 0)
        {
            throw new LeaseStoreCorruptionException(name, "token", token);
        }

        return new Lease(name, holder, token, ExpiryFromMs(reader.GetInt64(2)));
    }

    /// <summary>
    /// Maps a stored expiry to an instant. Values at or below zero read as <see cref="DateTimeOffset.UnixEpoch"/> (long expired);
    /// values beyond the largest representable instant read as <see cref="DateTimeOffset.MaxValue"/> (never expires).
    /// </summary>
    private static DateTimeOffset ExpiryFromMs(long expiresAtMs)
    {
        if (expiresAtMs <= 0)
        {
            return DateTimeOffset.UnixEpoch;
        }

        if (expiresAtMs > MaxExpiryMs)
        {
            return DateTimeOffset.MaxValue;
        }

        return DateTimeOffset.FromUnixTimeMilliseconds(expiresAtMs);
    }

    private static void AddParameters(DbCommand command, params (string Name, object Value)[] parameters)
    {
        foreach (var (parameterName, value) in parameters)
        {
            var parameter = command.CreateParameter();
            parameter.ParameterName = parameterName;
            parameter.Value = value;
            command.Parameters.Add(parameter);
        }
    }

    private static long ToMs(DateTimeOffset value) => value.ToUnixTimeMilliseconds();

    /// <summary>Converts to milliseconds rounded up, so a stored expiry is never earlier than the instant it was computed from.</summary>
    private static long ToMsCeiling(DateTimeOffset value) =>
        value.ToUnixTimeMilliseconds() + (value.Ticks % TimeSpan.TicksPerMillisecond != 0 ? 1 : 0);

    [GeneratedRegex("^([A-Za-z_][A-Za-z0-9_]*\\.)?[A-Za-z_][A-Za-z0-9_]*\\z", RegexOptions.CultureInvariant)]
    private static partial Regex IdentifierPattern();
}
