# Security and privacy

This is a single-host proof of concept, not a hardened multi-tenant product. The operator, host and local Docker daemon are trusted.

## Registration and access

- Path input alone grants no authority. The webpage explicitly states that Start permits bounded read-only metadata and supported configuration discovery within the app directory. Operational reads require Authorize all for the exact listed source and SQLite sidecar paths, even inside that directory. Closing the popup grants no operational access. API clients must explicitly request discovery (`discover: true`); the default retains staged consent.
- The optional host bridge performs authorized file access because the container cannot inspect arbitrary host paths. It never elevates or changes Windows ACLs. Web consent cannot override OS/database protection.
- Discovery is bounded to two associated directory levels and supported configuration references. Ambiguity needs selection; unsupported formats need a vendor export or reviewed connector.
- Read-only SQLite extraction uses private cache, no pooling, `query_only` and `trusted_schema=OFF`; only fields needed by a validated plan are exported. Existing SQLite journal access may be required. WAL-mode reads refuse missing WAL/SHM sidecars before opening SQLite. Never grant source writes to make extraction succeed.
- Drive roots, UNC/device paths, alternate streams and reparse-point components are rejected; discovered reparse children are skipped. Path checks do not eliminate filesystem rename races, so protect authorized directories from untrusted writes.
- Connectors expose validated tabular schemas and bounded selected snapshots, not arbitrary generated programs, uploaded plugins, protected-credential extraction, executable patching or memory scraping.
- SQL Server discovery parses declared local connection strings but never connects before exact server/database approval. Both Windows integrated authentication (bridge identity) and SQL logins are supported. Connections force encrypted transport with certificate validation and issue only verified metadata/mapped SELECTs in snapshot transactions. SELECT-only database permissions, trusted certificates and existing snapshot isolation are operator prerequisites; read-only application intent does not enforce permissions.
- SQL credentials remain in the existing protected host configuration and are reread locally after consent, not persisted in registrations or sent to the browser, container, model or logs. Protected configuration is not decrypted. Changed targets fail before connecting and any new database scope requires approval.
- Source failures preserve observation history while marking registration/input status explicitly; old results are not new analysis.
- Resolve clears/rebuilds only Companion connector state and retries checks using
  existing grants. It never grants access, guesses ambiguous sources, changes
  external configuration/records/ACLs/database settings, or installs dependencies.
  Exact read scopes remain in the approval flow. Listed external repairs are
  manual owner actions, not executable commands or grants to modify sources.
  Resolution reports/logs persist with registration state and are cleared on
  subsequent discovery/validation; credentials are not included.

## Network and credentials

- The bridge binds one numeric private/loopback origin, restricted by deployment to the detected Docker gateway. Bearer authentication uses fixed-time hashes.
- The integrated companion/API require no administrator key or sign-in. Anyone who can reach the endpoint can read authorized data, register applications and approve discovery scopes. Keep it private and trust the local users/processes that can reach it.
- Integrated APIs reject foreign/opaque `Origin` headers and cross-site browser fetches. This prevents ordinary cross-site browser actions, not access by local programs or other users. It is not an authentication mechanism.
- No host/LAN port or source database directory is published/mounted. The browser accesses the private container origin; recreating a container may change it.
- The independent `.data-key` remains outside image layers and authenticates the host bridge. The integrated scripts no longer create, load or pass `.admin-key`; an existing unused file may remain after upgrade. New state directories restrict access to current user/SYSTEM; existing custom ACLs require operator review.
- The companion stores no credentials and clears its previous tab-stored key on load. Untrusted application/model text uses text rendering; the page applies a restrictive content security policy.
- Docker administrators can inspect runtime environment keys/data. A private Docker network is not isolation from other privileged local users/containers.
- Scripts do not elevate, enable features, change firewall settings or alter persistent execution policy. Organization-enforced controls must be respected.
- The older non-integrated dashboard/service mode retains its separate key authentication; removing it is not required to use the local companion.

## Model boundary

Foundry loads baked CPU assets inside the ARM64 container; no host/cloud inference endpoint or automatic mock fallback is used. Initial approved downloads need internet. Nonessential ONNX telemetry is disabled; a separate network-disabled smoke test verifies offline inference.

The integrated planner receives untrusted question text, schema names and the
current UTC date, not credentials or operational records. Its bounded JSON plan
is strictly validated against the authorized schema and a fixed operation set.
One correction attempt is allowed; failure produces an explicit error. The host
revalidates the plan before constructing quoted SELECTs. The model never executes
SQL/scripts, approves requests or changes operations. Deterministic execution
owns all result numbers. Structural validation is not proof of correct business
interpretation; users can inspect the displayed plan.

Model readiness and source connectivity are distinct. Registration remains available if model initialization fails; analysis requires the model to be ready. Generation failure is represented separately from calculated evidence.

Protect keys, databases and backups. Registration state is protected by host ACLs; this mode does not provide enterprise IAM, tenancy, encrypted recommendation history or automatic key rotation. Remote deployment requires separately reviewed authentication, TLS and network controls.
