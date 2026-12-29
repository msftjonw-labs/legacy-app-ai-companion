[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)][string]$SourceDatabase,
    [string]$StatePath,
    [string]$PublishedPath,
    [string]$Model = 'phi-4-mini',
    [ValidateRange(1024, 65535)][int]$Port = 5088,
    [ValidateRange(1024, 65535)][int]$FoundryPort = 39839,
    [string]$DotnetPath,
    [switch]$NoBuild,
    [switch]$Wait
)
. "$PSScriptRoot\x64-common.ps1"
if (-not $StatePath) { $StatePath = Join-Path $script:ProjectRoot '.state\native' }
if (-not $PublishedPath) { $PublishedPath = Join-Path $script:ProjectRoot '.state\snapshots' }
if ([Environment]::OSVersion.Platform -ne [PlatformID]::Win32NT) { throw 'This native launch script requires Windows.' }
if (-not $DotnetPath) {
    $workspaceSdk = Join-Path (Split-Path $script:ProjectRoot -Parent) '.tools\dotnet\dotnet.exe'
    if (Test-Path -LiteralPath $workspaceSdk) { $DotnetPath = $workspaceSdk }
    else { $DotnetPath = (Get-Command dotnet -ErrorAction Stop).Source }
}
$DotnetPath = (Get-Item -LiteralPath $DotnetPath).FullName
$state = [IO.Path]::GetFullPath($StatePath)
$published = [IO.Path]::GetFullPath($PublishedPath)
Assert-SeparatePaths $state $published $SourceDatabase
New-Item -ItemType Directory -Force -Path $state,$published | Out-Null
$serviceRecord = Join-Path $state '.legacyai-native-service.json'
if (Test-Path -LiteralPath $serviceRecord) {
    $saved = Get-Content -LiteralPath $serviceRecord -Raw | ConvertFrom-Json
    if (Get-Process -Id $saved.pid -ErrorAction SilentlyContinue) {
        throw 'A recorded native service is already running. Use stop-local.ps1 with the same StatePath before restarting.'
    }
    Remove-Item -LiteralPath $serviceRecord
}
$oldEnvironment = @{}
$environmentNames = @('DOTNET_ROOT', 'DOTNET_CLI_TELEMETRY_OPTOUT', 'ORT_DISABLE_TELEMETRY', 'LEGACYAI_ADMIN_KEY', 'LEGACYAI_CONFIG_KEY', 'LEGACYAI_STATE',
    'LEGACYAI_ALLOWED_ROOTS', 'LEGACYAI_ALLOWED_HTTP_ORIGINS', 'LEGACYAI_ALLOWED_MODEL_ORIGINS')
