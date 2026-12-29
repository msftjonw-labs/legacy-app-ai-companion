# Executed validation

## General-service CLI startup

The launcher readiness check now requires the integrated service's `general`
application identifier instead of the obsolete `restaurant` identifier.
Against the rebuilt Windows ARM64 image, `legacyai start` completed successfully
in under one second, opened the companion URL, and refreshed the saved endpoint
to the running container's address. The capabilities endpoint reported ready,
and the companion page returned HTTP 200. No container recreation or
registration changes were needed.

## Registration Resolve popup

The popup toolbar now reads Authorize, Resolve, Logs, Close. Browser geometry
checks confirm equal button height/top coordinates and Close at the far right.
Mocked checks also verify Close without grants and Windows-access authorization
performing validation retry rather than granting permissions. The Validate
controls and popup app selector are removed. Browser checks with multiple
registrations confirm that each popup displays only its target app's details
and logs, ready apps appear only in the main dropdown, unfinished apps reopen
their own popup, and Refresh never opens a popup.

The solution builds with zero warnings/errors. All four managed runners pass:
34 unit, 30 adapter, 28 integration and nine resilience checks.
Resolve checks cover metadata and operational consent boundaries, ambiguous
sources, stale SQL Server targets, unsupported extensions, missing WAL sidecars,
redacted configuration failures, persisted reports, and recovery using existing
grants. External files/configuration remain unchanged.

Isolated mocked browser checks passed for NeedsInput popup opening, popup-only
Logs, model-independent Resolve, exact target/operation rendering, decline without
grants, explicit approval, visible resolution errors, manual-only external
repairs, safe text rendering and alternative-source selection in Logs.
No JavaScript page errors occurred. The fixture is not a live application pairing;
the installed image and existing registrations were not changed.
Resolve uses deterministic diagnostics and consumes no model tokens.

## General analysis

The schema-aware integrated path builds with zero warnings/errors. Managed
checks pass: 34 unit, 30 adapter, 26 integration and nine resilience checks.
They cover non-restaurant SQLite/JSON registration, SQL Server selected-field
and count-only reads, deterministic aggregates/products, column comparisons,
numeric sorting, explicit ISO dates, invalid plans, nulls, overflow, display
limits, source identity, missing WAL sidecars, ambiguous JSON collections and
clarification without reading operational records.

Actual cached local Phi passed synthetic collection-count, column-comparison,
field-product-sum and undefined-business-meaning clarification checks through
`--verify-tabular-model`. This is real
inference on the host, not a live application or rebuilt container test.

An isolated browser fixture passed generic row/aggregate rendering, displayed
plan/evidence, clarification without fabricated observations, stale inquiry
discard, Not now preserving pending scopes, Refresh reopening approval, and
one explicit approval. No JavaScript page errors occurred. The fixture used
mock APIs; deployed registrations and external application data were untouched.
The updated integrated PowerShell test parses successfully but was not run
against a deployed container. No live SQL Server database has been validated.

See [general analysis](general-analysis.md) for bounds and the intentional
integrated API response change. Historical deployment checks below describe
older images, not deployment of this implementation.

## SQL Server registration

The solution builds with zero warnings/errors. All four managed runners pass:
30 unit checks, 30 file/HTTP adapter checks, 23 integration checks, and nine
service/UI resilience checks.

SQL Server checks exercise exact database consent, both authentication modes,
credential redaction, configuration changes, snapshot transactions, mapped
SELECTs, 10,000/10,001-row boundaries, schema/field limits, identifier quoting
and casing, timezone ambiguity, deterministic normalization/analysis, and
registration persistence/removal. An actual SqlClient loopback connection-failure
check verifies provider loading and redacted failure handling. Database reads
otherwise use provider fixtures, **not a running SQL Server**. No live SQL Server
or SQL Server container execution has been validated.

Browser checks against an isolated companion page with mocked registration APIs
passed for Windows and SQL login modes: the popup showed the server, database,
and authentication mode; Not now granted nothing; reopening and Authorize all
reached Ready with exactly one approval request and no page errors. The temporary
server and state were removed; existing deployed registrations were untouched.

