. (Join-Path $PSScriptRoot 'common.ps1')

function Assert-IntegratedDocker {
    if ([Environment]::OSVersion.Platform -ne [PlatformID]::Win32NT) { throw 'Windows is required.' }
    $endpoint = if ($env:DOCKER_HOST) { $env:DOCKER_HOST } else { & docker context inspect --format '{{.Endpoints.docker.Host}}' }
    Assert-NativeSuccess 'Inspecting the local Docker context'
    if ($endpoint -notmatch '^npipe:/*\./pipe/[^/]+$') { throw 'Use a local named-pipe Windows Docker daemon.' }
    $info = & docker info --format '{{json .}}' | ConvertFrom-Json
    Assert-NativeSuccess 'Inspecting Docker'
    if ($info.OSType -ne 'windows' -or $info.Architecture -ne 'arm64') { throw 'This deployment requires a Windows ARM64 Docker engine.' }
    if ([Environment]::OSVersion.Version.Build -lt 26100) { throw 'Windows build 26100 or newer and Hyper-V isolation are required.' }
}

function Get-IntegratedState([string]$StatePath) {
    $full = [IO.Path]::GetFullPath($StatePath)
    if ($full.TrimEnd('\') -eq [IO.Path]::GetPathRoot($full).TrimEnd('\')) { throw 'Use a dedicated state directory, not a drive root.' }
    if (-not (Test-Path -LiteralPath $full)) {
        New-Item -ItemType Directory -Path $full -Force | Out-Null
        $acl = Get-Acl -LiteralPath $full
        $acl.SetAccessRuleProtection($true, $false)
        foreach ($identity in @([Security.Principal.WindowsIdentity]::GetCurrent().User, [Security.Principal.SecurityIdentifier]'S-1-5-18')) {
            $rule = New-Object Security.AccessControl.FileSystemAccessRule($identity, 'FullControl', 'ContainerInherit,ObjectInherit', 'None', 'Allow')
            $acl.AddAccessRule($rule)
        }
        Set-Acl -LiteralPath $full -AclObject $acl
    }
    return $full
}

function Get-IntegratedKey([string]$State, [string]$Name, [switch]$Create) {
    $file = Join-Path $State $Name
    if (-not (Test-Path -LiteralPath $file)) {
        if (-not $Create) { throw "Missing key file: $file. Run install-integrated.ps1 first." }
        $bytes = New-Object byte[] 32
        $random = [Security.Cryptography.RandomNumberGenerator]::Create()
        try { $random.GetBytes($bytes) } finally { $random.Dispose() }
        Set-Content -LiteralPath $file -Value ([Convert]::ToBase64String($bytes)) -Encoding ASCII -NoNewline
    }
    $key = (Get-Content -LiteralPath $file -Raw).Trim()
    Assert-AdminKey $key
    return $key
}

function Get-IntegratedGateway {
    $network = & docker network inspect nat --format '{{json .IPAM.Config}}' | ConvertFrom-Json
    Assert-NativeSuccess 'Inspecting the private Windows Docker bridge'
    $gateway = @($network | Where-Object { $_.Gateway -and $_.Gateway -ne '0.0.0.0' })
    if ($gateway.Count -ne 1) { throw 'Cannot determine one private Docker host gateway; inspect the NAT network.' }
    return $gateway[0].Gateway
}

function Assert-OwnedIntegratedContainer([string]$Name) {
    $labels = & docker inspect $Name --format '{{json .Config.Labels}}' | ConvertFrom-Json
    Assert-NativeSuccess 'Inspecting container ownership'
    if ($labels.'com.legacyai.mode' -ne 'integrated-arm64') { throw "Refusing to change unowned container $Name." }
}

function Get-IntegratedContainerOrigin([string]$Name) {
    $address = & docker inspect $Name --format '{{range .NetworkSettings.Networks}}{{.IPAddress}}{{end}}'
    Assert-NativeSuccess 'Discovering the private container endpoint'
    if (-not $address) { throw 'Docker did not assign a private container address.' }
    return "http://${address}:8080"
}

function Wait-IntegratedReady([string]$Name, [string]$State) {
    $origin = Get-IntegratedContainerOrigin $Name
    $binding = & docker inspect $Name --format '{{json .HostConfig.PortBindings}}'
    Assert-NativeSuccess 'Checking private endpoint publication'
    if ($binding -notin @('null', '{}')) { throw 'The container must not publish an analysis port on host/LAN interfaces.' }
    $ready = $false
    for ($attempt = 0; $attempt -lt 90; $attempt++) {
        try {
            $response = Invoke-RestMethod "$origin/api/analysis/capabilities" -TimeoutSec 3
            if ($response.ready -eq $true -and $response.version -eq 1 -and $response.applicationId -eq 'restaurant') { $ready = $true; break }
            if ($response.modelStatus -like 'Failed:*') { throw "Model failed; registration webpage remains at $origin. Inspect container logs." }
        } catch [System.Net.WebException] {
            Write-Verbose 'Model is not yet ready.'
        }
        $running = & docker inspect $Name --format '{{.State.Running}}'
        Assert-NativeSuccess 'Checking startup state'
        if ($running -ne 'true') { throw 'The container exited during startup. Inspect its local docker logs.' }
        Start-Sleep -Seconds 2
    }
    if (-not $ready) { throw 'The container did not become ready within the startup budget; inspect its local docker logs.' }
    $null = Invoke-RestMethod "$origin/api/registrations" -TimeoutSec 35
    Set-Content -LiteralPath (Join-Path $State '.ai-endpoint') -Value $origin -Encoding ASCII -NoNewline
    return $origin
}

function Start-IntegratedBridge([string]$State, [string]$Origin, [string]$Key) {
    $exe = Join-Path $script:ProjectRoot '.deploy\host-bridge\LegacyAI.SnapshotPublisher.exe'
    if (-not (Test-Path -LiteralPath $exe)) { throw 'Publish the host bridge with install-integrated.ps1 first.' }
    $record = Join-Path $State '.legacyai-bridge.json'
    if (Test-Path -LiteralPath $record) {
        $saved = Get-Content -LiteralPath $record -Raw | ConvertFrom-Json
        $existing = Get-Process -Id $saved.pid -ErrorAction SilentlyContinue
        if ($existing) { throw 'A recorded host bridge already exists. Stop the AI lifecycle before starting it again.' }
        Stop-RecordedProcess $record
    }
    $previousKey = $env:LEGACYAI_DATA_KEY
    $previousState = $env:LEGACYAI_BRIDGE_STATE
    $previousOrigin = $env:LEGACYAI_BRIDGE_URL
    try {
        $env:LEGACYAI_DATA_KEY = $Key
        $env:LEGACYAI_BRIDGE_STATE = Join-Path $State 'registrations'
        $env:LEGACYAI_BRIDGE_URL = $Origin
        $process = Start-Process -FilePath $exe -ArgumentList '--bridge' -WorkingDirectory (Split-Path $exe -Parent) -WindowStyle Hidden -PassThru -RedirectStandardOutput (Join-Path $State 'host-bridge.out.log') -RedirectStandardError (Join-Path $State 'host-bridge.err.log')
        @{ pid = $process.Id; startedTicks = $process.StartTime.ToUniversalTime().Ticks.ToString(); assembly = $exe } |
            ConvertTo-Json | Set-Content -LiteralPath $record -Encoding UTF8
    } finally {
        $env:LEGACYAI_DATA_KEY = $previousKey
        $env:LEGACYAI_BRIDGE_STATE = $previousState
        $env:LEGACYAI_BRIDGE_URL = $previousOrigin
    }
    for ($attempt = 0; $attempt -lt 30; $attempt++) {
        if ($process.HasExited) { throw "Host bridge exited; inspect $(Join-Path $State 'host-bridge.err.log')." }
        try {
            $health = Invoke-RestMethod "$Origin/health" -Headers @{ Authorization = "Bearer $Key" } -TimeoutSec 2
            if ($health.status -eq 'ready') { return }
        } catch [System.Net.WebException] { Write-Verbose 'Waiting for the authorized host bridge.' }
        Start-Sleep -Milliseconds 300
    }
    Stop-RecordedProcess $record
    throw 'Host bridge did not become responsive; check the exact private interface, port and permissions.'
}
