# LegacyAI

An optional, purely local AI companion for independently installed Windows applications, with reviewed restaurant connectors and rules.

**Stopping the complete AI lifecycle leaves the desktop app operational.** There is no AI button, AI dependency, or data listener in the desktop app.

Run commands from this folder (`LegacyAI.slnx`). Use only scripts permitted by your organization; request authorization if Windows blocks execution. No script elevates or changes persistent execution policy.

This folder is a standalone repository boundary: service, model integration,
host bridge, webpage, CLI, build scripts, configuration examples and tests are
contained here. No restaurant source, executable or operational database is
required to build or install LegacyAI. The sample restaurant is a separate
installation; register its external executable/database paths only with consent.
The `.gitignore` excludes local credentials/state, model/build outputs and
databases. Docker images, model weights and the Windows/.NET/Docker prerequisites
are acquired during installation, not committed to GitHub.

## 1. What is the service?

```text
Windows host
  Restaurant Back Office desktop app -> its own SQLite database
  Optional authorized host-access bridge -> scoped, read-only discovery/extraction
                         |
                private Docker network
                         |
One Windows ARM64 container
  Registration API + companion webpage
  HTTP adapter -> normalization -> deterministic restaurant rules
                               -> baked Microsoft Foundry Local Phi-4-mini CPU
```

The adapter and model share one process/container. Start/stop scripts also manage the optional host-access bridge: a container cannot discover arbitrary host executable/database paths without a permitted host mechanism. The bridge is not part of the legacy app, has no inference engine, and does not poll operational data.

Registration starts with an executable/install-directory path. After explicit permission, the service examines metadata and bounded associated configuration, follows supported data references, assembles reviewed connector templates/mappings, and validates actual records. Permission requirements preserve progress in `AwaitingAuthorization`; missing information uses `NeedsInput`, not fabricated success.

**The working base is `mcr.microsoft.com/windows/servercore:ltsc2025-arm64`.** ARM64 Nano Server exists, but the tested Foundry runtime requires Windows APIs absent from Nano. Approved Server Core runs actual local CPU inference. This mode uses no host Foundry daemon or cloud model.

## 2. Prerequisites

- Windows ARM64 build 26100 or newer, working Hyper-V isolation, and permission to use containers.
- A local named-pipe **Windows ARM64-capable Docker/Moby engine**. Standard Docker Desktop support is not assumed.
- ARM64 .NET 10 SDK for building; published desktop, bridge, and container executables are self-contained.
- Memory for an **8 GiB** container plus desktop operations; tens of GB of disk for Windows images, weights and cache.
- Internet for initial approved package/base-image/Microsoft runtime/model downloads. Cached official model assets avoid another model download; inference itself can run offline.
- An operator-owned protected state directory, browser, and explicitly authorized read access to the application/data.

```powershell
docker info --format '{{.OSType}}/{{.Architecture}}'
# Required: windows/arm64
dotnet --list-sdks
```

See [deployment constraints](docs/deployment.md).

## 3. Prepare an independently installed application

Install and launch the legacy application using its own installer and data
directory, outside this repository. LegacyAI installation never publishes,
seeds, launches or modifies that application.

The separately distributed Restaurant Back Office sample has its own source,
solution, installer, shortcut, executable and database. Its installer prepares
four weeks of demonstration data only for an absent database. The app continues
to run without LegacyAI.

A supported external application may have an executable-adjacent JSON reference
such as `{"databasePath":"C:\\RestaurantDemo\\restaurant.db"}`. This is a
discoverable configuration reference, not AI integration inside the executable.
Registration asks for both installation-directory and referenced-source consent.
The existing restaurant sample's own preparation script manages its sidecar.

## 4. Launch the Windows-container local inference service

Installation publishes `win-arm64` code, installs the signature-verified official ARM64 VC runtime **inside the image only**, and bakes `Phi-4-mini-instruct-generic-cpu:5` using Microsoft Foundry Local SDK 2.5.0. Model/context limits are 4096 tokens; weights are unchanged.

