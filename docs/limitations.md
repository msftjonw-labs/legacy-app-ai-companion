# Limitations

- A Windows ARM64 container engine and Hyper-V are prerequisites, not universally available on Windows devices. Standard Docker Desktop is not assumed.
- Nano ARM64 exists but lacks tested Foundry dependencies. This working image uses approved Server Core ARM64.
- Inference is CPU-based, with visible latency, an 8 GiB container and 4096-token limits. Initial acquisition/build needs internet and substantial disk; GPU/NPU passthrough is not claimed.
- The sample received requested operational feature upgrades. AI deployment itself does not modify its executable/schema; the app has no AI client/listener/dependency and remains operational during outages.
- A host path is not accessible inside a container automatically. The optional authorized host bridge is required for this registration workflow and is managed with the AI lifecycle.
- Automatic registration covers scoped SQLite/SQL Server/JSON sources and reviewed restaurant mappings. SQL Server uses locally declared Windows/SQL login authentication, trusted TLS, SELECT permissions, and existing snapshot isolation. It cannot infer arbitrary vendor formats, decrypt protected credentials or establish another industry's semantics. Other domains need reviewed readers/mappings/rules.
- Permissions are resumable states, not bypassed safeguards. An authorized person must resolve actual Windows/database access; ambiguous sources/executables need selection, and unsupported surfaces need an export/connector.
- Model readiness is not source connectivity, nor proof the identified executable is currently running. Last successful read and resolved dates distinguish data connection from application/UI integration.
- Results are snapshots, not continuous monitoring. Registration validation and explicit analysis read records; no periodic operational polling or guaranteed notifications is supplied.
- Natural questions support documented date phrases/ISO dates and topic filtering, not arbitrary semantic date interpretation or scheduling optimization. The companion defaults to the current week when a question has no recognized dates; API clients can still supply explicit fallback dates.
- Pending requests are scenarios, not approvals. Employee names identify workers; no immutable employee master or multi-user conflict resolution exists. Overlapping shift records are counted separately.
- Capacity counts guests against seats, not assigned tables; exact double-booked tables cannot be inferred.
- Daily inventory counts each booking once using ingredient units-per-cover, independent of menu labels. Hourly inventory is potential demand; neither is a full recipe, purchasing or stock-reservation system.
- Only four weeks are seeded. Later dates remain navigable/plannable, but missing future stock is explicitly unknown.
- The private host/daemon are trusted; Docker admins can inspect keys/data. No enterprise IAM, tenancy, HA, automated writes/approvals or durable recommendation history exists in this mode.
- Analysis permits one in-flight operation and reports contention/timeouts explicitly. Model failures do not become fabricated success.
- Container recreation can change the browser origin; reopen the printed/current endpoint. The desktop needs no restart or endpoint update.

See [validation](validation.md) and [security](security.md).
