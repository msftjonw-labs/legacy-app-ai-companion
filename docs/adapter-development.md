# Developing an adapter

Use `LegacyAI.Contracts.ILegacyApplicationAdapter` and the registry in `LegacyAI.AdapterFramework`. Adapters are trusted, reviewed .NET code installed at build time, not downloadable plugins. Keep transport extraction separate from restaurant-specific rules.

## Contract

- `Type`: stable transport identifier used by `SourceDefinition.adapterType`.
- `ValidateAsync`: bounded connectivity/authorization checks returning `AdapterHealth`.
- `DiscoverAsync`: authorized collections, fields, suggested mappings and explicit consistency limits. Discovery must never scan outside configured roots/origins.
- `ReadAsync`: return a versioned `SourceSnapshot` and changed flag using the previous change token. Reconciliation must recover updates/deletions and downtime without treating ID-only watermarks as sufficient for mutable records.
- Throw actionable `AdapterException` errors with a safe code/message; do not expose credentials, arbitrary source rows or connection strings in logs.

The JSON examples use ASP.NET Core web naming conventions: `id`, `applicationId`, `adapterType`, `mappings`. Each `EntityMapping` has `collection` and a `fields` dictionary from canonical field name to source field name. Canonical groups are `reservations`, `staffShifts`, `inventory` and optional `staffRequests`; see [adapters](adapters.md) and [integrated mappings](../config/example-integrated-adapter.json).

Populate provenance: application/adapter/source identifiers, source event timestamp, timezone, observed time, mapping version and correlation ID. Validate required fields, finite/nonnegative quantities, timestamp offsets and shift ranges; reject malformed records rather than inventing inventory. Employee identity is optional for basic staffing but required for active leave/flexible-request association. Prefer immutable employee IDs in production mappings; the sample uses names.

Optional inventory `date` uses strict `yyyy-MM-dd` and participates in reconciliation. Dated stock cannot supply another day. Current ARM64 registration builds reviewed templates from authorized SQLite/JSON schemas, not arbitrary generated/executable plugins. Other application domains require reviewed mapping and rule profiles; preserve resumable permission/input states rather than reporting unsupported access as success.

## Safety and verification

Honor cancellation and polling limits; bound response/file size, row/page count, concurrency, retries and timeouts. Never mutate the source or install triggers. Quote/validate mapped identifiers; do not accept arbitrary SQL. Apply authorized path/origin checks before opening files or making requests, including redirects and pagination.

Test valid mappings, schema failures, malformed records, update/delete detection, atomic file replacement, denied paths/origins, cancellation and repeated idempotent reads. For SQLite, verify `PRAGMA integrity_check`, unchanged schema and source contents across reads; exercise WAL activity and sharing/locking errors. Use a disposable fixture, not a production database. Prove failure leaves prior results explicitly stale and other configured applications operational.

See [adapters.md](adapters.md) for implemented transport limits and [CONTRIBUTING.md](../CONTRIBUTING.md) for contribution checks.
