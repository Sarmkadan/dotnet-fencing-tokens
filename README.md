# dotnet-fencing-tokens

Monotonic fencing tokens and lease-based leader election over plain SQL, for engineers who need one active worker per shard without ZooKeeper, etcd or Kubernetes.

## What

- `ILeaseStore` with compare-and-swap implementations for **SQLite**, **PostgreSQL** (ADO.NET, single-statement `INSERT ... ON CONFLICT ... RETURNING` / `UPDATE ... RETURNING`) and an **in-memory** store driven by `TimeProvider`.
- `LeaderElector` - acquire, renew with jitter, step down before expiry (clock-skew margin), graceful release on shutdown.
- `IAsyncEnumerable<LeadershipChange>` stream of `Acquired` / `Lost` / `Released` transitions.
- `FencingTokenValidator` and `FencedResource<T>` - reject writes from stale leaders.
- `AddLeaderElectedService<T>()` - hosted-service adapter for `Microsoft.Extensions.Hosting`.

## Why

A lease alone does not make a worker safe. A leader can stall in a GC pause, a slow disk flush or a VM migration, wake up after its lease expired and keep writing while a new leader is already active. Most lock libraries stop at "you hold the lock".

Here every acquisition increments a monotonic **fencing token** stored next to the lease. The leader passes the token with each downstream write and the downstream side calls `validator.EnsureFresh(token)`; a write carrying an older token than one already seen is rejected. Rows are never deleted, so tokens never go back, even after release.

## Install

```bash
dotnet add package DotnetFencingTokens
```

Targets .NET 10.

## Quick start

```csharp
using DotnetFencingTokens;

var store = new SqliteLeaseStore("Data Source=leases.db");
await store.EnsureSchemaAsync();

var elector = new LeaderElector(store, new LeaderElectionOptions
{
    LeaseDuration = TimeSpan.FromSeconds(15),
    RenewInterval = TimeSpan.FromSeconds(5),
    ClockSkewMargin = TimeSpan.FromSeconds(2),
});

var orders = new FencedResource<OrderWriter>(new OrderWriter());

await elector.RunWhenLeaderAsync("shard-7", async ctx =>
{
    while (!ctx.CancellationToken.IsCancellationRequested)
    {
        await orders.UseAsync(ctx.FencingToken, (w, ct) => w.FlushBatchAsync(ct), ctx.CancellationToken);
    }
}, appStopping);
```

PostgreSQL:

```csharp
await using var dataSource = NpgsqlDataSource.Create(connectionString);
var store = new PostgresLeaseStore(dataSource, "public.fencing_leases");
await store.EnsureSchemaAsync();
```

Watching transitions:

```csharp
await foreach (var change in elector.WatchAsync(ct))
{
    Console.WriteLine($"{change.LeaseName}: {change.Kind} token={change.Token}");
}
```

Hosted service:

```csharp
builder.Services.AddSingleton<ILeaseStore>(new SqliteLeaseStore("Data Source=leases.db"));
builder.Services.AddLeaderElectedService<ReportGenerator>("reports");

public sealed class ReportGenerator : ILeaderElectedService
{
    public async Task RunAsLeaderAsync(LeadershipContext context) { /* ... */ }
}
```

## Semantics

- `TryAcquireAsync` succeeds when the lease is free, expired, released or already held by the same holder; it always increments the token.
- `TryRenewAsync` matches on holder **and** token, so a paused leader can never extend a lease that was taken over.
- The elector cancels work at `ExpiresAt - ClockSkewMargin` if renewals keep failing, i.e. before any other node can acquire.
- Store timestamps come from the client `TimeProvider`; keep node clocks NTP-synced and size `ClockSkewMargin` above the expected skew.
- `HolderId` must be unique per process. Because the store treats the same holder as already holding the lease, two processes that share a `HolderId` can take the lease from each other. The default generated id (machine name, process id, GUID) is unique; only set `HolderId` explicitly when each node has its own value.
- One `LeaderElector` runs a given lease name at most once: a second `RunWhenLeaderAsync` call with a name that is still running throws `InvalidOperationException`. Different names may run concurrently on one elector.
- A row edited by hand or damaged can make reads throw `LeaseStoreCorruptionException` (an `InvalidOperationException`) when its token is zero or negative; the message names the lease, the column and the raw value. Expiry values at or below zero read as `DateTimeOffset.UnixEpoch` (already expired) and values beyond `DateTimeOffset.MaxValue` read as `DateTimeOffset.MaxValue` (never expires). The elector treats the exception like any store failure.

## Running the tests

```bash
dotnet test tests/dotnet-fencing-tokens.Tests/DotnetFencingTokens.Tests.csproj
```

The in-memory and SQLite store tests always run. The PostgreSQL tests (`PostgresLeaseStoreTests`) are compiled only when the `FENCING_PG_CONNECTION` environment variable is set at build time; without it they are not compiled at all. To run them against a throwaway local server:

```bash
docker run --rm -d --name ft-pg-test -p 127.0.0.1:54329:5432 -e POSTGRES_PASSWORD=test postgres:17
export FENCING_PG_CONNECTION='Host=127.0.0.1;Port=54329;Username=postgres;Password=test;Database=postgres'
dotnet test tests/dotnet-fencing-tokens.Tests/DotnetFencingTokens.Tests.csproj --filter "FullyQualifiedName~PostgresLeaseStoreTests"
docker stop ft-pg-test
```

## Roadmap

- Persisted token high-water mark for `FencingTokenValidator` (SQL column check in downstream `UPDATE`).
- Database-side clock (`now()`) option to remove dependence on client clocks.
- SQL Server and MySQL stores.
- Metrics and `ILogger` integration.
- Multi-shard helper: acquire up to N of M shards with fair rebalancing.

Out of scope: consensus (Raft), multi-region, generic mutex APIs.

## License

MIT