foreach ($name in $environmentNames) { $oldEnvironment[$name] = [Environment]::GetEnvironmentVariable($name, 'Process') }
$started = $false
try {
    $env:DOTNET_ROOT = Split-Path $DotnetPath -Parent
    $env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'
    $env:ORT_DISABLE_TELEMETRY = '1'
    if (-not $NoBuild) {
        foreach ($project in @('LegacyAI.Service', 'LegacyAI.SnapshotPublisher')) {
            & $DotnetPath build (Join-Path $script:ProjectRoot "src\$project\$project.csproj") -c Release --nologo -m:1
            Assert-NativeSuccess "Building $project"
        }
    }
    $serviceDirectory = Join-Path $script:ProjectRoot 'src\LegacyAI.Service\bin\Release\net10.0'
    $serviceAssembly = Join-Path $serviceDirectory 'LegacyAI.Service.dll'
    $publisherAssembly = Join-Path $script:ProjectRoot 'src\LegacyAI.SnapshotPublisher\bin\Release\net10.0\LegacyAI.SnapshotPublisher.dll'
    foreach ($assembly in @($serviceAssembly, $publisherAssembly)) {
        if (-not (Test-Path -LiteralPath $assembly -PathType Leaf)) { throw "Required build output is missing: $assembly" }
    }
    $modelOrigin = "http://127.0.0.1:$FoundryPort"
    Invoke-RestMethod -Uri "$modelOrigin/v1/models" -TimeoutSec 10 | Out-Null
    & foundry model load $Model
    Assert-NativeSuccess 'Loading the explicitly selected local Foundry model'
    $modelInfoJson = & foundry model info $Model --output json
    Assert-NativeSuccess 'Resolving the hardware-selected Foundry model ID'
    $resolvedModel = ($modelInfoJson | ConvertFrom-Json).model.id
    if (-not $resolvedModel) { throw 'Foundry did not return the model ID required by its HTTP inference API.' }

    $adminKeyFile = Join-Path $state '.legacyai-admin-key'
    if (-not (Test-Path -LiteralPath $adminKeyFile)) {
        $bytes = New-Object byte[] 32
        $random = [Security.Cryptography.RandomNumberGenerator]::Create()
        try { $random.GetBytes($bytes) } finally { $random.Dispose() }
        Set-Content -LiteralPath $adminKeyFile -Value ([Convert]::ToBase64String($bytes)) -Encoding ASCII -NoNewline
    }
    $env:LEGACYAI_ADMIN_KEY = (Get-Content -LiteralPath $adminKeyFile -Raw).Trim()
    $env:LEGACYAI_CONFIG_KEY = Get-ConfigKey $state -Create
    $env:LEGACYAI_STATE = $state
    $env:LEGACYAI_ALLOWED_ROOTS = $published
    $env:LEGACYAI_ALLOWED_HTTP_ORIGINS = ''
    $env:LEGACYAI_ALLOWED_MODEL_ORIGINS = $modelOrigin
    $snapshot = Join-Path $published 'published.db'
    Stop-Publisher $state
    & $DotnetPath $publisherAssembly --source ([IO.Path]::GetFullPath($SourceDatabase)) --output $snapshot --once
    Assert-NativeSuccess 'Publishing initial read-only online backup'
    $publisherArguments = "`"$publisherAssembly`" --source `"$([IO.Path]::GetFullPath($SourceDatabase))`" --output `"$snapshot`" --interval 5"
    $publisher = Start-Process -FilePath $DotnetPath -ArgumentList $publisherArguments -PassThru `
        -WindowStyle Hidden -RedirectStandardOutput (Join-Path $state 'publisher.log') -RedirectStandardError (Join-Path $state 'publisher-error.log')
    @{ pid = $publisher.Id; startedTicks = $publisher.StartTime.ToUniversalTime().Ticks.ToString(); assembly = $publisherAssembly } |
        ConvertTo-Json | Set-Content -LiteralPath (Join-Path $state '.legacyai-publisher.json') -Encoding UTF8
    $started = $true
    $base = "http://127.0.0.1:$Port"
    $serviceArguments = "`"$serviceAssembly`" --urls $base --contentRoot `"$serviceDirectory`""
    $service = Start-Process -FilePath $DotnetPath -ArgumentList $serviceArguments -PassThru -WindowStyle Hidden `
        -RedirectStandardOutput (Join-Path $state 'service.log') -RedirectStandardError (Join-Path $state 'service-error.log')
    @{ pid = $service.Id; startedTicks = $service.StartTime.ToUniversalTime().Ticks.ToString(); assembly = $serviceAssembly; url = $base } |
        ConvertTo-Json | Set-Content -LiteralPath $serviceRecord -Encoding UTF8
    $headers = @{ 'X-LegacyAI-Key' = $env:LEGACYAI_ADMIN_KEY }
    $ready = $false
    for ($attempt = 0; $attempt -lt 30; $attempt++) {
        $service.Refresh()
        if ($service.HasExited) { throw "Native service exited. Inspect $(Join-Path $state 'service-error.log') and service.log." }
        try {
            $health = Invoke-RestMethod -Uri "$base/health/ready" -TimeoutSec 2
            if ($health.status -eq 'ready') { $ready = $true; break }
        } catch { Write-Verbose "Awaiting local service readiness: $($_.Exception.GetType().Name)" }
        Start-Sleep -Seconds 1
    }
    if (-not $ready) { throw 'Native service readiness timed out.' }
    $definition = Get-Content -LiteralPath (Join-Path $script:ProjectRoot 'config\example-adapter.json') -Raw | ConvertFrom-Json
    $definition.path = $snapshot
    Invoke-RestMethod -Uri "$base/api/sources/$($definition.id)" -Method Put -Headers $headers -ContentType application/json `
        -Body ($definition | ConvertTo-Json -Depth 12) -TimeoutSec 10 | Out-Null
    $inference = @{ provider = 'foundry-local'; endpoint = "$modelOrigin/v1/chat/completions"; model = $resolvedModel; timeoutSeconds = 30; maxTokens = 256 }
    Invoke-RestMethod -Uri "$base/api/inference" -Method Put -Headers $headers -ContentType application/json `
        -Body ($inference | ConvertTo-Json) -TimeoutSec 10 | Out-Null
    Write-Host "Native AI service ready: $base"
    Write-Host "Model: $resolvedModel on $modelOrigin (local-only, no cloud fallback)."
    Write-Host "Administrator key is retained in $adminKeyFile . Use it to connect the dashboard."
    Write-Host 'The restaurant application was not modified, restarted or made dependent on this service.'
    if ($Wait) { Wait-Process -Id $service.Id }
} catch {
    if ($started) {
        Stop-RecordedProcess $serviceRecord
        Stop-Publisher $state
    }
    throw
} finally {
    foreach ($name in $environmentNames) { [Environment]::SetEnvironmentVariable($name, $oldEnvironment[$name], 'Process') }
}
