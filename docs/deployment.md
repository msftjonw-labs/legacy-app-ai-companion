# Windows deployment

Follow the six-section [README](../README.md). Current mode uses an independent desktop, an optional authorized host-access bridge, and one ARM64 Server Core container containing the companion webpage, registration/analysis API, HTTP adapter, rules and baked Foundry Phi CPU.

Validated platform: Windows ARM64 build 26300, local ARM64 Windows-capable Moby, Hyper-V, `servercore:ltsc2025-arm64`, Foundry SDK 2.5.0 and `Phi-4-mini-instruct-generic-cpu:5`. This does not establish support on every Windows system or standard Docker Desktop.

ARM64 Nano exists, but tested graphics/imaging/WinML dependencies were absent. Approved Server Core passed real inference; neither AMD64 nor a host model substitutes for this container.

## Build and permissions

- `install-integrated.ps1` publishes only the self-contained service and optional bridge. It never builds or installs a legacy application and requires no restaurant checkout.
- The Microsoft ARM64 VC installer signature is verified; installation occurs only inside the image.
- Initial model acquisition uses a container-local cache. `-ModelPath` accepts existing official CPU v5 assets. Both context and generation limits are 4096; runtime is explicitly 8 GiB.
- Keys/state remain outside the image context. New state directories restrict access to current user/SYSTEM; existing custom permissions are not silently changed.
- Scripts use a local named-pipe Docker daemon and never elevate, enable features or change persistent execution policy. Installation requires administrator permission to add the CLI directory to all-users system PATH and checks this before building. If execution is blocked, obtain explicit authorization; organization-enforced policy still applies.
- Source permissions are requested by registration. Windows ACL/database authorization requires an authorized person, not a fake webpage elevation.

## Preparation and lifecycle

Legacy applications own their installation and data directories, outside LegacyAI.
The separately distributed restaurant sample's preparation creates its own
`restaurant-calendar.db`, seeds only absent data, writes an executable-adjacent
`restaurant-data.json` reference, and creates its **Launch Restaurant** shortcut
with only `--db`. None of these files is installed or owned by LegacyAI.
The app starts no listener/client and needs no AI configuration.

After installation, open a new terminal anywhere and use `legacyai start`, `legacyai stop`, and `legacyai restart`. Installation automatically adds the project directory to all-users system PATH, preserving existing entries and environment-variable references and avoiding duplicate entries. Existing deployments can run `scripts\install-cli.ps1` from administrator PowerShell without rebuilding. Keep the directory trusted and accessible to intended users. From the project folder, `.\legacyai start` also works without PATH.

The `.cmd` launcher invokes the lifecycle CLI with process-only RemoteSigned; running commands does not elevate or change persistent policy. Organization policy still applies.

Start detects the private Docker gateway, launches the authenticated bridge on port 5091 (configurable), then starts the owned container. The bridge PID/start-time/assembly identity is recorded; only that process may be stopped. The CLI waits for the model and registration API, then opens the companion with the Windows default browser. A repeated start checks the existing service without recreating it; an unreachable bridge is an explicit error, not a successful launch.

Windows NAT here rejects host-IP-specific publication. No host port is published; the browser uses the private container address on port 8080. Start saves it in protected `.ai-endpoint` and prints the URL. CLI restart automatically opens the new URL after recreation.

Registration/source/model status are distinct. Model readiness does not prove source access. Registration validation and explicit analysis read data; capabilities polling does not.

Stop validates the ownership label and stops container plus recorded bridge. It never stops the desktop or unrelated processes/containers. CLI stop is repeatable, including when no container exists; restart recreates the service from the current image. The lower-level start script still refuses to replace a running container. The bridge credential, registrations, granted scopes and restaurant data survive recreation. CLI start/restart do not rebuild images; source-only UI changes need a separately approved image rebuild.

## Validation

`test.ps1 -Mode managed` runs four console runners, not `dotnet test`. `test-integrated.ps1 -RegistrationId ...` uses an already explicitly authorized registration and verifies real local Phi, natural-language range resolution and quantities against current source data.

`-ExerciseOutage -DisposableLegacyDatabase ... -LegacyApplicationPath ...` accepts an explicitly supplied external restaurant executable, stops the container and bridge, runs standalone CRUD/integrity verification, checks unchanged desktop assembly bytes, recreates the service and checks persistent registration/model readiness. Use only disposable data. Managed integration tests create SQLite fixtures directly; they have no restaurant project dependency.

The separate `docker run --rm --network none ... --verify-embedded-model` smoke test performs real baked inference without networking. It does not prove the registered data connection works without its private network.

Older native/AMD64 dashboard scripts retain their own publishers, polling and deployment assertions. They do not package Foundry inside their containers and are not this mode.