For a real-server check, provide an absolute path to protected local configuration
with one declared connection string, explicitly approve that test, and run:

```powershell
$env:LEGACYAI_TEST_SQLSERVER_CONFIG = 'C:\private\sqlserver.config.json'
$env:LEGACYAI_TEST_SQLSERVER_APPROVED = 'true'
dotnet run --project tests\integration\LegacyAI.IntegrationTests.csproj -c Release
```

This approval is only for the test run; it does not create application
registrations. The database must already meet the permissions/TLS/snapshot
prerequisites and expose reviewed restaurant mappings. No data writes or schema
setup are performed. Omit these variables to skip the live check explicitly.

## Standalone repository separation

LegacyAI now builds its own thirteen-project solution without the restaurant
project. The restaurant source, published executable, operational databases,
shortcut and build outputs moved into a sibling `RestaurantBackOffice` folder
with its own two-project solution, installer and tests. Both solutions built
with zero warnings/errors. All project references and linked source inputs were
verified to resolve within their respective repository boundaries.

The revised LegacyAI integration runner passed eight checks using real temporary
SQLite fixtures, without loading the restaurant assembly. The four
restaurant-specific regression checks moved into its own test runner and passed.
The actual relocated published executable also passed headless CRUD/integrity
verification using a disposable database. The executable, assembly, operational
database and existing SQLite sidecars retained their exact pre-move SHA-256
hashes. The regenerated shortcut and discovery sidecar select the relocated
restaurant-owned database.

The actual Windows AI container was stopped and verified not running while the
relocated published restaurant executable completed disposable-database CRUD.
Its assembly remained unchanged. The same container was restarted and real
model readiness restored. Temporary validation databases/logs were removed.

Git was initialized in LegacyAI only. Its own exclusions were verified to keep
credentials, persisted registrations, databases, deployment outputs, model
assets and compiled assemblies out of the repository file list. Nothing was
committed or pushed. Installation now publishes only LegacyAI and its bridge;
optional real outage tests accept an explicitly provided external application
path.

The AI lifecycle was restored with real model readiness and an available
companion webpage. The relocated registration retains its ID but clears its old
source and granted scopes: new installation-directory and database approvals
are required. No permissions were silently transferred or granted.

## Conditional Answer interface

The current image `59b21ffef6dd` includes **Ask a question**, **Answer**, the shortened registration description, no idle readiness message and the **Start**, **Validate**, **Refresh** button labels. The targeted build passed with zero warnings/errors and all nine resilience checks passed. The image was rebuilt as Windows ARM64 and deployed through CLI restart; the model and persistent registration were ready, and the desktop assembly hash remained unchanged.

The actual browser showed no Answer section on initial load, reload or an empty submission. A valid question revealed Answer while processing and then rendered a real local Phi explanation with the resolved next-week range. Clearing or editing the question hid Answer again. A delayed, browser-mocked response after an edit was discarded with an explicit resubmission message instead of displaying an answer for the wrong question.

## Lifecycle CLI validation

The project-root `legacyai.cmd` provides start, stop and restart through the existing owned-container/bridge scripts. All three changed PowerShell files passed syntax checks. Missing actions, invalid actions and extra arguments each returned usage and exit code 2 when invoked outside the project directory.

Actual CLI commands returned exit code 0 for start on a running service, two consecutive stops, restart from stopped and restart from running. Repeated start preserved the container identity; stop left both container and recorded bridge stopped. Restarts restored local model readiness and the persistent ready registration. The published restaurant assembly hash remained unchanged.

The Windows default browser visibly opened the companion at the newly discovered private URL after restart. These checks used retained native process handles to collect command exit codes; inherited long-lived bridge output handles made an initial shell-pipeline test wait after the CLI had exited. The CLI itself does not wait for the browser to close.

## Independence boundary

