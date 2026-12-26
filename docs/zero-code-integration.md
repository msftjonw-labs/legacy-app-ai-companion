# Zero-code companion versus optional UI integration

The earlier companion dashboard mode can read an existing authorized surface without changing an application's source, binaries, UI, schema or business logic. It does not mean zero authorization, zero deployment effort, universal application support, or advice inside the application's window.

The revised ARM64 deployment also uses a companion webpage, not an in-app AI connector. Its optional host bridge supports permission-aware discovery from an executable/install path and read-only SQLite/JSON restaurant registration. The sample's requested operational feature upgrades are not AI integration changes. Closed apps need an authorized supported data surface, not UI injection. See the [current architecture](architecture.md) and [registration workflow](../README.md).

## Integration checklist

1. Obtain data-owner authorization and identify an existing readable surface: SQLite, CSV/JSON export, or read-only HTTP endpoint.
2. Select dedicated state and publication directories. Keep live source data outside both; mount only snapshots, never the application's database directory.
3. Have the operator verify existing filesystem and container identity permissions. Scripts neither elevate nor grant source access.
4. For SQLite, optionally run the host publisher using the application's supported SQLite online backup mechanism. Do not copy a live `.db` without its transaction context.
5. In the separate dashboard, authorize the precise source, test access, inspect schema, review canonical mappings, choose timezone and polling, preview records, and explicitly enable analysis.
6. Use mock explanations first. Separately authorize any real inference endpoint and assess privacy implications.
7. Check recommendations against actual application values. Stop LegacyAI and prove application CRUD still works.

## Unsupported surfaces

No automatic process discovery, memory reading, screen scraping, binary patching, transaction interception, credential extraction, arbitrary SQL execution, or unrestricted plugin uploads are provided. An encrypted/proprietary database without an authorized supported export/API is unsupported. Request a vendor-supported read surface or build a reviewed adapter; do not weaken the application's protections.

The host publisher may require SQLite access to existing WAL/SHM artifacts under the database's journal configuration. It never grants itself that access or changes source permissions. If authorized backup cannot open the source safely, use a vendor-provided export/backup path instead. Filesystem ACLs alone cannot guarantee a malicious privileged host process will not modify data; the read-only design is a bounded application/container control.

File exports must be complete and preferably atomically replaced by their producer. HTTP integration is GET-only against explicitly permitted origins; do not point it at endpoints whose GET operations have side effects. Existing credentials and pagination mappings may be necessary.
