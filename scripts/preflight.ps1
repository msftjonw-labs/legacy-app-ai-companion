param(
    [ValidateSet('auto', 'arm64', 'x64')]
    [string]$Mode = 'auto',
    [ValidateSet('text', 'json')]
    [string]$Output = 'text',
    [string]$StatePath,
    [string]$PublishedPath,
    [string]$SourceDatabase
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

function New-CheckResult {
    param(
        [string]$Id,
        [string]$Status,
        [string]$Message,
        [string]$Why,
        [string]$Fix = '',
        [string[]]$FixSteps = @(),
        [object[]]$References = @(),
        [bool]$AutoFixAvailable = $false
    )
    if ($FixSteps.Count -eq 0 -and $Fix) { $FixSteps = @($Fix) }
    [pscustomobject]@{
        id               = $Id
        status           = $Status
        severity         = if ($Status -eq 'fail') { 'error' } elseif ($Status -eq 'warn') { 'warning' } else { 'info' }
        message          = $Message
        why              = $Why
        fix              = $Fix
        fixSteps         = @($FixSteps)
        references       = @($References)
        autoFixAvailable = $AutoFixAvailable
    }
}

function Invoke-Check {
    param(
        [string]$Id,
        [string]$Why,
        [scriptblock]$Body,
        [string]$Fix = '',
        [string[]]$FixSteps = @(),
        [object[]]$References = @()
    )
    try {
        $result = & $Body
        if ($result -is [pscustomobject] -and $result.PSObject.Properties.Name -contains 'status') { return $result }
        return (New-CheckResult -Id $Id -Status 'pass' -Message $result -Why $Why -Fix $Fix -FixSteps $FixSteps -References $References)
    } catch {
        return (New-CheckResult -Id $Id -Status 'fail' -Message $_.Exception.Message -Why $Why -Fix $Fix -FixSteps $FixSteps -References $References)
    }
}

function Invoke-WarnCheck {
    param(
        [string]$Id,
        [string]$Why,
        [scriptblock]$Body,
        [string]$WarnMessage,
        [string]$Fix,
        [string[]]$FixSteps = @(),
        [object[]]$References = @()
    )
    try {
        $message = & $Body
        return (New-CheckResult -Id $Id -Status 'pass' -Message $message -Why $Why -Fix $Fix -FixSteps $FixSteps -References $References)
    } catch {
        return (New-CheckResult -Id $Id -Status 'warn' -Message $WarnMessage -Why $Why -Fix $Fix -FixSteps $FixSteps -References $References)
    }
}

function Resolve-TargetMode([string]$RequestedMode) {
    if ($RequestedMode -ne 'auto') { return $RequestedMode }
    if ([Environment]::OSVersion.Platform -ne [PlatformID]::Win32NT) { return 'arm64' }
    $arch = [System.Runtime.InteropServices.RuntimeInformation]::OSArchitecture.ToString()
    if ($arch -eq 'Arm64') { return 'arm64' }
    return 'x64'
}

function Get-FreeGiB {
    $drive = [IO.Path]::GetPathRoot((Get-Location).Path).TrimEnd('\').TrimEnd(':')
    $disk = Get-CimInstance Win32_LogicalDisk -Filter "DeviceID='${drive}:'"
    if (-not $disk) { throw "Cannot inspect free disk on ${drive}:" }
    return [math]::Round($disk.FreeSpace / 1GB, 2)
}

$targetMode = Resolve-TargetMode $Mode
$checks = New-Object System.Collections.Generic.List[object]

$checks.Add((Invoke-Check -Id 'os.windows' -Why 'Deployment scripts require Windows.' -Fix 'Run on Windows.' -Body {
    if ([Environment]::OSVersion.Platform -ne [PlatformID]::Win32NT) { throw 'Windows is required.' }
    'Windows detected.'
}))

$checks.Add((Invoke-Check -Id 'dotnet.sdk.10' -Why '.NET SDK 10 is required for build/publish.' -Fix 'Install .NET 10 SDK.' -FixSteps @(
    'Open the .NET download page and install the .NET 10 SDK for Windows (match your CPU architecture).',
    'Close and reopen PowerShell so PATH updates are loaded.',
    'Run dotnet --list-sdks and confirm at least one 10.0.x entry appears.'
) -References @(
    @{ title = '.NET SDK downloads'; url = 'https://dotnet.microsoft.com/en-us/download/dotnet/10.0' },
    @{ title = '.NET installation guide for Windows'; url = 'https://learn.microsoft.com/dotnet/core/install/windows' }
) -Body {
    if (-not (Get-Command dotnet -ErrorAction SilentlyContinue)) { throw 'dotnet is not installed.' }
    $sdks = & dotnet --list-sdks
    if ($LASTEXITCODE -ne 0) { throw 'Cannot run dotnet --list-sdks.' }
    if (-not ($sdks | Where-Object { $_ -match '^10\.0\.' })) { throw '.NET 10 SDK is missing.' }
    '.NET 10 SDK found.'
}))

$checks.Add((Invoke-Check -Id 'docker.present' -Why 'Windows container deployment needs a local Docker daemon.' -Fix 'Install/start Docker with Windows container support.' -FixSteps @(
    'Install a Windows container-capable Docker engine on this machine.',
    'Start the Docker service/desktop and wait until it reports healthy.',
    'Run docker version and docker info to confirm the CLI can reach the daemon.'
) -References @(
    @{ title = 'Install Docker Engine on Windows'; url = 'https://learn.microsoft.com/virtualization/windowscontainers/quick-start/set-up-environment' },
    @{ title = 'Docker Desktop install docs'; url = 'https://docs.docker.com/desktop/setup/install/windows-install/' }
) -Body {
    if (-not (Get-Command docker -ErrorAction SilentlyContinue)) { throw 'docker is not installed.' }
    'docker command available.'
}))

$checks.Add((Invoke-Check -Id 'docker.context.local' -Why 'Remote daemons cannot access required local paths safely.' -Fix 'Use a local named-pipe Docker daemon context.' -FixSteps @(
    'Run docker context ls and identify the context backed by local npipe endpoint.',
    'Switch to that context with docker context use <name>.',
    'Re-run preflight and verify docker.context.local passes.'
) -References @(
    @{ title = 'Docker contexts'; url = 'https://docs.docker.com/engine/context/working-with-contexts/' }
) -Body {
    $endpoint = if ($env:DOCKER_HOST) { $env:DOCKER_HOST } else { & docker context inspect --format '{{.Endpoints.docker.Host}}' }
    if ($LASTEXITCODE -ne 0) { throw 'Cannot inspect Docker context.' }
    if ($endpoint -notmatch '^npipe:/*\./pipe/[^/]+$') { throw "Unsupported Docker endpoint: $endpoint" }
    "Local Docker named-pipe endpoint: $endpoint"
}))

$checks.Add((Invoke-Check -Id 'docker.reachable' -Why 'Install/start commands need a reachable Docker daemon.' -Fix 'Start Docker Desktop/engine and retry.' -FixSteps @(
    'Start Docker Desktop (or your local Docker service) on this host.',
    'Wait for the daemon to finish initialization.',
    'Run docker info and confirm it returns windows/arm64 or windows/amd64.'
) -References @(
    @{ title = 'Troubleshoot Docker daemon connectivity'; url = 'https://docs.docker.com/desktop/troubleshoot-and-support/troubleshoot/' }
) -Body {
    $info = & docker info --format '{{.OSType}}/{{.Architecture}}'
    if ($LASTEXITCODE -ne 0) { throw 'Cannot query Docker daemon.' }
    if (-not $info -or $info -notmatch '^windows/(arm64|amd64|x86_64)$') { throw "Unexpected Docker info response: $info" }
    "Docker reachable: $info"
}))

$checks.Add((Invoke-WarnCheck -Id 'resources.disk' -Why 'Low disk space causes image/model/build failures.' -WarnMessage 'Recommended free disk (>=30 GiB) not met.' -Fix 'Free disk space before installation.' -FixSteps @(
    'Free space on the installation drive until at least 30 GiB is available.',
    'Clear old Docker images/build cache if safe for your environment.',
    'Re-run preflight and confirm the disk check passes.'
) -References @(
    @{ title = 'Prune unused Docker data'; url = 'https://docs.docker.com/reference/cli/docker/system/prune/' }
) -Body {
    $free = Get-FreeGiB
    if ($free -lt 30) { throw "Only $free GiB free." }
    "$free GiB free disk."
}))

$checks.Add((Invoke-WarnCheck -Id 'resources.memory' -Why 'Low memory can cause poor readiness or model failures.' -WarnMessage 'Recommended memory (>=16 GiB) not met.' -Fix 'Use a host with at least 16 GiB RAM.' -FixSteps @(
    'Close heavy applications to free available memory.',
    'If this machine cannot provide enough memory, move deployment to a host with at least 16 GiB RAM.',
    'Re-run preflight before installation.'
) -Body {
    $ramGiB = [math]::Round((Get-CimInstance Win32_ComputerSystem).TotalPhysicalMemory / 1GB, 2)
    if ($ramGiB -lt 16) { throw "Only $ramGiB GiB RAM." }
    "$ramGiB GiB RAM detected."
}))

$checks.Add((Invoke-WarnCheck -Id 'resources.cpu' -Why 'Low CPU availability increases local inference latency.' -WarnMessage 'Recommended logical CPU count (>=8) not met.' -Fix 'Use a host with at least 8 logical CPUs.' -Body {
    $cpu = (Get-CimInstance Win32_ComputerSystem).NumberOfLogicalProcessors
    if ($cpu -lt 8) { throw "Only $cpu logical CPUs." }
    "$cpu logical CPUs detected."
}))

if ($targetMode -eq 'arm64') {
    $checks.Add((Invoke-Check -Id 'host.arch.arm64' -Why 'Integrated deployment requires ARM64 host tooling.' -Fix 'Use an ARM64 Windows host for this mode.' -Body {
        $arch = [System.Runtime.InteropServices.RuntimeInformation]::OSArchitecture.ToString()
        if ($arch -ne 'Arm64') { throw "Host architecture is $arch." }
        'ARM64 host detected.'
    }))
    $checks.Add((Invoke-Check -Id 'windows.build.arm64' -Why 'Integrated ARM64 container requires Windows build 26100+.' -Fix 'Upgrade Windows to build 26100 or newer.' -FixSteps @(
        'Open Settings > Windows Update and check for updates.',
        'Install available feature/build updates until build 26100+ is installed.',
        'Restart the machine and re-run preflight.'
    ) -References @(
        @{ title = 'Windows Update: FAQ'; url = 'https://support.microsoft.com/windows/windows-update-faq-8a6f5f4c-56f4-4f16-9f31-03f2f7167f3f' }
    ) -Body {
        $build = [Environment]::OSVersion.Version.Build
        if ($build -lt 26100) { throw "Detected build $build." }
        "Windows build $build."
    }))
    $checks.Add((Invoke-Check -Id 'docker.engine.arm64' -Why 'Integrated image needs windows/arm64 Docker engine.' -Fix 'Switch Docker engine to windows/arm64.' -FixSteps @(
        'Switch Docker to Windows containers mode.',
        'Ensure your local engine reports ARM64 support.',
        'Run docker info --format "{{.OSType}}/{{.Architecture}}" and confirm windows/arm64.'
    ) -References @(
        @{ title = 'Windows container basics'; url = 'https://learn.microsoft.com/virtualization/windowscontainers/about/' }
    ) -Body {
        $info = & docker info --format '{{.OSType}}/{{.Architecture}}'
        if ($LASTEXITCODE -ne 0) { throw 'Cannot query Docker engine architecture.' }
        if ($info -ne 'windows/arm64') { throw "Detected $info." }
        'Docker engine windows/arm64 confirmed.'
    }))
} else {
    $checks.Add((Invoke-Check -Id 'host.arch.x64' -Why 'x64 deployment requires x64 host tooling.' -Fix 'Use an x64 Windows host for this mode.' -Body {
        $arch = [System.Runtime.InteropServices.RuntimeInformation]::OSArchitecture.ToString()
        if ($arch -ne 'X64') { throw "Host architecture is $arch." }
        'x64 host detected.'
    }))
    $checks.Add((Invoke-Check -Id 'windows.build.x64' -Why 'x64 image requires Windows build 20348+.' -Fix 'Upgrade Windows to build 20348 or newer.' -FixSteps @(
        'Open Settings > Windows Update and check for updates.',
        'Install available updates until build 20348+ is available.',
        'Restart and re-run preflight.'
    ) -References @(
        @{ title = 'Windows Update: FAQ'; url = 'https://support.microsoft.com/windows/windows-update-faq-8a6f5f4c-56f4-4f16-9f31-03f2f7167f3f' }
    ) -Body {
        $build = [Environment]::OSVersion.Version.Build
        if ($build -lt 20348) { throw "Detected build $build." }
        "Windows build $build."
    }))
    $checks.Add((Invoke-Check -Id 'docker.engine.x64' -Why 'x64 image needs windows/amd64 Docker engine.' -Fix 'Switch Docker engine to windows/amd64.' -FixSteps @(
        'Switch Docker to Windows containers mode.',
        'Confirm the daemon architecture is AMD64.',
        'Run docker info --format "{{.OSType}}/{{.Architecture}}" and verify windows/amd64.'
    ) -References @(
        @{ title = 'Windows container basics'; url = 'https://learn.microsoft.com/virtualization/windowscontainers/about/' }
    ) -Body {
        $info = & docker info --format '{{.OSType}}/{{.Architecture}}'
        if ($LASTEXITCODE -ne 0) { throw 'Cannot query Docker engine architecture.' }
        if ($info -notin @('windows/amd64', 'windows/x86_64')) { throw "Detected $info." }
        'Docker engine windows/amd64 confirmed.'
    }))

    if ($StatePath -or $PublishedPath) {
        $checks.Add((Invoke-Check -Id 'paths.state-published' -Why 'State and published paths must be separate, dedicated directories.' -Fix 'Provide separate, non-nested directories.' -Body {
            if (-not $StatePath -or -not $PublishedPath) { throw 'Provide both -StatePath and -PublishedPath for path validation.' }
            $state = [IO.Path]::GetFullPath($StatePath).TrimEnd('\')
            $published = [IO.Path]::GetFullPath($PublishedPath).TrimEnd('\')
            if ($state -eq [IO.Path]::GetPathRoot($state).TrimEnd('\')) { throw "StatePath cannot be drive root: $state" }
            if ($published -eq [IO.Path]::GetPathRoot($published).TrimEnd('\')) { throw "PublishedPath cannot be drive root: $published" }
            if ($state.StartsWith($published + '\', [StringComparison]::OrdinalIgnoreCase) -or
                $published.StartsWith($state + '\', [StringComparison]::OrdinalIgnoreCase) -or
                $state.Equals($published, [StringComparison]::OrdinalIgnoreCase)) {
                throw 'StatePath and PublishedPath must be separate and non-nested.'
            }
            'State/published path separation looks valid.'
        }))
    }

    if ($SourceDatabase -and $StatePath -and $PublishedPath) {
        $checks.Add((Invoke-Check -Id 'paths.source-database' -Why 'Live source database must stay outside deployment directories.' -Fix 'Place source DB outside state/published directories.' -Body {
            $source = [IO.Path]::GetFullPath($SourceDatabase)
            if (-not (Test-Path -LiteralPath $source -PathType Leaf)) { throw "Source database not found: $source" }
            $state = [IO.Path]::GetFullPath($StatePath).TrimEnd('\')
            $published = [IO.Path]::GetFullPath($PublishedPath).TrimEnd('\')
            if ($source.StartsWith($state + '\', [StringComparison]::OrdinalIgnoreCase) -or
                $source.StartsWith($published + '\', [StringComparison]::OrdinalIgnoreCase)) {
                throw 'Source database is inside a deployment directory.'
            }
            'Source database path looks valid.'
        }))
    }
}

$hasFail = $checks | Where-Object { $_.status -eq 'fail' }
$hasWarn = $checks | Where-Object { $_.status -eq 'warn' }
$overallStatus = if ($hasFail) { 'fail' } elseif ($hasWarn) { 'warn' } else { 'pass' }

$report = [ordered]@{
    version       = 1
    mode          = $Mode
    targetMode    = $targetMode
    overallStatus = $overallStatus
    timestampUtc  = [DateTime]::UtcNow.ToString('o')
    checks        = @($checks.ToArray())
}

if ($Output -eq 'json') {
    $report | ConvertTo-Json -Depth 6
} else {
    Write-Host "Preflight status: $overallStatus (mode: $targetMode)"
    foreach ($check in $checks) {
        $prefix = if ($check.status -eq 'pass') { '[PASS]' } elseif ($check.status -eq 'warn') { '[WARN]' } else { '[FAIL]' }
        Write-Host "$prefix $($check.id): $($check.message)"
        if ($check.status -ne 'pass') {
            Write-Host "  Why: $($check.why)"
            if ($check.fix) { Write-Host "  Fix: $($check.fix)" }
        }
    }
}

if ($overallStatus -eq 'fail') { exit 2 }
exit 0
