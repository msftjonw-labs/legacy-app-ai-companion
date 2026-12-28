# Legacy App AI Companion

## What is it?

Legacy App AI Companion is a generalized local inference service designed to
connect to existing Windows applications, read authorized data, and answer
questions about their operations. It runs separately from the application:
stopping the companion does not stop or change the legacy app.

## Recommended resources

Legacy App AI Companion's ARM64 deployment uses Microsoft's **Phi-4-mini-instruct**
model through **Microsoft Foundry Local**, with the exact CPU variant
`Phi-4-mini-instruct-generic-cpu:5`. Inference runs locally on the CPU; GPU or NPU
acceleration is not required. The x64 path configures inference separately.

**Recommended starting resources for the service with the Phi CPU model:**

- **Service allocation:** 4 logical CPUs (vCPUs) and an 8 GiB RAM limit.
- **Host:** at least 8 logical CPUs and 16 GiB RAM, leaving resources for Windows
  and the legacy app. Large applications may need more.
- **Disk:** reserve at least **30 GiB of free space** for the checkout, Windows
  container images, build caches, and Phi model assets. Keep additional space
  for application data and snapshots; custom models may require more.

These are sizing recommendations, not a benchmarked optimum. The ARM64 launcher
already enforces the 8 GiB RAM limit but does not set a CPU limit. On x64, account
for the separately configured inference process as well.

Allow disk space for Windows images and models. Initial downloads require
internet access; embedded inference can subsequently run offline.

## Installation

There are two ways to build the service: **ARM64** and **x64**. Choose the path
matching your Windows system below. Both need Git, a browser, permission to run
the approved installation scripts, protected local state, and authorized access
to application data. Use a local Windows container engine, not Linux containers
or a remote Docker daemon. See [deployment details](docs/deployment.md).

### With an AI assistant

Paste this prompt into VS Code Chat or another AI chat with local terminal and
file access:

```text
Build and launch Legacy App AI Companion from
https://github.com/msftjonw-labs/legacy-app-ai-companion.
Use my existing checkout if available; otherwise clone it into a trusted local
directory. Read its README and deployment documentation first. Detect Windows
architecture, verify prerequisites, and use the matching existing deployment.

For ARM64, use scripts\install-integrated.ps1, reuse approved cached model
assets if available, and run legacyai start. For x64, use scripts\install.ps1
and scripts\start.ps1, following the deployment documentation for configuration
and lifecycle commands.

Ask for necessary installation permissions and missing configuration. Do not
bypass Windows protections, expose the service to an untrusted network, upload
application data, or modify/install/seed my legacy applications. Keep secrets,
models, operational databases, and generated output out of Git.

Run the relevant existing tests, verify service and model readiness, and give
me the working browser URL and the correct lifecycle commands for my deployment.
Do not report success unless verified; explain any blockers.
```

### Manual installation

Expand the section for your architecture. If script execution or required Windows
features are blocked, obtain administrator/organization approval; these commands
do not bypass protections or enable features automatically.

<details>
<summary><strong>ARM64</strong></summary>

1. Prepare Windows build **26100 or newer**, the **ARM64 .NET 10 SDK**, and a
   local **Windows ARM64-capable Docker/Moby engine** with Hyper-V isolation.
   Standard Docker Desktop ARM64 support is not assumed. Make sure `git`,
   `dotnet`, and `docker` are available in PowerShell.
2. Open an authorized administrator PowerShell. Clone the repository, or use
   your existing trusted checkout:

   ```powershell
   git clone https://github.com/msftjonw-labs/legacy-app-ai-companion.git
   Set-Location .\legacy-app-ai-companion
   dotnet --list-sdks
   docker info --format '{{.OSType}}/{{.Architecture}}'
   ```

   Docker must report `windows/arm64`.
3. Build and install the service, host bridge, embedded Foundry Local Phi CPU
   model, and CLI:

   ```powershell
   .\scripts\install-integrated.ps1
   ```

   Initial installation downloads Windows images, runtime components, and model
   assets. To reuse existing official Phi CPU v5 assets, supply
   `-ModelPath 'C:\YourModelDirectory'` instead. Installation adds the repository
   directory to system PATH; keep that directory trusted.
4. Open a new terminal and launch:

```powershell
legacyai start
```

   Start waits for service/model readiness and opens the registration webpage
   at its private container URL. From the checkout, `.\legacyai start` also works
   without opening a new terminal.
5. Follow **Register a legacy app and ask questions** below. No legacy application
   is installed or modified by this installation.

</details>

<details>
<summary><strong>x64</strong></summary>

1. Prepare Windows build **20348 or newer**, the **x64 .NET 10 SDK**, and a local
   **Windows x64 container engine** with Hyper-V isolation. Make sure `git`,
   `dotnet`, and `docker` are available in an authorized PowerShell.
2. Clone the repository, or use your existing trusted checkout:

   ```powershell
   git clone https://github.com/msftjonw-labs/legacy-app-ai-companion.git
   Set-Location .\legacy-app-ai-companion
   dotnet --list-sdks
   docker info --format '{{.OSType}}/{{.Architecture}}'
   ```

   Docker must report `windows/amd64` (or `windows/x86_64`).
