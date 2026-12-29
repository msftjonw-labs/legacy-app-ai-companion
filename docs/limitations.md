# Limitations

- A Windows ARM64 container engine and Hyper-V are prerequisites, not universally available on Windows devices. Standard Docker Desktop is not assumed.
- Nano ARM64 exists but lacks tested Foundry dependencies. This working image uses approved Server Core ARM64.
- Inference is CPU-based, with visible latency, an 8 GiB container and 4096-token limits. Initial acquisition/build needs internet and substantial disk; GPU/NPU passthrough is not claimed.
- The sample received requested operational feature upgrades. AI deployment itself does not modify its executable/schema; the app has no AI client/listener/dependency and remains operational during outages.
- A host path is not accessible inside a container automatically. The optional authorized host bridge is required for this registration workflow and is managed with the AI lifecycle.
- Automatic registration covers scoped SQLite/SQL Server/JSON tabular sources without application-specific profiles. SQL Server uses locally declared Windows/SQL login authentication, trusted TLS, SELECT permissions, and existing snapshot isolation. Unsupported storage needs a connector; protected credentials are not decrypted.
- Permissions are resumable states, not bypassed safeguards. An authorized person must resolve actual Windows/database access; ambiguous sources/executables need selection, and unsupported surfaces need an export/connector.
- Model readiness is not source connectivity, nor proof the identified executable is currently running. Registration validates discoverable schema; analysis reads selected fields. JSON schema discovery parses the bounded export but sends no operational records to the planner.
- Results are snapshots, not continuous monitoring. No periodic operational polling or guaranteed notifications is supplied.
- General analysis supports one collection, bounded filters, selected rows, aggregates, field products, grouping and sorting. Reads over 10,000 rows or 16 MiB fail; display limits do not truncate calculations.
- Schema names do not establish types, relationships or business meaning. Missing meanings require clarification; no units, currency, thresholds or causality are inferred. A structurally valid model plan may still misunderstand a question; review the displayed plan.
- Joins, forecasts, arbitrary SQL and inferred business rules are unsupported. Relative dates can require explicit ISO bounds. The separate dashboard retains its mapped restaurant semantics, described in [restaurant analysis](restaurant.md).
- The private host/daemon are trusted; Docker admins can inspect keys/data. No enterprise IAM, tenancy, HA, automated writes/approvals or durable recommendation history exists in this mode.
- Analysis permits one in-flight operation and reports contention/timeouts explicitly. Model failures do not become fabricated success.
- Container recreation can change the browser origin; reopen the printed/current endpoint. The desktop needs no restart or endpoint update.

See [general analysis](general-analysis.md), [validation](validation.md) and [security](security.md).
