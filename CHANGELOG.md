# Changelog

All notable changes to this project will be documented in this file.

## [v1.0.4] - 2026-12-02

### Added

- Opt-in, provider-neutral telemetry through standard .NET `ActivitySource` and `Meter` instruments, with no required OpenTelemetry dependency.
- Traces and metrics for acquisition, contention, reservations, renewals, releases, active leases, and lost ownership.
- Normal and keyed DI decorators plus `WithTelemetry(...)` for manually composed providers.

### Changed

- Documented OpenTelemetry integration and protected resource names from metric dimensions by default to prevent cardinality and data-exposure issues.

## [v1.0.3] - 2026-12-01

### Added

- `PangoLease.Postgres`, a native Npgsql provider with server-time expiry, fencing tokens, transaction-scoped per-resource advisory locks, and durable FIFO reservations.
- `PangoLease.CrowCast`, an optional fail-open integration that broadcasts advisory lease lifecycle events without becoming a lease authority.
- Unit, integration, and real-provider functional coverage for PostgreSQL, plus PostgreSQL support in the distributed-provider sample.
- DI-first registrations for every current provider, including keyed registrations and host-configured data source or connection-factory support for PostgreSQL and SQL Server.

## [v1.0.2] - 2026-11-30

### Added

- Bounded acquisition through `AcquisitionTimeout` for Redis, SQL Server, and MongoDB, matching Local semantics.
- `AcquireAsync`, which turns an exhausted nullable acquisition into a typed timeout.
- Durable FIFO reservations through `IPangoLeaseReservationProvider` and `IPangoLeaseReservation`.
- Atomic reservation queues for Redis, SQL Server, and MongoDB, plus an in-process Local queue.
- Functional FIFO tests against real Redis, SQL Server, and MongoDB providers and queue mode in the distributed sample.

## [v1.0.1] - 2026-11-30

### Added

- Public lease contracts, options, fencing tokens, and lost-ownership signaling.
- `LocalPangoLeaseProvider` for exclusive in-process coordination.
- Expiration, manual renewal, cancellation, and idempotent release semantics.
- Deterministic, granular tests with a 99% line and 99% branch coverage gate.
- `PangoLease.Redis` with atomic acquire, renew, and release scripts.
- `PangoLease.SqlServer` with a schema initializer, serializable acquisition, and persistent fencing tokens.
- Functional tests and a distributed-provider sample for Redis and SQL Server.
- `PangoLease.MongoDB` with server-time atomic lease updates, standalone support, and an opt-in majority replica-set guarantee.
- MongoDB unit tests, functional tests against standalone and replica-set deployments, and sample support.

