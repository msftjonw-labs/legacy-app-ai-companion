# Architecture

```text
Independent Windows WinForms app -> own SQLite writes/calendar
Optional authorized host bridge -> bounded discovery/read-only extraction
                         |
                private Docker NAT network
                         |
ARM64 Server Core container / one process
  Companion webpage + key-free local registration/analysis API
  HTTP adapter -> normalization -> deterministic rules -> baked Foundry Phi CPU
```

The desktop has no AI reference, client, timer or listener. Its requested calendar/staffing/inventory feature upgrades are separate from AI deployment. Starting/stopping AI never patches the executable or operational schema.

Registration is controlled through the service API/page. A container cannot inspect arbitrary host files from a supplied host path: the optional external host bridge supplies that explicitly authorized access. Start/stop scripts own the bridge together with the container; it contains no model or polling worker.

Jobs and scopes persist outside the image. `AwaitingAuthorization` preserves work and requests exact read scope or supported Windows authorization. `NeedsInput` provides corrective source/executable selection. `Ready` means mapped records validated, not universal application compatibility or complete observation of unmapped entities.

Start explicitly permits executable metadata and two levels of supported associated configuration discovery. The webpage supplies only the executable path. Metadata/configuration files read and exact operational file paths or SQL Server database scopes appear in one approval popup. Only Authorize all permits operational reads; adjacent exports are not read as configuration. Ambiguous sources require correction rather than speculative grants. SQLite/SQL Server schemas and supported JSON exports generate reviewed restaurant templates. Extraction reads selected mapped collections/columns consistently, not unrelated tables. SQLite uses read-only mode, private cache, no pooling, `query_only` and `trusted_schema=OFF`.

SQL Server connects from the host bridge, using its Windows identity or a locally
declared SQL login. No database connection occurs before exact server/database
approval. The bridge rechecks declared targets before each read and keeps
credentials out of registration state and transport. Encrypted connections and
one bounded SNAPSHOT transaction are used; trusted TLS, SELECT-only permissions
and database snapshot isolation must already be configured. No SQL Server engine,
permission changes or application-data writes are installed/performed.

Readiness reports model state independently. Model initialization failures leave registration available. Registration validation and explicit analysis read data; capabilities polling does not. Reads reconcile current changes/deletions, not every intermediate event.

Analysis resolves a bounded date range explicitly, evaluates ten business hours per day, and exposes dated daily ingredient demand separately. Pending requests are scenarios, never approvals. The model receives untrusted question text and qualitative finding codes/severities; calculated evidence owns numbers. No model output executes actions.

The container uses approved Server Core ARM64, `ContainerUser`, Hyper-V isolation, an 8 GiB limit and a baked CPU model with 4096-token limits. Nano ARM64 exists but lacks tested native dependencies. No host/cloud inference endpoint is used.

No host port is published. Browsers use the private container origin; the bridge binds one detected private host gateway. The bridge credential/state remain outside the image, and Docker administrators are trusted. The companion connects without a key; anyone who can reach its endpoint can use its APIs. Restart may change the browser origin.

Earlier native/AMD64 dashboard modes retain their separate publishers, polling and encrypted history. They are not this architecture; see [zero-code integration](zero-code-integration.md).
