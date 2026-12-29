[CmdletBinding()]
param(
    [ValidateSet('managed', 'container', 'all')][string]$Mode = 'managed',
    [ValidateSet('Debug', 'Release')][string]$Configuration = 'Release',
    [switch]$NoBuild,
    [switch]$ExerciseOutage,
    [string]$DisposableLegacyDatabase,
    [string]$LegacyApplicationPath,
    [string]$AdminKey = $env:LEGACYAI_ADMIN_KEY
)
. "$PSScriptRoot\x64-common.ps1"
if ($ExerciseOutage -and ($Mode -eq 'managed' -or -not $DisposableLegacyDatabase -or -not $LegacyApplicationPath)) {
    throw '-ExerciseOutage requires -Mode container/all, an external -LegacyApplicationPath and an explicit -DisposableLegacyDatabase. It performs real temporary CRUD; never use production data.'
}
if ($Mode -in @('managed', 'all')) {
    Assert-Sdk
    Push-Location $script:ProjectRoot
    try {
        foreach ($project in @(
            'tests\unit\LegacyAI.UnitTests.csproj',
            'src\LegacyAI.Adapters.File\Checks\LegacyAI.AdapterChecks.csproj',
            'tests\integration\LegacyAI.IntegrationTests.csproj',
            'tests\resilience\LegacyAI.ResilienceTests.csproj'
        )) {
            if (-not (Test-Path -LiteralPath $project -PathType Leaf)) { throw "Required console test runner is missing: $project" }
            $runArguments = @('run', '--project', $project, '--configuration', $Configuration)
            if ($NoBuild) { $runArguments += @('--no-build', '--no-restore') }
            & dotnet @runArguments
            Assert-NativeSuccess "Console tests: $project"
        }
    } finally { Pop-Location }
    Write-Host 'PASS: all four managed console test runners exited successfully. This does not verify Windows container execution.'
    if ($Mode -eq 'managed') { return }
}
Assert-WindowsAmd64
$deployment = Read-Deployment
if (-not $AdminKey) { $AdminKey = (Get-Content -LiteralPath (Join-Path $deployment.statePath '.legacyai-admin-key') -Raw).Trim() }
Assert-AdminKey $AdminKey
Assert-Container $deployment.containerName $deployment.statePath $deployment.publishedPath $deployment.port
$base = "http://127.0.0.1:$($deployment.port)"
$health = Invoke-RestMethod -Uri "$base/health/ready" -Headers @{ 'X-LegacyAI-Key' = $AdminKey } -TimeoutSec 10
if ($health.status -ne 'ready') { throw 'Service readiness did not report initialized.' }
Invoke-RestMethod -Uri "$base/api/config" -Headers @{ 'X-LegacyAI-Key' = $AdminKey } -TimeoutSec 10 | Out-Null
$unauthorized = $false
try { Invoke-WebRequest -UseBasicParsing -Uri "$base/api/config" -TimeoutSec 10 | Out-Null }
catch {
    if ($_.Exception.Response -and [int]$_.Exception.Response.StatusCode -eq 401) { $unauthorized = $true } else { throw }
}
if (-not $unauthorized) { throw 'Unauthenticated API request was not rejected with 401.' }
$health | ConvertTo-Json -Depth 8
Write-Host 'PASS: running container, expected loopback binding, mount identities/modes, state write access, snapshot visibility, authenticated readiness, and API authentication.'
if ($ExerciseOutage) {
    Assert-Sdk
    Assert-SeparatePaths $deployment.statePath $deployment.publishedPath $DisposableLegacyDatabase
    $application = (Resolve-Path -LiteralPath $LegacyApplicationPath -ErrorAction Stop).Path
    if ([IO.Path]::GetExtension($application) -notin @('.exe', '.dll')) { throw 'Provide the external restaurant executable or managed assembly.' }
    $assembly = if ([IO.Path]::GetExtension($application) -eq '.exe') { [IO.Path]::ChangeExtension($application, '.dll') } else { $application }
    $binaryBefore = (Get-FileHash -LiteralPath $assembly -Algorithm SHA256).Hash
    $stopped = $false
    try {
        & docker stop $deployment.containerName
        Assert-NativeSuccess 'Stopping the actual AI container'
        $stopped = $true
        if ([IO.Path]::GetExtension($application) -eq '.exe') {
            & $application --verify-crud --db ([IO.Path]::GetFullPath($DisposableLegacyDatabase))
        } else {
            & dotnet $application --verify-crud --db ([IO.Path]::GetFullPath($DisposableLegacyDatabase))
        }
        Assert-NativeSuccess 'Standalone legacy CRUD while actual AI container is stopped'
        if ((Get-FileHash -LiteralPath $assembly -Algorithm SHA256).Hash -ne $binaryBefore) {
            throw 'Legacy application binary unexpectedly changed during the outage test.'
        }
    } finally {
        if ($stopped) {
            & docker start $deployment.containerName
            Assert-NativeSuccess 'Restarting the same AI container'
        }
    }
    $ready = $false
    for ($attempt = 0; $attempt -lt 30; $attempt++) {
        try {
            $health = Invoke-RestMethod -Uri "$base/health/ready" -TimeoutSec 2
            if ($health.status -eq 'ready') { $ready = $true; break }
        } catch {
            Write-Verbose "Waiting for restarted service readiness: $($_.Exception.GetType().Name)"
        }
        Start-Sleep -Seconds 2
    }
    if (-not $ready) { throw 'Restarted AI container did not become ready. Legacy CRUD verification already ran independently.' }
    Write-Host 'PASS: actual container stopped; standalone reservation/schedule/inventory CRUD and source-integrity smoke test succeeded; legacy binary unchanged; same container restarted ready.'
}
Write-Host 'Not an end-to-end recommendation or firewall test; follow docs/deployment.md. Actual stopped-container CRUD requires the explicit -ExerciseOutage option.'
