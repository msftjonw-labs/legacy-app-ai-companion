Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$script:ProjectRoot = Split-Path $PSScriptRoot -Parent
$script:DeploymentFile = Join-Path $script:ProjectRoot '.deploy\deployment.json'

function Assert-NativeSuccess([string]$Operation) {
    if ($LASTEXITCODE -ne 0) { throw "$Operation failed (exit $LASTEXITCODE)." }
}

function Assert-WindowsAmd64 {
    if ([Environment]::OSVersion.Platform -ne [PlatformID]::Win32NT) { throw 'Windows is required; Linux containers are not supported.' }
    $architecture = [System.Runtime.InteropServices.RuntimeInformation]::OSArchitecture.ToString()
    if ($architecture -ne 'X64') { throw "Windows AMD64 is required; detected $architecture. ARM64 Docker cannot run this Windows AMD64 image." }
}

function Assert-Sdk {
    if (-not (Get-Command dotnet -ErrorAction SilentlyContinue)) { throw 'Install the Windows AMD64 .NET 10 SDK, then retry. No automatic SDK installation is performed.' }
    $sdks = & dotnet --list-sdks
    Assert-NativeSuccess 'Listing .NET SDKs'
    if (-not ($sdks | Where-Object { $_ -match '^10\.0\.' })) { throw '.NET 10 SDK is required.' }
}

function Assert-Docker([string]$Isolation) {
    Assert-WindowsAmd64
    if (-not (Get-Command docker -ErrorAction SilentlyContinue)) { throw 'Docker with Windows container support is required.' }
    if ($env:DOCKER_HOST) {
        $endpoint = $env:DOCKER_HOST
    } else {
        $endpoint = & docker context inspect --format '{{.Endpoints.docker.Host}}'
        Assert-NativeSuccess 'Inspecting Docker context'
    }
    if ($endpoint -notmatch '^npipe:/*\./pipe/[^/]+$') {
        throw 'Only a local Windows named-pipe Docker daemon is supported; remote daemon bind mounts would refer to another host.'
    }
    $raw = & docker info --format '{{json .}}' 2>$null
    Assert-NativeSuccess 'Connecting to Docker daemon'
    $info = $raw | ConvertFrom-Json
    if ($info.OSType -ne 'windows' -or $info.Architecture -notin @('amd64', 'x86_64')) {
        throw "Docker must report OSType=windows and Architecture=amd64; found $($info.OSType)/$($info.Architecture). Do not substitute Linux images."
    }
    $hostBuild = [Environment]::OSVersion.Version.Build
    if ($hostBuild -lt 20348) { throw "Host build $hostBuild is older than Server Core LTSC2022 (20348)." }
    if ($Isolation -eq 'process') {
        if ($hostBuild -ne 20348) { throw 'Process isolation is conservatively limited to a build 20348 host. Use Hyper-V isolation for other supported hosts.' }
    } else {
        try {
            $feature = Get-WindowsOptionalFeature -Online -FeatureName Microsoft-Hyper-V -ErrorAction Stop
            if ($feature.State -ne 'Enabled') { throw 'Hyper-V feature is not enabled.' }
            if (-not (Get-CimInstance Win32_ComputerSystem).HypervisorPresent) { throw 'The Hyper-V hypervisor is not running.' }
        } catch {
            throw "Cannot verify Hyper-V readiness: $($_.Exception.Message) Ask an administrator to verify/enable the feature; scripts never elevate."
        }
    }
}