```powershell
.\scripts\install-integrated.ps1
.\legacyai start
```

Installation automatically adds the `LegacyAI` directory to **all-users system PATH**. Run installation from an administrator PowerShell; it checks permission before building and never silently falls back to user PATH. After installation, open a new terminal anywhere and use `legacyai start`, `legacyai stop` or `legacyai restart`. From the project folder, `.\legacyai start` also works without PATH.

For an existing installation, run `.\scripts\install-cli.ps1` once from an administrator PowerShell to add PATH without rebuilding the image. Reopen your terminal application (or VS Code) if it still has the old environment. The entry is idempotent and preserves existing PATH entries and environment-variable references. All users who need the CLI must have access to the project directory; keep that directory trusted because it is on system PATH.

Start launches the authorized host bridge on the detected private Docker gateway, then one Hyper-V-isolated, 8 GiB, `ContainerUser` container. It waits for the model and registration API, saves the private URL in `.state\integrated\.ai-endpoint`, and **automatically opens the companion in your default browser**. Starting an already-running service verifies readiness and opens the browser without recreating the container. **No host/LAN port is published.**

The launcher uses `RemoteSigned` only for its child PowerShell process; it never changes persistent execution policy or elevates. Organization-enforced policy still applies. Docker and the previously built image/host bridge must be available; start does not install dependencies or rebuild images.

The companion connects automatically: **no administrator key or sign-in is required**. Anyone who can reach this private endpoint can use analysis and registration, including approving discovery scopes, so do not expose it on a shared/untrusted network. Cross-site browser requests are rejected, but this is not user authentication. The separate `.data-key` still authenticates the host bridge and remains outside image layers; it is never entered into the webpage.

Stop the container, adapter, model and bridge together:

```powershell
.\legacyai stop
.\legacyai restart
```

Stop is safe to repeat. Restart stops the AI lifecycle, recreates it from the current image, waits for readiness and opens the new URL automatically. Registrations, granted scopes and the bridge credential persist; external application data is untouched. Neither operation changes or stops the desktop app. Lower-level scripts remain available for custom deployment settings.

To reuse official cached CPU v5 assets:

```powershell
.\scripts\install-integrated.ps1 -Dotnet $dotnet -ModelPath C:\ApprovedPhiCpu\v5
```

## 5. Integrate the sample through registration

1. Open the companion webpage; it automatically connects to the local service.
2. Enter the external application's executable path (for the restaurant sample, `RestaurantLegacyApp.exe` printed by its own preparation script).
3. Click **Start** to permit bounded read-only executable metadata and supported configuration discovery within the application directory (at most two levels). No data-path field is required. Supported discovery configuration names are `restaurant-data.json`, `source.json` and `*.config.json`; other JSON files are source candidates, not read as configuration.
4. Review the popup: it lists metadata/configuration files already read under Start's discovery consent and the exact operational files requiring authorization. Click **Authorize all** once. SQLite lists the database plus exact `-wal`/`-shm` sidecar paths if present now or created later. Directory discovery consent does not permit operational record reads, even for sources in that directory. **Not now** or Escape leaves data access pending. Windows permissions must still allow the approved reads.
5. The service reads authorized sources in the background, builds a reviewed read-only connector, and validates normalized records. Ready applications appear in **Registered application**, with **Refresh** beside the dropdown to reload saved status without repeating discovery or analysis. Duplicate registrations are rejected, including case/path-normalization variants. Registration status is shown after **Start**, **Validate** or **Refresh**. **Not now** or Escape closes the approval popup without granting access; **Review read-only access** reopens it. **Logs** shows the latest 100 discovery, authorization, validation and source-read operations per registration, technical details, and alternative-source recovery; operational record contents are not logged. **Validate** repeats discovery/validation without restarting the service. **Remove** opens a popup listing every registration with **All** first; selecting a target and confirming clears its scopes and logs without deleting application files or operational data. **Cancel** leaves registrations unchanged.
6. Under **Ask a question**, select the ready **Registered application**, enter **Ask your question**, and click **Submit**. **Answer** is hidden until a valid question is submitted; editing the question or changing applications hides the previous answer. There are no service controls, calendar inputs or inventory tab.

