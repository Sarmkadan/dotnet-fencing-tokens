// Copyright (c) 2026 Vladyslav Zaiets. Licensed under the MIT License.

namespace DotnetFencingTokens;

/// <summary>
/// Thrown by a SQL lease store when a row in the lease table holds a value the store cannot accept, e.g. a zero or
/// negative fencing token written by hand. The message names the lease, the column and the raw value; it never
/// contains connection strings.
/// </summary>
public sealed class LeaseStoreCorruptionException : InvalidOperationException
{
    internal LeaseStoreCorruptionException(string leaseName, string column, long rawValue)
        : base($"Lease '{leaseName}' is corrupt: column '{column}' holds {rawValue}, which the lease store does not accept.")
    {
    }
}
