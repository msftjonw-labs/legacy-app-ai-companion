[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)][string]$StatePath,
    [Parameter(Mandatory = $true)][string]$PublishedPath,
    [string]$SourceDatabase,
    [ValidateSet('hyperv', 'process')][string]$Isolation = 'hyperv',
    [ValidatePattern('^[a-z0-9][a-z0-9._/:-]*$')][string]$Image = 'legacyai:local',
    [ValidatePattern('^[a-zA-Z0-9][a-zA-Z0-9_.-]*$')][string]$ContainerName = 'legacyai',
    [ValidateRange(1024, 65535)][int]$Port = 8080,
    [string]$AdminKey = $env:LEGACYAI_ADMIN_KEY,
    [string]$AllowedHttpOrigins = '',
    [string]$AllowedModelOrigins = ''
)
. "$PSScriptRoot\x64-common.ps1"
Assert-Docker $Isolation
Assert-Sdk
$state = Get-DedicatedDirectory $StatePath
$published = Get-DedicatedDirectory $PublishedPath
Assert-SeparatePaths $state $published $SourceDatabase
$adminKeyFile = Join-Path $state '.legacyai-admin-key'
if (-not $AdminKey -and (Test-Path -LiteralPath $adminKeyFile)) { $AdminKey = (Get-Content -LiteralPath $adminKeyFile -Raw).Trim() }
Assert-AdminKey $AdminKey
$configKey = Get-ConfigKey $state
$existing = & docker container ls -a --filter "name=^/$ContainerName`$" --format '{{.Names}}'
Assert-NativeSuccess 'Checking existing container'
if ($existing) { throw "Container $ContainerName already exists. Use stop.ps1 then uninstall.ps1 before recreating; state is preserved." }
$publisherStarted = $false
$containerCreated = $false
$previousKey = $env:LEGACYAI_ADMIN_KEY
$previousConfigKey = $env:LEGACYAI_CONFIG_KEY
try {
    if ($SourceDatabase) {
        Stop-Publisher $state
        & "$PSScriptRoot\publish-snapshot.ps1" -SourceDatabase $SourceDatabase -PublishedPath $published -Once
        $assembly = Join-Path $script:ProjectRoot '.deploy\publisher\LegacyAI.SnapshotPublisher.dll'
        $source = [IO.Path]::GetFullPath($SourceDatabase)
        $output = Join-Path $published 'published.db'
        $arguments = "`"$assembly`" --source `"$source`" --output `"$output`" --interval 5"
        $process = Start-Process -FilePath (Get-Command dotnet).Source -ArgumentList $arguments -PassThru -WindowStyle Hidden
        @{ pid = $process.Id; startedTicks = $process.StartTime.ToUniversalTime().Ticks.ToString(); assembly = $assembly } |
            ConvertTo-Json | Set-Content -LiteralPath (Join-Path $state '.legacyai-publisher.json') -Encoding UTF8
        $publisherStarted = $true
        Start-Sleep -Seconds 1
        if ($process.HasExited) { throw 'Snapshot publisher exited unexpectedly.' }
    }
    if (-not (Test-Path -LiteralPath (Join-Path $published 'published.db') -PathType Leaf)) {
        throw 'No published.db found. Publish an authorized snapshot first or explicitly supply -SourceDatabase.'
    }
    $env:LEGACYAI_ADMIN_KEY = $AdminKey
    $env:LEGACYAI_CONFIG_KEY = $configKey
    & docker run --detach --name $ContainerName --isolation $Isolation --restart unless-stopped `
        --publish "127.0.0.1:${Port}:8080" `
        --mount "type=bind,source=$state,target=C:\state" `
        --mount "type=bind,source=$published,target=C:\sources,readonly" `
        --env LEGACYAI_ADMIN_KEY --env LEGACYAI_CONFIG_KEY --env 'LEGACYAI_STATE=C:\state' --env 'LEGACYAI_ALLOWED_ROOTS=C:\sources' `
        --env "LEGACYAI_ALLOWED_HTTP_ORIGINS=$AllowedHttpOrigins" --env "LEGACYAI_ALLOWED_MODEL_ORIGINS=$AllowedModelOrigins" $Image | Out-Null
    Assert-NativeSuccess 'Starting Windows container'
    $containerCreated = $true
    Assert-Container $ContainerName $state $published $Port
    $ready = $false
    for ($attempt = 0; $attempt -lt 30; $attempt++) {
        try {
            $health = Invoke-RestMethod -Uri "http://127.0.0.1:$Port/health/ready" -TimeoutSec 3
            if ($health.status -ne 'ready') { throw 'Service is not initialized.' }
            Invoke-RestMethod -Uri "http://127.0.0.1:$Port/api/config" -Headers @{ 'X-LegacyAI-Key' = $AdminKey } -TimeoutSec 3 | Out-Null
            $ready = $true
            break
        } catch { Start-Sleep -Seconds 2 }
    }
    if (-not $ready) { throw 'Service readiness timed out; inspect docker logs. Verify ContainerUser permissions without broadening source ACLs.' }
    Set-Content -LiteralPath $adminKeyFile -Value $AdminKey -Encoding ASCII -NoNewline
    Save-Deployment @{ containerName = $ContainerName; image = $Image; statePath = $state; publishedPath = $published; port = $Port; isolation = $Isolation }
    Write-Host "Ready: http://127.0.0.1:$Port . Enter the admin key in the dashboard. No source database is mounted."
} catch {
    if ($containerCreated) { & docker rm --force $ContainerName | Out-Null }
    if ($publisherStarted) { Stop-Publisher $state }
    throw
} finally {
    $env:LEGACYAI_ADMIN_KEY = $previousKey
    $env:LEGACYAI_CONFIG_KEY = $previousConfigKey
}