If Windows denies access, the saved job requests supported Windows authorization; an authorized administrator must arrange access, then click **Validate**. A webpage cannot grant Windows ACLs or bypass authentication. Declining leaves the job pending. Alternative source selection in **Logs** preserves the registration ID. Ambiguous sources require selection in **Logs**; unsupported formats require a vendor export or reviewed connector. The webpage requires an executable path rather than asking users to select an application again during discovery; directory-based registration remains available through the API.

**Executable path alone is not a guarantee of registration.** Automatic discovery currently supports scoped SQLite and JSON operational exports plus reviewed restaurant mappings. Other domains need their own supported readers, mappings, semantics and rules; arbitrary generated code, memory scraping, credential extraction, executable patching and universal UI injection are not used.

The app itself does not call AI. Its data is connected to the companion, which reports freshness and availability explicitly. Registration validation and explicit analysis read data; capabilities polling does not.

## 6. End-to-end user experience

**Without AI:** employees keep entering reservations, editing inventory and managing schedules/requests. The desktop's calendar calculations still work. No companion analysis or Phi explanation is available; the app does not dim controls or wait for the service.

**With AI:** employees keep the same desktop workflow and open the separate companion for questions such as:

- "What staffing, reservation and inventory risks are there next four weeks?"
- "Which shifts next week need more servers?"
- "What ingredients are short tomorrow?"

The webpage shows the resolved dates, observation/generation timestamps, booking/guest totals, critical hourly risks, pending-request scenarios, and **daily** ingredient quantities. Daily stock demand counts each booking once, even if it occupies multiple hours. Hourly stock checks are potential-demand checks, not cumulative daily consumption.

Supported date phrases are today, tomorrow, this/current week, next week, next four weeks, next month, and one/two `YYYY-MM-DD` dates. Specify dates in the question; without a recognized date phrase, analysis defaults to the current week rather than guessing. Analysis is bounded to the current week plus 26 future weeks. The desktop retains its own calendar navigation. Generalized webpage fields do not expand the currently supported connector profiles or domain rules.

Phi provides a short qualitative explanation; authoritative numbers remain in calculated evidence. All approvals, bookings, inventory and scheduling edits remain manual. Seat-capacity conflicts are detected, not exact table double-bookings, because the sample has no table assignments.

Stop AI: desktop CRUD continues unchanged; companion requests fail explicitly and old results are only snapshots. Restart: reopen the current private URL and analyze again to read current edits/deletions.

### Validation

```powershell
.\scripts\test.ps1 -Mode managed
# Complete registration permissions first; tests never grant them automatically.
.\scripts\test-integrated.ps1 -RegistrationId YOUR_REGISTRATION_ID
.\scripts\test-integrated.ps1 -RegistrationId YOUR_REGISTRATION_ID -ExerciseOutage `
    -DisposableLegacyDatabase C:\RestaurantDemo\disposable-outage.db `
    -LegacyApplicationPath C:\RestaurantDemo\RestaurantLegacyApp.exe
docker run --rm --isolation hyperv --memory 8g --network none `
    legacyai-integrated:arm64 --verify-embedded-model
```

See [validation](docs/validation.md), [security](docs/security.md), [restaurant semantics](docs/restaurant.md) and [limitations](docs/limitations.md). Earlier native/AMD64 dashboard modes remain separate alternatives, not this deployment.

### Standalone GitHub repository

Initialize Git in this folder, not in the parent workspace or restaurant folder:

```powershell
git init
git add .
git status --short
```

Review staged files before committing. Only this repository's source,
documentation, examples, scripts and tests belong in Git; `.state`, `.deploy`,
credentials, model weights and operational databases must remain excluded.
The normal solution build and managed tests need no sibling restaurant checkout.
Optional real outage testing accepts an explicitly supplied external application
path; it is not a build or installation prerequisite.