function Get-DedicatedDirectory([string]$Path) {
    if ([string]::IsNullOrWhiteSpace($Path)) { throw 'An explicit dedicated directory is required.' }
    $full = [IO.Path]::GetFullPath($Path).TrimEnd('\')
    if ($full.StartsWith('\\') -or $full.Contains(',') -or $full.Contains('"')) { throw 'Use a local directory without commas or quotes.' }
    if ($full -eq [IO.Path]::GetPathRoot($full).TrimEnd('\')) { throw 'A drive root is not a dedicated directory.' }
    if (Test-Within $full $script:ProjectRoot) { throw 'Deployment state/snapshots must be outside the project build context.' }
    if (Test-Path -LiteralPath $full) {
        if (-not (Test-Path -LiteralPath $full -PathType Container)) { throw "Not a directory: $full" }
    } else { New-Item -ItemType Directory -Path $full -Force | Out-Null }
    $cursor = Get-Item -LiteralPath $full
    while ($null -ne $cursor) {
        if ($cursor.Attributes -band [IO.FileAttributes]::ReparsePoint) { throw 'Reparse-point paths are not supported for deployment directories.' }
        $cursor = $cursor.Parent
    }
    return $full
}

function Test-Within([string]$Path, [string]$Directory) {
    return $Path.Equals($Directory, [StringComparison]::OrdinalIgnoreCase) -or $Path.StartsWith($Directory.TrimEnd('\') + '\', [StringComparison]::OrdinalIgnoreCase)
}

function Assert-SeparatePaths([string]$StatePath, [string]$PublishedPath, [string]$SourceDatabase) {
    if ((Test-Within $StatePath $PublishedPath) -or (Test-Within $PublishedPath $StatePath)) {
        throw 'State and published directories must be separate, non-nested dedicated directories.'
    }
    if ($SourceDatabase) {
        $source = [IO.Path]::GetFullPath($SourceDatabase)
        if ((Test-Within $source $PublishedPath) -or (Test-Within $source $StatePath)) {
            throw 'The live database must not be inside either deployment directory.'
        }
        if (-not (Test-Path -LiteralPath $source -PathType Leaf)) { throw "Live source database does not exist: $source" }
    }
}

function Save-Deployment($Value) {
    New-Item -ItemType Directory -Path (Split-Path $script:DeploymentFile -Parent) -Force | Out-Null
    $Value | ConvertTo-Json -Depth 5 | Set-Content -LiteralPath $script:DeploymentFile -Encoding UTF8
}

function Read-Deployment {
    if (-not (Test-Path -LiteralPath $script:DeploymentFile)) { throw 'No deployment manifest. Run start.ps1 with explicit paths first.' }
    return Get-Content -LiteralPath $script:DeploymentFile -Raw | ConvertFrom-Json
}

function Stop-RecordedProcess([string]$record) {
    if (-not (Test-Path -LiteralPath $record)) { return }
    $saved = Get-Content -LiteralPath $record -Raw | ConvertFrom-Json
    $process = Get-Process -Id $saved.pid -ErrorAction SilentlyContinue
    if ($process) {
        $command = (Get-CimInstance Win32_Process -Filter "ProcessId=$($saved.pid)").CommandLine
        if ($process.StartTime.ToUniversalTime().Ticks.ToString() -ne $saved.startedTicks -or
            -not $command -or -not $command.Contains($saved.assembly)) {
            throw 'Recorded PID identity no longer matches; refusing to stop another process.'
        }
        Stop-Process -Id $saved.pid -ErrorAction Stop
    }
    Remove-Item -LiteralPath $record -Force
}

function Stop-Publisher([string]$StatePath) {
    Stop-RecordedProcess (Join-Path $StatePath '.legacyai-publisher.json')
}

function Assert-AdminKey([string]$AdminKey) {
    if ([string]::IsNullOrWhiteSpace($AdminKey) -or $AdminKey.Length -lt 32 -or $AdminKey -match '[^\x21-\x7e]') {
        throw 'Set LEGACYAI_ADMIN_KEY to a strong random secret of at least 32 printable non-whitespace ASCII characters.'
    }
}

function Get-ConfigKey([string]$StatePath, [switch]$Create) {
    $file = Join-Path $StatePath '.legacyai-config-key'
    if (Test-Path -LiteralPath $file) {
        $key = (Get-Content -LiteralPath $file -Raw).Trim()
        if ($env:LEGACYAI_CONFIG_KEY -and $env:LEGACYAI_CONFIG_KEY -cne $key) {
            throw 'LEGACYAI_CONFIG_KEY differs from the persisted installation key. Refusing accidental key rotation.'
        }
    } elseif ($env:LEGACYAI_CONFIG_KEY) {
        $key = $env:LEGACYAI_CONFIG_KEY
    } elseif ($Create) {
        $bytes = New-Object byte[] 32
        $random = [Security.Cryptography.RandomNumberGenerator]::Create()
        try { $random.GetBytes($bytes) } finally { $random.Dispose() }
        $key = [Convert]::ToBase64String($bytes)
    } else { throw 'Configuration key missing. Run x64-install.ps1 -StatePath with this state directory, or supply the original LEGACYAI_CONFIG_KEY.' }
    try { $valid = [Convert]::FromBase64String($key).Length -eq 32 } catch { $valid = $false }
    if (-not $valid) { throw 'LEGACYAI_CONFIG_KEY must be base64 encoding exactly 32 random bytes.' }
    if (-not (Test-Path -LiteralPath $file)) { Set-Content -LiteralPath $file -Value $key -Encoding ASCII -NoNewline }
    return $key
}

function Assert-Container([string]$ContainerName, [string]$StatePath, [string]$PublishedPath, [int]$Port) {
    $raw = & docker inspect $ContainerName
    Assert-NativeSuccess 'Inspecting container'
    $container = @($raw | ConvertFrom-Json)[0]
    if (-not $container.State.Running) { throw 'Container is not running. Inspect docker logs locally (redact secrets before sharing).' }
    $bindings = @($container.NetworkSettings.Ports.'8080/tcp')
    if ($bindings.Count -ne 1 -or $bindings[0].HostIp -ne '127.0.0.1' -or [int]$bindings[0].HostPort -ne $Port) {
        throw 'Unexpected network binding; expected only 127.0.0.1 on the configured port.'
    }
    $state = @($container.Mounts | Where-Object { $_.Destination -ieq 'C:\state' })
    $sources = @($container.Mounts | Where-Object { $_.Destination -ieq 'C:\sources' })
    if ($container.Mounts.Count -ne 2 -or $state.Count -ne 1 -or $sources.Count -ne 1 -or
        -not $state[0].RW -or $sources[0].RW -or
        $state[0].Source.TrimEnd('\') -ine $StatePath.TrimEnd('\') -or
        $sources[0].Source.TrimEnd('\') -ine $PublishedPath.TrimEnd('\')) {
        throw 'Unexpected mounts: require exactly the authorized read-only snapshot and writable state directories.'
    }
    & docker exec $ContainerName cmd /c 'type C:\sources\published.db >nul'
    Assert-NativeSuccess 'Reading published snapshot mount'
    & docker exec $ContainerName cmd /c 'echo probe>C:\state\.legacyai-permission-probe && del C:\state\.legacyai-permission-probe'
    Assert-NativeSuccess 'Writing state mount as ContainerUser'
}
