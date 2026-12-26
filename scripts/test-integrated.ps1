[CmdletBinding()]
param(
    [string]$StatePath,
    [string]$ContainerName = 'legacyai-integrated',
    [string]$RegistrationId,
    [switch]$ExerciseOutage,
    [string]$DisposableLegacyDatabase,
    [string]$LegacyApplicationPath
)
. (Join-Path $PSScriptRoot 'integrated-common.ps1')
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
$today = [TimeZoneInfo]::ConvertTimeBySystemTimeZoneId([DateTimeOffset]::UtcNow, 'Pacific Standard Time').Date
$date = $today.ToString('yyyy-MM-dd')
$body = @{ version = 1; applicationId = 'restaurant'; registrationId = $RegistrationId; date = $date; endDate = $date; query = 'What staffing, reservation and inventory risks are there next four weeks?' } | ConvertTo-Json
$result = Invoke-RestMethod "$origin/api/analysis" -Method Post -Headers $headers -ContentType 'application/json' -Body $body -TimeoutSec 160
if ($result.rangeStart -ne $date -or $result.rangeEnd -ne $today.AddDays(27).ToString('yyyy-MM-dd') -or
    $result.explanationStatus -ne 'available' -or [string]::IsNullOrWhiteSpace($result.explanation) -or
    $result.explanation -match '\d' -or $result.explanation.TrimEnd() -notmatch '[.!?]$') {
    throw 'Expected the exact twenty-eight-day range and a real bounded Phi explanation without numeric inventions.'
}
$gateway = Get-IntegratedGateway
$endpoint = & docker inspect $ContainerName --format '{{range .Config.Env}}{{println .}}{{end}}' |
    Where-Object { $_ -like 'LEGACYAI_DATA_ENDPOINT=*' }
Assert-NativeSuccess 'Reading the configured private bridge origin'
$bridge = ([uri]$endpoint.Substring('LEGACYAI_DATA_ENDPOINT='.Length)).GetLeftPart([UriPartial]::Authority)
$dataKey = Get-IntegratedKey $state '.data-key'
$snapshot = Invoke-RestMethod "$bridge/snapshot?id=$RegistrationId" -Headers @{ Authorization = "Bearer $dataKey" } -TimeoutSec 10
$bookings = @($snapshot.Reservations | Where-Object { $_.StartsAt.Substring(0,10) -ge $result.rangeStart -and $_.StartsAt.Substring(0,10) -le $result.rangeEnd })
$guests = ($bookings | ForEach-Object { [int]$_.Guests } | Measure-Object -Sum).Sum
if ($result.reservations -ne $bookings.Count -or $result.guests -ne $guests) { throw 'Reservation quantities do not match current source records.' }
foreach ($row in $result.dailyInventory) {
    $dailyGuests = (@($bookings | Where-Object { $_.StartsAt.Substring(0,10) -eq $row.date }) | ForEach-Object { [int]$_.Guests } | Measure-Object -Sum).Sum
    $stock = @($snapshot.InventoryItems | Where-Object { $_.Name -eq $row.ingredient -and $_.Date -eq $row.date })
    if ($stock.Count -eq 1) {
        $required = [decimal]$dailyGuests * [decimal]$stock[0].UnitsPerCover
        $available = [decimal]$stock[0].Quantity
        if ([decimal]$row.required -ne $required -or [decimal]$row.available -ne $available -or
            [decimal]$row.shortfall -ne [Math]::Max([decimal]0, $required - $available)) { throw 'Daily inventory differs from independent source calculations.' }
    }
}
Write-Host 'PASS: key-free API, rejected cross-site requests, registered source, exact natural-language range, current reservation counts, daily inventory quantities and real local Phi.'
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