The revised restaurant sample is a standalone WinForms application. It has no AI project reference, AI Management control, AI client, listener or service dependency. All operational writes remain in the desktop application. The calendar and demonstration schema are intentional sample enhancements, not a claim that the revised sample is byte-identical to its original version.

The companion webpage, on-demand adapter, deterministic rules and embedded Foundry model share one ARM64 Windows container. An optional host bridge performs explicitly authorized discovery and read-only extraction; the lifecycle scripts stop it with the container. Neither component is required for restaurant operations.

## Baseline build and managed checks (before the key-free revision)

The full 14-project solution built with **zero warnings and zero errors**. All four console test runners passed:

- **30 unit checks:** deterministic staffing/capacity quantities, requests and reservation duration, seventy weekly business-hour slots, dated inventory, natural-language date bounds, normalization, inference validation and settings.
- **30 adapter checks:** file/HTTP authorization, bounded reads and normalization.
- **12 integration checks:** independent desktop assembly and CRUD, real read-only SQLite, reconciliation, schema/integrity, twelve employees and four-week data without reseeding, permission-aware registration, reviewed connector assembly and malformed-source recovery.
- **8 resilience checks:** authenticated ASP.NET pipeline, actionable validation errors, independent registered sources, stale evidence, recovery and service restart.

**80 managed checks passed.** Run these through `scripts/test.ps1 -Mode managed`; they are console runners, not `dotnet test` projects.

## Key-free revision validation

The targeted service/resilience build passed with zero warnings/errors, and **all nine resilience checks passed**, including a new test of the actual integrated ASP.NET pipeline. Without an administrator-key environment variable or request header, the API accepts local requests and serves the key-free companion. Same-origin requests succeed; foreign/opaque origins and cross-site fetches are rejected before source-authorization routes run. The existing eight non-integrated checks still pass.

The four modified deployment/preparation/validation scripts passed PowerShell syntax checks. The bridge credential and explicit data-access permission scopes are unchanged.

The image was rebuilt and the owned AI lifecycle restarted. Real container checks passed with no authentication header: persisted registration, model readiness, exact four-week reservation/guest totals, independent daily stock quantities and an available Phi explanation. Cross-site requests returned 403. The container receives no `LEGACYAI_ADMIN_KEY`, and the published desktop assembly hash remained unchanged. Opening the new companion origin automatically displayed the ready model and registration without a key field or sign-in.

The actual key-free webpage also completed a four-week natural-language analysis, displaying 476 reservations, 4,196 guests and an available Phi explanation with no error. No key input was present.

## Simplified general interface validation

The updated companion passed all nine targeted checks and was rebuilt into the ARM64 image. The live webpage contains **Operation analysis**, the unchanged **Registered application** selector, **Ask your question**, **Submit** and **Analysis result**. The Local service section, calendar controls, inventory view and result-tab buttons are absent; the application-path placeholder and result metadata are domain-neutral.

An empty submission displayed an explicit question-validation error. A real browser submission of "What needs attention in my operations next week?" completed without an error, resolved December 28 through January 3, and rendered an available local Phi explanation plus calculated evidence. Browser checks confirmed one question field, one registered-application selector and zero removed controls. The desktop assembly hash remained unchanged. Supported connector profiles and domain rules have not expanded.

## Registration and real analysis

The registration-action revision is deployed in ARM64 image `51ddb6872566`. Nine targeted checks passed. The live browser shows Application registration and the Start registration, Revalidate and Refresh registrations buttons on one row, each with a purpose-specific hover description. Registration details are hidden on initial load and after reload; clicking Refresh registrations or Revalidate displays the current ready-status message, source, connector and last-read timestamp without an error. A browser-intercepted Start registration request also displayed details with exactly one POST; that test did not create a new server registration.

The earlier live-static-copy attempt was rejected by Hyper-V, and its restart was declined. The later image rebuild and CLI restart were explicitly approved and also deployed the title-subtitle removal. Real Phi, persisted registration and the unchanged desktop assembly hash passed again.

