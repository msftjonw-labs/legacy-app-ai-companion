[CmdletBinding()]
param(
    [string]$StatePath,
    [string]$ContainerName = 'legacyai-integrated',
    [string]$RegistrationId,
    [switch]$ExerciseOutage,
    [string]$DisposableLegacyDatabase,
    [string]$LegacyApplicationPath
)
. (Join-Path $PSScriptRoot 'arm64-common.ps1')
if ($ExerciseOutage -and (-not $DisposableLegacyDatabase -or -not $LegacyApplicationPath)) {
    throw '-ExerciseOutage requires an external -LegacyApplicationPath and an explicitly disposable -DisposableLegacyDatabase.'
}
if (-not $StatePath) { $StatePath = Join-Path $script:ProjectRoot '.state\integrated' }
Assert-IntegratedDocker
Assert-OwnedIntegratedContainer $ContainerName
$state = Get-IntegratedState $StatePath
$origin = (Get-Content -LiteralPath (Join-Path $state '.ai-endpoint') -Raw).Trim()
$headers = @{}
function Assert-HttpStatus([string]$Uri, [int]$Status, [hashtable]$Headers = @{}, [string]$Body) {
    try {
        if ($Body) { Invoke-WebRequest -UseBasicParsing $Uri -Method Post -Headers $Headers -ContentType 'application/json' -Body $Body -TimeoutSec 10 | Out-Null }
        else { Invoke-WebRequest -UseBasicParsing $Uri -Headers $Headers -TimeoutSec 10 | Out-Null }
    } catch [System.Net.WebException] {
        if ($_.Exception.Response -and [int]$_.Exception.Response.StatusCode -eq $Status) { return }
        throw
    }
    throw "Expected HTTP $Status from $Uri."
}
Assert-HttpStatus "$origin/api/registrations" 403 @{ Origin = 'https://example.com' }
Assert-HttpStatus "$origin/api/registrations/$RegistrationId/authorize" 403 @{ 'Sec-Fetch-Site' = 'cross-site' } '{}'
Assert-HttpStatus "$origin/api/analysis" 400 $headers '{"version":2,"applicationId":"restaurant","date":"2026-12-25"}'
$registrations = Invoke-RestMethod "$origin/api/registrations" -Headers $headers -TimeoutSec 10
if (-not $RegistrationId) {
    if ($registrations.Count -ne 1 -or $registrations[0].status -ne 'Ready') {
        throw 'Complete permission prompts in the companion webpage and supply the selected -RegistrationId. Tests never grant application access automatically.'
    }
    $RegistrationId = $registrations[0].id
}
$selected = @($registrations | Where-Object id -eq $RegistrationId)
if ($selected.Count -ne 1 -or $selected[0].status -ne 'Ready') { throw 'Selected registration must be ready.' }
$capability = Invoke-RestMethod "$origin/api/analysis/capabilities" -Headers $headers -TimeoutSec 10
if (-not $capability.ready -or -not $capability.onDemand) { throw 'Real local model is not ready.' }
$gateway = Get-IntegratedGateway
$endpoint = & docker inspect $ContainerName --format '{{range .Config.Env}}{{println .}}{{end}}' |
    Where-Object { $_ -like 'LEGACYAI_DATA_ENDPOINT=*' }
Assert-NativeSuccess 'Reading the configured private bridge origin'
$bridge = ([uri]$endpoint.Substring('LEGACYAI_DATA_ENDPOINT='.Length)).GetLeftPart([UriPartial]::Authority)
$dataKey = Get-IntegratedKey $state '.data-key'
$bridgeHeaders = @{ Authorization = "Bearer $dataKey" }
$schema = Invoke-RestMethod "$bridge/registrations/$RegistrationId/schema" -Headers $bridgeHeaders -TimeoutSec 30
$collection = @($schema.collections.PSObject.Properties | Where-Object { @($_.Value).Count -gt 0 } | Select-Object -First 1)
if ($collection.Count -ne 1) { throw 'Registered source needs one nonempty tabular schema for this check.' }
$name = $collection[0].Name
$body = @{ version = 1; applicationId = 'general'; registrationId = $RegistrationId;
    query = "Count all rows in collection '$name'. Name the output RowCount. Do not filter or group." } | ConvertTo-Json
$result = Invoke-RestMethod "$origin/api/analysis" -Method Post -Headers $headers -ContentType 'application/json' -Body $body -TimeoutSec 160
if ($result.status -ne 'completed' -or $result.plan.collection -ne $name -or @($result.plan.measures).Count -ne 1 -or
    $result.plan.measures[0].operation -ne 'count' -or @($result.plan.filters).Count -ne 0 -or
    @($result.plan.groupBy).Count -ne 0 -or @($result.rows).Count -ne 1) {
    throw 'Real local Phi did not produce the required validated unfiltered row-count plan.'
}
$snapshot = Invoke-RestMethod "$bridge/registrations/$RegistrationId/tabular" -Method Post -Headers $bridgeHeaders `
    -ContentType 'application/json' -Body ($result.plan | ConvertTo-Json -Depth 10) -TimeoutSec 30
$outputName = $result.plan.measures[0].name
if ([int]$result.rows[0].$outputName -ne @($snapshot.rows).Count) {
    throw 'Calculated count differs from the current authorized snapshot. Source may have changed; retry.'
}
Write-Host 'PASS: key-free API, cross-site rejection, generic registered source, real local Phi plan, and independently checked row count.'
if ($ExerciseOutage) {
    if (-not $DisposableLegacyDatabase) { throw 'Specify an explicitly disposable database for outage CRUD verification.' }
    $application = (Resolve-Path -LiteralPath $LegacyApplicationPath -ErrorAction Stop).Path
    $assembly = [IO.Path]::ChangeExtension($application, '.dll')
    $before = (Get-FileHash -LiteralPath $assembly -Algorithm SHA256).Hash
    $image = & docker inspect $ContainerName --format '{{.Config.Image}}'
    Assert-NativeSuccess 'Reading the owned image identity'
    & (Join-Path $PSScriptRoot 'stop-integrated.ps1') -ContainerName $ContainerName -StatePath $state
    try {
        & $application --db ([IO.Path]::GetFullPath($DisposableLegacyDatabase)) --verify-crud
        Assert-NativeSuccess 'Standalone real CRUD with container and host bridge stopped'
        if ((Get-FileHash -LiteralPath $assembly -Algorithm SHA256).Hash -ne $before) { throw 'Restaurant binary changed during outage.' }
    } finally {
        & (Join-Path $PSScriptRoot 'start-integrated.ps1') -ContainerName $ContainerName -StatePath $state -Image $image -SourceEndpoint ([uri]"$bridge/snapshot")
    }
    $origin = (Get-Content -LiteralPath (Join-Path $state '.ai-endpoint') -Raw).Trim()
    $resumed = Invoke-RestMethod "$origin/api/registrations" -Headers $headers -TimeoutSec 10
    if (@($resumed | Where-Object { $_.id -eq $RegistrationId -and $_.status -eq 'Ready' }).Count -ne 1) { throw 'Registration/permission progress did not survive restart.' }
    Write-Host 'PASS: stopped complete AI lifecycle; standalone CRUD, integrity and unchanged binary; restarted real model and persistent registration.'
}
