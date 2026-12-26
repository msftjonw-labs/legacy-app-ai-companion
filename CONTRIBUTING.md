# Contributing

Use the .NET 10 SDK. Restore/build `LegacyAI.slnx`, then execute the four console runners with `dotnet run --project`: `tests\unit\LegacyAI.UnitTests.csproj`, `src\LegacyAI.Adapters.File\Checks\LegacyAI.AdapterChecks.csproj`, `tests\integration\LegacyAI.IntegrationTests.csproj`, and `tests\resilience\LegacyAI.ResilienceTests.csproj`. Exact commands are in README; `scripts\test.ps1 -Mode managed` orchestrates them. Do not substitute `dotnet test`, which does not execute these console runners. All required projects live inside this repository. Restaurant application source, builds, CRUD tests and operational databases belong to its separate repository, never to LegacyAI. Managed integration tests use temporary SQLite fixtures, not the restaurant assembly.

Keep changes focused and add tests for introduced behavior. Report actual OS/architecture, SDK, Docker mode/isolation, commands and results. Do not label cross-builds, mocked transports, or parser checks as real Windows container verification. A supported AMD64 Windows host is needed for container acceptance.

Adapters must implement the versioned contracts, require explicit authorized paths/origins, remain read-only, bound resource consumption and expose actionable errors. Include mapping examples and tests for malformed data, access denial, change/deletion detection and recovery. No arbitrary plugin uploads, source triggers, schema changes or hidden external calls. See [adapter-development.md](docs/adapter-development.md).

Keep deterministic rules separate from model explanations. Preserve mock/offline mode and failure isolation. Update directly related documentation and limitations. Do not commit credentials, production databases, personal records, build outputs or persisted service state.

For a suspected security issue, avoid publishing secrets or sensitive source records. Contact repository maintainers privately using their published contact channel; if none exists, open a minimal issue requesting a private channel without disclosing exploit details.