Installation now includes all-users system PATH setup through `scripts/install-cli.ps1`, with a permission preflight before the integrated build. Both scripts passed syntax checks. The actual non-elevated preflight explicitly requested administrator permission and left system PATH unchanged. **The existing machine PATH entry is not yet installed**; an administrator must run the standalone setup. The elevated write, duplicate-entry behavior and environment notification have not been executed on this machine.

The deployed sample was registered from its published application path. Discovery requested two explicit scopes: the installation directory, then the referenced restaurant database and existing WAL/SHM files. After approval, the persistent registration reached `Ready` using a reviewed read-only SQLite connector.

Real authenticated analysis resolved "next four weeks" to **December 25, 2026 through January 21, 2027** for the execution date. Independent checks confirmed **476 reservations and 4,196 guests**, with daily ingredient demand counted once per booking rather than once per overlapping hour.

For December 25, the result included steak availability **15**, demand **52.5**, shortage **37.5**; vegetable availability **36**, demand **63**, shortage **27**. Staffing/capacity findings and a complete qualitative explanation came from the actual local Phi model. Deterministic calculations, not model prose, supplied authoritative quantities.

Unsupported schemas still need a supported mapping/profile. Permission prompts preserve progress but cannot grant Windows access that the bridge's account does not possess.

## Actual ARM64 and offline evidence

- Nano Server and Server Core LTSC2025 ARM64 images exist. Nano failed on required graphics/imaging/WinML dependencies; the user approved Server Core.
- Production image `legacyai-integrated:arm64`, current short image ID **`59b21ffef6dd`**, uses `servercore:ltsc2025-arm64`, self-contained `win-arm64` output and baked official Phi-4-mini CPU v5 assets. The baseline outage/offline checks used the preceding image `7a44de03438f`; the baked model assets are unchanged.
- The model loads inside the container under `ContainerUser`. The official VC ARM64 runtime is installed inside the image, not on the host.
- A separate actual **`--network none`** container returned a complete valid Phi explanation. It had no host or cloud model endpoint.
- Hyper-V isolation, an 8 GiB limit and 4096-token model/generation limits were used. GPU/NPU passthrough is not claimed.
- The deployment publishes no host port; the companion uses the container's discovered private NAT address.

## Complete AI lifecycle outage

The corrected published desktop verifier was exercised while **both the actual AI container and host bridge were stopped**:

1. Standalone reservation, schedule and inventory CRUD passed against a separate disposable database.
2. Persistence, calendar/business-hour calculations, validation, schema, WAL and integrity checks passed.
3. The published desktop assembly hash remained unchanged during the outage.
4. Restarting the AI lifecycle restored real model readiness and the existing persistent registration.
5. Fresh authenticated analysis passed exact range, reservation-count and daily-stock checks.

The final offline/outage run emitted its completion marker. Its bridge remains running for the requested live deployment; a retained parent process is not unfinished validation.

## Interactive verification and limits

The published desktop was reopened through the project shortcut. Its live calendar showed noon through 9 p.m. hourly columns, the combined Staffing tab and daily ingredient inventory. Advancing the shared week navigation updated inventory dates and quantities while preserving the selected tab.

Before the key-free revision, the companion webpage was connected with an approved administrator key retained only in that tab's session storage. Its registered-source card and local model showed `Ready`. A real natural-language four-week question rendered the exact range, 476 reservations, 4,196 guests and an available Phi explanation. The Risks and evidence table showed staffing and capacity findings; switching to Daily inventory displayed the independently verified December 25 steak and vegetable quantities above. The integrated companion now connects without a key; see [security](security.md) for the revised access boundary.

Historical in-app AI Management and notification checks are not evidence for this webpage-only architecture. Source reachability, registration readiness and model readiness are distinct; registration does not prove an executable is currently running. Four weeks are seeded; later stock plans remain explicitly unknown until entered.

See the [README](../README.md) for launch commands and [limitations](limitations.md) for remaining scope. Not every desktop control or production configuration has been exhaustively exercised.