3. Choose protected, separate, non-nested state and published-snapshot directories
   **outside the checkout**. Replace these examples as appropriate:

   ```powershell
   $state = 'C:\LegacyAI\state'
   $published = 'C:\LegacyAI\published'
   .\scripts\install.ps1 -StatePath $state -Isolation hyperv
   ```

   The installer builds the Windows image and host SQLite snapshot publisher.
   Have an authorized administrator verify directory access for the operator
   and container; do not broaden permissions on the operational database.
4. Create a random administrator key locally. Do not paste it into chat or Git:

   ```powershell
   $bytes = New-Object byte[] 32
   $random = [System.Security.Cryptography.RandomNumberGenerator]::Create()
   try { $random.GetBytes($bytes) } finally { $random.Dispose() }
   $env:LEGACYAI_ADMIN_KEY = [Convert]::ToBase64String($bytes)
   ```

5. Start with an explicitly authorized SQLite database. Replace the source path;
   keep it outside both deployment directories:

   ```powershell
   .\scripts\start.ps1 `
     -StatePath $state `
     -PublishedPath $published `
     -SourceDatabase 'C:\YourApp\data.db' `
     -AdminKey $env:LEGACYAI_ADMIN_KEY `
     -Isolation hyperv
   ```

   This publishes consistent snapshots and mounts only published output
   read-only. Alternatively, omit `-SourceDatabase` if an authorized
   `published.db` already exists in the published directory.
6. Open `http://127.0.0.1:8080`, enter the generated key in **Administrator key**,
   and click **Connect**. Under **Authorized setup**, select the SQLite adapter
   and `C:\sources\published.db`; inspect mappings, preview records, confirm the
   timezone and rules, and save the enabled source.
7. Configure inference separately under **Choose optional inference**. The x64
   image does not include the embedded model. A real model must already be
   downloaded, loaded, and reachable at an authorized loopback endpoint **inside
   the service container**; host loopback is not container loopback. The explicitly
   labeled mock option can validate deterministic findings without a model,
   but is not AI inference. Check source status and evidence in **Weekly dashboard**.

This path uses its own dashboard and lifecycle scripts, not the ARM64
executable-registration webpage or `legacyai` CLI. Installation does not install
or modify the legacy application.

</details>

## Manage the companion

The integrated ARM64 deployment uses three commands:

```text
legacyai start
legacyai stop
legacyai restart
```

Start waits for readiness and opens the webpage. Stop shuts down the companion,
model, and host bridge, leaving the legacy app running. Restart preserves
registrations and recreates the service from the installed image; it does not
rebuild code changes. The x64 deployment uses its separate lifecycle scripts.

---

## Register a legacy app and ask questions

1. Enter **only the application's executable path**.
2. Click **Start**. This permits bounded, read-only metadata and supported
   configuration discovery within its directory, at most two levels deep.
3. Review the popup. It lists metadata/configuration files already read and
   the operational files or SQL Server database requiring authorization, including
   exact SQLite sidecar paths. Click **Authorize all** once, or **Not now** / Escape to decline.
   Operational records are not read before approval.
4. When the app is ready, select it under **Registered application**, enter
   your question, and click **Submit**.

The companion reads current authorized data, interprets the inquiry within its
supported capabilities, calculates evidence, and returns an explanation.
For example: "What staffing and inventory risks are there next week?"

**Controls**

- **Logs:** review discovery, authorization, validation, and source-read history.
- **Validate:** retry discovery and validation; it does not restart the service.
- **Refresh:** beside the application dropdown; reload saved registration status.
- **Remove:** choose an application or **All** in a popup to remove registration
  state, approvals, and logs, without deleting application files or data.

Duplicate registrations are rejected. **Review read-only access** reopens pending
approvals. Ambiguous or unsupported sources need corrective input in Logs.

## Limitations and safety

- Automatic registration supports **SQLite, SQL Server, and JSON operational
  exports**, with reviewed restaurant mappings and rules. Other apps and domains
  need additional connector and analysis support.
- SQL Server supports Windows integrated authentication and locally declared SQL
  logins. It requires SELECT permissions, trusted TLS, and existing snapshot
  isolation. See [SQL Server setup](docs/adapters.md#sql-server).
- Next connector priorities are ODBC, Access, CSV/Excel/XML exports, and additional
  read-only vendor APIs; each needs validated mappings and analysis semantics.
- Discovery recognizes `restaurant-data.json`, `source.json`, `appsettings.json`, and
  `*.config.json`, plus SQL Server connection strings in the executable's
  `.config` file. Finding an executable does not guarantee a usable data source.
- Results are on-demand snapshots, not continuous monitoring or guaranteed alerts.
- The model explains findings; calculated evidence is authoritative. Questions
  and date interpretation are limited to documented capabilities.
- There are no automatic edits, approvals, or scheduling changes in the legacy app.
- Web consent cannot bypass Windows or database permissions.
- The integrated webpage has no sign-in. Keep its endpoint private and trusted.
  The host bridge uses a separate credential that must not be entered into chat.

See [limitations](docs/limitations.md), [security](docs/security.md), and
[restaurant analysis semantics](docs/restaurant.md).

## Validation and repository hygiene

Run the existing managed checks from the repository:

```powershell
.\scripts\test.ps1 -Mode managed
```

For a running integrated deployment, first approve a registration, then run:

```powershell
.\scripts\test-integrated.ps1 -RegistrationId YOUR_REGISTRATION_ID
```

Tests do not grant application access automatically. Keep credentials,
operational databases, model weights, and generated/build outputs out of Git;
local state and deployment artifacts are excluded by `.gitignore`.
See [validation details](docs/validation.md).
