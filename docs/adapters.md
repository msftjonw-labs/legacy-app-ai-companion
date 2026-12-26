# Read-only adapters

Focused executable checks: from `LegacyAI`, run
`dotnet run --project src\LegacyAI.Adapters.File\Checks`.
These cover real CSV reads, normalization/reconciliation, authorization and HTTP
handler simulations; they do not claim real network or SQLite/container validation.

Construct `SqliteAdapter(SourceAuthorization)`, `FileAdapter(SourceAuthorization)` or
`HttpAdapter(SourceAuthorization, HttpClient? = null)`. Parameterless constructors deny
all sources. `SourceAuthorization(IEnumerable<string> allowedRoots,
IEnumerable<string> allowedHttpOrigins)` accepts explicit absolute data roots and
HTTP(S) origins (scheme/host/port only). `Validate(SourceDefinition)` and
`ValidateEndpoint(Uri)` throw actionable `AdapterException`s. Paths outside roots,
device/alternate-stream paths and reparse-point components are denied. Protect root
directories from untrusted rename/link creation with host ACLs; path validation does
not replace filesystem permissions or remove filesystem race conditions.

`ValidateAsync` reports health; discovery/read failures throw `AdapterException`.
Cancellation requested by the caller propagates. Discovery is scoped to the supplied
source, never scans neighboring paths or endpoints, and does not infer a business domain.
All constructors share the centralized framework `Normalizer`.

## Mappings and reconciliation

`Mappings` keys are `reservations` (`id`, `startsAt`, `guests`, optional `menuItem`/`endsAt`),
`staffShifts` (`id`, `startsAt`, `endsAt`, `role`, optional `employee`) and `inventory`
(`id`, `name`, `quantity`, `unitsPerCover`, optional `date` as `yyyy-MM-dd`). `Collection` selects a table/JSON
collection; `Fields` maps canonical names to source columns/properties. Partial entity
sets are allowed. Missing quantities, duplicate IDs, malformed dates and invalid
numbers fail the entire snapshot. Dates require ISO 8601 seconds and explicit `Z`
or numeric offset; configure a valid system timezone separately. Inventory has no
source event timestamp: its provenance uses `null` to mean unknown, not an invented
event or observation time. Reservation/shift provenance uses their start time.
Mapped scalar fields are limited to 1024 characters (source IDs to 128), reservation
guests to 100000 per record, and inventory quantities/units-per-cover to one billion.
Zero units-per-cover is valid observed zero demand. Restaurant analysis requires
reservations; absent staffing or inventory mappings are explicitly unknown.

The optional `staffRequests` group maps `id`, `employee`, `kind`, `status`,
`startsAt`, `endsAt`, and flexible-request `shiftId`, `proposedStart`, `proposedEnd`.
Kinds are leave/flexible; statuses are pending/approved/rejected. Active requests
require employee identity on mapped shifts; flexible targets must belong to that
employee. Duration/request/status edits and deletions participate in change tokens.
See [example-integrated-adapter.json](../config/example-integrated-adapter.json).

There is **no assumed reliable update timestamp**. Every read reconciles the complete
current state, at most 10,000 rows per entity. Overflow fails explicitly rather than
silently losing current state. After downtime, the next successful read includes all
current records and deletions; intermediate historical events are not reconstructed.
Sorted canonical normalized content produces the change token; observed time and
correlation IDs are excluded. Mapping version/timezone/source identity are included.
`SourceSnapshot.ObservedAt` is the source publication last-write time for files and
SQLite snapshots, not the current ingestion time. A stopped publisher therefore
becomes stale even if its unchanged output remains readable. Live SQLite uses the
newer of main-file/WAL last-write timestamps. File probes read metadata from the
opened handle so atomic replacement cannot substitute another file's timestamp.
`Provenance.ObservedAt` is ingestion time. HTTP has no general publication timestamp
contract and uses successful ingestion time. Poll interval defaults to five seconds.

Integrated ARM64 mode uses authenticated snapshots from an optional scoped host bridge.
Registration validates actual records; explicit analysis reads current data. Readiness
polling does not extract operational data. Discovery follows approved associated paths
and assembles reviewed SQLite/JSON templates; unmapped tables/columns are not exported.
The adapter/model and host bridge are started/stopped together. Earlier companion modes
retain background polling.

## SQLite

`SqliteAdapter.ReadOnlyConnectionString(path)` exposes the exact settings for
independent write-refusal tests: `Mode=ReadOnly`, private cache, pooling disabled,
two-second busy timeout. Each operation additionally sets `query_only=ON` and
`trusted_schema=OFF`. Reads/discovery use one deferred read transaction; identifiers
are verified against bounded table/column discovery and double-quoted safely.
No statements create tables, triggers, journal files or source rows.

Preferred deployment is the separately authorized host online-backup publisher:
SQLite's backup API reads a live database consistently, and publishes completed
snapshots by atomic replacement. Container mounts published output read-only.
**Never copy a live main database file.** Direct live WAL reads require suitable
existing WAL/SHM files and filesystem permissions. The database header is checked
before SQLite opens it: WAL mode requires both sidecars, even after a clean shutdown
that deleted them. Missing SHM is also refused when WAL is present. If SQLite still requires writable SHM or cannot access
the sidecars, extraction fails with the snapshot-publisher alternative; do not grant
the container source write access. Enforce a read-only mount/ACL, including sidecars.
Read transactions are short and bounded, but rollback-journal writers can still
briefly contend with readers. Discovery supports 100 tables/256 columns each.

## Files

UTF-8 JSON supports `{ "collection": [ { "column": "value" } ] }`; a top-level
array requires exactly one mapping. CSV supports quoted commas/newlines, escaped
quotes and CRLF/LF. CSV requires exactly one mapping; its `Collection` is an
arbitrary logical name, not necessarily the filename. A header is mandatory.
Open uses read access and `FileShare.ReadWrite | FileShare.Delete`. Two complete
bounded probes 50 ms apart must match exactly. Incomplete/malformed data is rejected,
not defaulted. Equal probes cannot prove a paused producer has finished writing:
producers should write a separate file and atomically replace the published path.
Each probe/body is limited to 16 MiB.

## HTTP

GET only. Optional bearer credentials are sent in the Authorization header, never
included in errors. URL userinfo/fragments are forbidden; query strings are supported.
Redirects are disabled on the owned client, and all 3xx statuses fail. **An injected
HttpClient is trusted infrastructure and must also disable automatic redirects,
cookies and implicit credentials**; inject a test handler or explicitly configure
`HttpClientHandler.AllowAutoRedirect=false`. Do not inject a default redirect-following
client. Origin authorization permits every path/query on that exact authorized
origin; it is not a DNS/network egress firewall.

JSON object collections use normal mappings. A top-level array or `Http.ItemsProperty`
(one literal property name) requires exactly one mapping. `PageParameter` enables
integer paging starting at `FirstPage`; existing query parameters are preserved and
the configured page parameter replaced. An empty page terminates pagination.
`MaxPages` (1..100, including the empty terminator) exhaustion fails rather than
returning a truncated snapshot. A total extraction timeout of 1..120 seconds and
16 MiB for the complete reconciliation bound reads (and each individual body is
bounded before parsing). Total rows remain limited per collection. A multi-page
server must provide stable snapshot pagination; adapter requests alone cannot
guarantee consistency across changing pages. Prefer one complete response or an
existing endpoint snapshot/version mechanism. HTTP errors never echo response
bodies, source paths, query strings or credentials.
