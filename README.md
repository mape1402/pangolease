# PangoLease

[![Build](https://github.com/mape1402/pangolease/actions/workflows/build-and-release.yml/badge.svg)](https://github.com/mape1402/pangolease/actions/workflows/build-and-release.yml)
[![NuGet](https://img.shields.io/nuget/v/PangoLease.svg)](https://www.nuget.org/packages/PangoLease)
[![Downloads](https://img.shields.io/nuget/dt/PangoLease.svg)](https://www.nuget.org/packages/PangoLease)
![License](https://img.shields.io/github/license/mape1402/pangolease.svg)

![PangoLease distributed coordination](assets/readme-hero.png)

PangoLease is a .NET library for local and distributed coordination. It offers a transport-neutral API for acquiring temporary, renewable ownership of a resource so that one participant can safely enter a critical section at a time.

PangoLease is not a load balancer, proxy, task runner, or messaging system. Its job is concurrency: who may enter, for how long, and how the application learns that ownership has been lost.

> **Distributed coordination, guarded by design.**

## Packages

```bash
dotnet add package PangoLease
```

- `PangoLease`: the core package and public coordination contracts.

Provider packages are planned as separate, composable packages rather than implementation details hidden behind the core API:

- `PangoLease.Local`: process-local mutexes, reader-writer locks, and semaphores.
- `PangoLease.Redis`: distributed leases backed by Redis.
- `PangoLease.SqlServer`, `PangoLease.Postgres`, and `PangoLease.MySql`: database-backed coordination.
- `PangoLease.Gossip`: membership and node-discovery support; never the sole authority for strict exclusion.
- `PangoLease.Consensus`: future adapters for consensus systems such as etcd, Consul, or ZooKeeper.

## Concepts

- **Resource**: the stable key that identifies what is being protected, such as `invoice:4815` or `billing:close-month`.
- **Lease**: temporary, renewable ownership of a resource. A lease must be released when the protected work ends.
- **Provider**: the local or distributed mechanism that attempts to acquire the lease.
- **Expiry and renewal**: a lease has bounded validity; a client renews it while it continues to own the resource.
- **Fencing token**: a monotonically increasing token that lets the protected resource reject stale owners.
- **Lost ownership**: a provider signals when a held lease can no longer be trusted, allowing the application to stop protected work promptly.

## Quick Start

The public API is designed around an asynchronous, disposable handle. The intended consumer experience is:

```csharp
await using var lease = await provider.TryAcquireAsync(
    "invoice:4815",
    cancellationToken: cancellationToken);

if (lease is not null && lease.IsHeld)
{
    // Only the current lease owner may execute this critical section.
    await ProcessInvoiceAsync(cancellationToken);
}
```

The corresponding contracts keep applications independent of the selected transport:

```csharp
public interface IPangoLeaseProvider
{
    ValueTask<IPangoLease?> TryAcquireAsync(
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
| Redis | Low-latency distributed jobs and idempotent operations | Use fencing tokens; a TTL alone is not sufficient. |
| Database | Work already protected by the same database transaction or connection | Document whether the lock is connection-, transaction-, or time-scoped. |
| Consensus | Leader election and high-value resources | Preserves safety during partitions by sacrificing availability when necessary. |
| Gossip | Membership, discovery, health, and capacity signals | It is eventually consistent and is not a strict mutex authority. |

## Architecture

```text
PangoLease.Abstractions
    └─ Public contracts: leases, mutexes, semaphores, providers, and options.

PangoLease
    └─ Core policies, composition, utilities, and telemetry.

PangoLease.Local
    └─ In-process mutexes, reader-writer locks, and semaphores.

PangoLease.Redis
    └─ Distributed leases backed by Redis.

PangoLease.SqlServer / PangoLease.Postgres / PangoLease.MySql
    └─ Database-backed leases and locks.

PangoLease.Gossip
    └─ Membership and discovery; not the authority of exclusion.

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

The repository currently contains the initial package and test-project foundation. The provider API and implementations described above are the product direction; they will ship as their guarantees, tests, and operational behavior are ready.

## Development

PangoLease targets .NET 8, .NET 9, and .NET 10.

```bash
dotnet test PangoLease.sln
```

## License

PangoLease is licensed under the [MIT License](LICENSE).

