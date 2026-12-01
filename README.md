# PangoLease

[![Build](https://github.com/mape1402/pangolease/actions/workflows/build-and-release.yml/badge.svg)](https://github.com/mape1402/pangolease/actions/workflows/build-and-release.yml)
[![NuGet](https://img.shields.io/nuget/v/PangoLease.svg)](https://www.nuget.org/packages/PangoLease)
[![Downloads](https://img.shields.io/nuget/dt/PangoLease.svg)](https://www.nuget.org/packages/PangoLease)
[![Coverage](https://img.shields.io/badge/coverage-100%25-brightgreen.svg)](https://github.com/mape1402/pangolease/actions/workflows/build-and-release.yml)
![License](https://img.shields.io/github/license/mape1402/pangolease.svg)

![PangoLease distributed coordination](assets/readme-hero.png)

PangoLease is a .NET library for local and distributed coordination. It offers a transport-neutral API for acquiring temporary, renewable ownership of a resource so that one participant can safely enter a critical section at a time.

PangoLease is not a load balancer, proxy, task runner, or messaging system. Its job is concurrency: who may enter, for how long, and how the application learns that ownership has been lost.

> **Distributed coordination, guarded by design.**

## Packages

```bash
dotnet add package PangoLease
dotnet add package PangoLease.MongoDB
dotnet add package PangoLease.Postgres
dotnet add package PangoLease.Redis
dotnet add package PangoLease.SqlServer
dotnet add package PangoLease.CrowCast
```

- `PangoLease`: public coordination contracts plus the in-process `LocalPangoLeaseProvider`.

Provider packages are separate and composable:

- `PangoLease.Redis`: distributed leases backed by Redis scripts, TTLs, owner IDs, and fencing tokens.
- `PangoLease.MongoDB`: document-backed distributed leases with server-time expiry and monotonic fencing tokens.
- `PangoLease.Postgres`: PostgreSQL-backed distributed leases and durable FIFO reservations using native Npgsql commands.
- `PangoLease.SqlServer`: table-backed SQL Server leases with serializable acquisition, TTLs, and fencing tokens.
- `PangoLease.CrowCast`: optional, fail-open lifecycle broadcasts over CrowCast. It never grants, revokes, or orders leases.
- `PangoLease.MySql`: planned database-backed coordination.
- `PangoLease.Consensus`: future adapters for consensus systems such as etcd, Consul, or ZooKeeper.

## Concepts

- **Resource**: the stable key that identifies what is being protected, such as `invoice:4815` or `billing:close-month`.
- **Lease**: temporary, renewable ownership of a resource. A lease must be released when the protected work ends.
- **Provider**: the local or distributed mechanism that attempts to acquire the lease.
- **Expiry and renewal**: a lease has bounded validity; a client renews it while it continues to own the resource.
- **Fencing token**: a monotonically increasing token that lets the protected resource reject stale owners.
- **Lost ownership**: a provider signals when a held lease can no longer be trusted, allowing the application to stop protected work promptly.

## Acquisition Modes

PangoLease intentionally separates an immediate lease attempt, bounded waiting, and a durable turn in a queue:

| Mode | API | Result |
| --- | --- | --- |
| Immediate or bounded attempt | `TryAcquireAsync` | A lease, or `null` after `AcquisitionTimeout`. The default timeout is immediate. |
| Required acquisition | `AcquireAsync` | A non-null lease, or `PangoLeaseAcquisitionTimeoutException`. |
| Fair durable turn | `ReserveAsync` then `AcquireAsync` | A reservation ticket first; a lease only when that ticket reaches the queue head. |

`AcquisitionTimeout` is honored by Local, Redis, SQL Server, PostgreSQL, and MongoDB. `RetryInterval` controls asynchronous polling while contention exists. There is no blocked thread and no busy loop.

Use `TryAcquireAsync` when skipping work is legitimate:

```csharp
await using var lease = await provider.TryAcquireAsync("cache:warmup", cancellationToken: cancellationToken);
if (lease is null)
{
    return;
}

await WarmCacheAsync(lease.FencingToken, cancellationToken);
```

Use `AcquireAsync` when failure to get ownership before the timeout must be explicit:

```csharp
await using var lease = await provider.AcquireAsync(
    "billing:close-month",
    new PangoLeaseOptions { AcquisitionTimeout = TimeSpan.FromSeconds(20) },
    cancellationToken);

await CloseMonthAsync(lease.FencingToken, cancellationToken);
```

### Fair reservations

Use a reservation when the participant that loses contention must wait for its turn instead of receiving a best-effort `null`:

```csharp
var queuedProvider = (IPangoLeaseReservationProvider)provider;

await using var reservation = await queuedProvider.ReserveAsync(
    "order:123",
    new PangoLeaseOptions
    {
        LeaseDuration = TimeSpan.FromSeconds(30),
        RetryInterval = TimeSpan.FromMilliseconds(100),
        ReservationDuration = TimeSpan.FromMinutes(2)
    },
    cancellationToken);

await using var lease = await reservation.AcquireAsync(cancellationToken);
await ProcessOrderAsync(lease.FencingToken, cancellationToken);
```

A reservation is never authorization to execute. It is a provider-owned ticket; only the lease returned by `AcquireAsync` owns the resource. Disposing or canceling a pending reservation removes its ticket. While a live reservation exists, immediate acquisitions do not bypass the queue.

Redis persists ticket order and liveness in cluster-keyed sorted sets and promotes the head with an atomic Lua script. SQL Server persists tickets in `dbo.PangoLeaseReservations` and promotes them inside a serializable transaction. PostgreSQL persists tickets in `"PangoLeaseReservations"` and serializes each resource with a transaction-scoped advisory lock. MongoDB keeps a resource's live ticket list in the same atomically updated document as its lease, using server time. Local uses an in-memory queue and therefore coordinates only one process.

FIFO applies to live reservations accepted by the same provider. A canceled or dead participant is removed or expires after `ReservationDuration`; no queue can promise exactly-once execution. CrowCast/Gossip is deliberately not an authority for ticket order or lease ownership.

## Getting Started

Choose the provider that matches the scope of coordination. Every provider uses the same `IPangoLeaseProvider` contract and returns an `IAsyncDisposable` lease.

### 1. Local coordination

Install the core package:

```bash
dotnet add package PangoLease
```

Use `LocalPangoLeaseProvider` when all contenders live in one process:

```csharp
using PangoLease;
using PangoLease.Local;

var provider = new LocalPangoLeaseProvider();

await using var lease = await provider.TryAcquireAsync(
    "invoice:4815",
    new PangoLeaseOptions
    {
        AcquisitionTimeout = TimeSpan.FromSeconds(5),
        LeaseDuration = TimeSpan.FromSeconds(30)
    },
    cancellationToken: cancellationToken);

if (lease is not null && lease.IsHeld)
{
    // Only the current lease owner may execute this critical section.
    await ProcessInvoiceAsync(cancellationToken);
}
```

### 2. Redis coordination

Install the Redis provider and connect with StackExchange.Redis:

```bash
dotnet add package PangoLease.Redis
```

```csharp
using PangoLease.Redis;
using StackExchange.Redis;

using var multiplexer = await ConnectionMultiplexer.ConnectAsync("localhost:6379");
var provider = new RedisPangoLeaseProvider(multiplexer);

await using var lease = await provider.TryAcquireAsync(
    "jobs:monthly-close",
    new PangoLeaseOptions { LeaseDuration = TimeSpan.FromSeconds(30) },
    cancellationToken);

if (lease is not null)
{
    await RunMonthlyCloseAsync(lease.FencingToken, cancellationToken);
}
```

Redis leases use atomic scripts, owner IDs, expirations, and fencing tokens. The protected resource must validate the fencing token before accepting a write.

### 3. MongoDB coordination

Install the MongoDB provider. MongoDB creates the lease collection automatically; no schema setup is required:

```bash
dotnet add package PangoLease.MongoDB
```

```csharp
using MongoDB.Driver;
using PangoLease.MongoDB;

var client = new MongoClient("mongodb://localhost:27017");
var database = client.GetDatabase("PangoLease");
var provider = new MongoPangoLeaseProvider(database);

await using var lease = await provider.TryAcquireAsync(
    "jobs:rebuild-index",
    new PangoLeaseOptions { LeaseDuration = TimeSpan.FromSeconds(30) },
    cancellationToken);

if (lease is not null)
{
    await RebuildIndexAsync(lease.FencingToken, cancellationToken);
}
```

MongoDB uses an atomic update pipeline and the database server's `$$NOW` timestamp, so expiration is not calculated from the application host's wall clock. Releasing a lease expires its document while retaining its fencing-token sequence.

MongoDB standalone is supported in `Standard` mode. For a production deployment that must retain leases across primary failover, use a replica set, include its replica-set name in the connection string, and explicitly require majority acknowledgement:

```csharp
var provider = new MongoPangoLeaseProvider(
    new MongoClient("mongodb://mongo-1,mongo-2,mongo-3/?replicaSet=rs0")
        .GetDatabase("PangoLease"),
    providerOptions: new MongoPangoLeaseProviderOptions
    {
        Guarantee = MongoPangoLeaseGuarantee.MajorityReplicaSet
    });
```

`MajorityReplicaSet` validates the deployment through MongoDB's `hello` command and refuses to acquire a lease from a standalone server. It uses majority write concern and majority read concern. Fencing-token validation by the protected resource remains required in every mode.

### 4. SQL Server coordination

Install the SQL Server provider, create its schema once during deployment, then acquire leases normally:

```bash
dotnet add package PangoLease.SqlServer
```

```csharp
using PangoLease.SqlServer;

var connectionString = configuration.GetConnectionString("PangoLease")!;

await SqlServerPangoLeaseSchema.EnsureCreatedAsync(
    connectionString,
    cancellationToken);

var provider = new SqlServerPangoLeaseProvider(connectionString);

await using var lease = await provider.TryAcquireAsync(
    "migrations:tenant-a",
    new PangoLeaseOptions { LeaseDuration = TimeSpan.FromMinutes(1) },
    cancellationToken);

if (lease is not null)
{
    await RunTenantMigrationAsync(lease.FencingToken, cancellationToken);
}
```

The SQL Server provider stores the current owner, expiry, and fencing token in `dbo.PangoLeases`. Releasing a lease expires it while preserving the token sequence for the next owner.
`EnsureCreatedAsync` also creates `dbo.PangoLeaseReservations`, required for durable fair reservations.

### 5. PostgreSQL coordination

Install the PostgreSQL provider, create its schema once during deployment, then use it through the same lease contract:

```bash
dotnet add package PangoLease.Postgres
```

```csharp
using PangoLease.Postgres;

var connectionString = configuration.GetConnectionString("PangoLease")!;

await PostgresPangoLeaseSchema.EnsureCreatedAsync(connectionString, cancellationToken);

var provider = new PostgresPangoLeaseProvider(connectionString);

await using var lease = await provider.TryAcquireAsync(
    "migrations:tenant-a",
    new PangoLeaseOptions { LeaseDuration = TimeSpan.FromMinutes(1) },
    cancellationToken);

if (lease is not null)
{
    await RunTenantMigrationAsync(lease.FencingToken, cancellationToken);
}
```

`PangoLease.Postgres` uses direct Npgsql commands, PostgreSQL server time, and a transaction-scoped advisory lock for each resource. The schema initializer creates both `"PangoLeases"` and `"PangoLeaseReservations"`; releases preserve the resource's fencing-token sequence.

### 6. CrowCast lifecycle broadcasts

CrowCast complements a provider with membership-aware, eventually consistent observations. It is never the source of truth for lease ownership, fencing tokens, or FIFO order. Configure the CrowCast message contract, then decorate the provider you already trust:

```csharp
using CrowCast;
using CrowCast.DependencyInjection;
using PangoLease.CrowCast;

var crowCastBuilder = services.AddCrowCast();
crowCastBuilder.AddPangoLeaseLifecycleMessages();

var authoritativeProvider = new PostgresPangoLeaseProvider(connectionString);
IPangoLeaseProvider observedProvider = authoritativeProvider.WithCrowCast(crowCast);
```

The decorator broadcasts `Reserved`, `Acquired`, `Renewed`, `Released`, `Lost`, and `ReservationCanceled` events. Publication is deliberately fail-open: if a peer is unavailable or a CrowCast publication fails, the lease returned by Redis, PostgreSQL, SQL Server, MongoDB, or another wrapped provider remains governed solely by that provider.

### 7. React to lost ownership

Never continue protected work after ownership is lost. `LostToken` is canceled when expiration or a failed renewal makes the handle unsafe:

```csharp
using var lostOwnership = lease.LostToken.Register(
    () => logger.LogWarning("Lost lease for {Resource}", lease.Resource));

await lease.RenewAsync(cancellationToken);
```

`RenewAsync` throws `PangoLeaseLostException` when the provider no longer recognizes the owner. Release happens automatically through `await using`.

The same contracts keep applications independent of the selected transport:

```csharp
public interface IPangoLeaseProvider
{
    ValueTask<IPangoLease?> TryAcquireAsync(
        string resource,
        PangoLeaseOptions? options = null,
        CancellationToken cancellationToken = default);
}

public interface IPangoLeaseReservationProvider : IPangoLeaseProvider
{
    ValueTask<IPangoLeaseReservation> ReserveAsync(
        string resource,
        PangoLeaseOptions? options = null,
        CancellationToken cancellationToken = default);
}

public interface IPangoLease : IAsyncDisposable
{
    string Resource { get; }
    bool IsHeld { get; }
    long FencingToken { get; }
    CancellationToken LostToken { get; }

    ValueTask RenewAsync(CancellationToken cancellationToken = default);
    ValueTask ReleaseAsync(CancellationToken cancellationToken = default);
}
```

`await using` guarantees that the application releases the lease when it leaves scope, including when the protected operation throws.

## Fencing Tokens

An expiring lease alone cannot prevent a paused or disconnected former owner from writing after a new owner acquires the same resource. Distributed providers therefore expose a fencing token for every acquired lease:

```csharp
await using var lease = await provider.TryAcquireAsync(
    "billing:close-month",
    cancellationToken: cancellationToken);

if (lease is null)
{
    return;
}

await repository.CloseMonthAsync(
    monthId,
    fencingToken: lease.FencingToken,
    cancellationToken);
```

The protected resource stores the largest fencing token it has accepted and rejects any lower token. This prevents an old owner from acting after its lease expires.

## Backends And Guarantees

PangoLease makes backend guarantees explicit. A provider's transport is not an interchangeable implementation detail when safety requirements differ.

| Backend | Suitable for | Important boundary |
| --- | --- | --- |
| Local | Threads and tasks in one process | Does not coordinate across processes or machines. |
| MongoDB (standard) | Development, tests, or a single central MongoDB instance | A standalone server cannot retain a majority-confirmed lease through primary failover. |
| MongoDB (majority replica set) | Production distributed jobs that use MongoDB replica sets | Requires replica-set discovery and `MajorityReplicaSet`; still validate fencing tokens at the protected resource. |
| Redis | Low-latency distributed jobs and idempotent operations | Use fencing tokens; a TTL alone is not sufficient. |
| PostgreSQL | Services that already depend on PostgreSQL and need durable lease and FIFO queue state | Uses server time, transaction-scoped per-resource advisory locks, and fencing tokens. |
| SQL Server | Services that already depend on SQL Server and need durable lease and FIFO queue state | Uses serializable transactions and fencing tokens. |
| Database | Work already protected by the same database transaction or connection | Document whether the lock is connection-, transaction-, or time-scoped. |
| Consensus | Leader election and high-value resources | Preserves safety during partitions by sacrificing availability when necessary. |
| Gossip | Membership, discovery, health, and capacity signals | It is eventually consistent and is not a strict mutex authority. |

Database providers will use their native ADO.NET drivers directly. Session-scoped mechanisms such as PostgreSQL advisory locks, SQL Server application locks, and MySQL named locks must retain precise ownership of their physical connection; EF Core is intentionally not part of PangoLease's locking path.

## Architecture

```text
PangoLease
    └─ Public contracts, local in-process leases, policies, and telemetry.

PangoLease.Redis
    └─ Distributed leases backed by Redis.

PangoLease.MongoDB
    └─ Distributed leases backed by atomic MongoDB document updates.

PangoLease.SqlServer / PangoLease.Postgres
    └─ Database-backed leases and locks.

PangoLease.CrowCast
    └─ Advisory lifecycle broadcast; never the authority of exclusion.

PangoLease.Consensus
    └─ Future consensus-provider adapters.
```

## Design Principles

- Transport-neutral contracts for local and distributed coordination.
- Native async APIs, `CancellationToken` support, and handles that implement `IAsyncDisposable`.
- A clear separation between contract, implementation, and transport.
- Explicit timeout, renewal, expiry, release, and lost-ownership behavior.
- No hidden guarantee upgrades: each provider must document its actual consistency and failure model.
- No dependency on HTTP, workers, queues, services, or a specific infrastructure stack.
- Telemetry designed for `ILogger`, `ActivitySource`, and `Meter`, including wait time, contention, renewal, expiration, loss, and release.

## Expected Behavior

- Leases are non-reentrant by default.
- Failure to acquire a lease is distinct from losing one that was already held.
- A reservation is distinct from a lease; it must reach the durable queue head before it can execute work.
- A failed renewal is observable, and lost ownership cancels `LostToken`.
- The caller controls acquisition limits and cancellation.
- Handles can be released explicitly or automatically through `await using`.

## Use Cases

- Ensure a distributed job runs once.
- Lock a user, account, document, order, file, or shared entity.
- Make event processing idempotent.
- Coordinate migrations, initialization, cleanup, or leader election.
- Limit distributed concurrency with a semaphore.
- Use local mutexes and reader-writer locks inside one process.

## What PangoLease Is Not

- A load balancer or network proxy.
- A task executor, scheduler, queue, or messaging system.
- A replacement for a database or consensus system.
- A promise of strong consistency when a backend only offers expiring leases.
- A claim that gossip alone can provide strict mutual exclusion.

## Status

`PangoLease`, `PangoLease.MongoDB`, `PangoLease.Postgres`, `PangoLease.Redis`, and `PangoLease.SqlServer` are covered by unit tests. Redis, SQL Server, MongoDB, and PostgreSQL have functional tests against real providers. `PangoLease.CrowCast` is an optional advisory integration, not a consensus or locking backend. MySQL and consensus-provider adapters remain future packages.

## Development

PangoLease targets .NET 8, .NET 9, and .NET 10.

```bash
dotnet test PangoLease.sln
```

The test project enforces 100% line coverage and 100% branch coverage.

## Distributed Provider Sample

Run the MongoDB, PostgreSQL, Redis, and/or SQL Server provider against real infrastructure by setting the relevant connection strings, then running:

```bash
dotnet run --project samples/PangoLease.DistributedSample
```

```powershell
$env:PANGOLEASE_MONGODB_CONNECTION_STRING = "mongodb://localhost:27017"
$env:PANGOLEASE_MONGODB_DATABASE = "PangoLeaseSample"
$env:PANGOLEASE_POSTGRES_CONNECTION_STRING = "Host=localhost;Port=5432;Database=pangolease;Username=postgres;Password=postgres"
$env:PANGOLEASE_REDIS_CONNECTION_STRING = "localhost:6379"
$env:PANGOLEASE_SQLSERVER_CONNECTION_STRING = "Server=localhost;Database=PangoLease;Integrated Security=true;TrustServerCertificate=true"
```

To run the MongoDB sample with replica-set majority guarantees, set `PANGOLEASE_MONGODB_MAJORITY_REPLICA_SET=true` and use a replica-set connection string. The sample creates PostgreSQL and SQL Server schemas when needed and prints the fencing token obtained from each provider. Add `--queue` to exercise durable FIFO reservations.

Pass `-- --queue` to register a durable reservation and wait for its turn instead of using an immediate lease attempt:

```bash
dotnet run --project samples/PangoLease.DistributedSample -- --queue
```

Functional tests use the same variables and skip only when their backing service is unavailable:

```bash
dotnet test tests/PangoLease.FunctionalTests
```

Set `PANGOLEASE_MONGODB_REPLICA_SET_CONNECTION_STRING` as well to exercise the MongoDB `MajorityReplicaSet` flow. Set `PANGOLEASE_MONGODB_STANDALONE_CONNECTION_STRING` to verify that this mode rejects a real standalone server.

## License

PangoLease is licensed under the [MIT License](LICENSE).

