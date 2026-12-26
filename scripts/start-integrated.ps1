param(
    [uri]$SourceEndpoint,
    [ValidateRange(1024,65535)][int]$DataPort = 5091,
    [string]$StatePath,
    [string]$Image = 'legacyai-integrated:arm64',
    [string]$ContainerName = 'legacyai-integrated'
)
. (Join-Path $PSScriptRoot 'integrated-common.ps1')
if (-not $StatePath) { $StatePath = Join-Path $script:ProjectRoot '.state\integrated' }
Assert-IntegratedDocker
$state = Get-IntegratedState $StatePath
$data = Get-IntegratedKey $state '.data-key'
$gateway = Get-IntegratedGateway
if (-not $SourceEndpoint) { $SourceEndpoint = [uri]"http://${gateway}:$DataPort/snapshot" }
if ($SourceEndpoint.Scheme -ne 'http' -or $SourceEndpoint.Host -ne $gateway -or
    $SourceEndpoint.AbsolutePath -ne '/snapshot' -or $SourceEndpoint.UserInfo -or $SourceEndpoint.Query -or $SourceEndpoint.Fragment) {
    throw "Use the explicitly bound Docker host interface: http://${gateway}:5091/snapshot (or your configured data port)."
}
$owned = & docker ps -a --filter "name=^/$ContainerName`$" --format '{{.Names}}'
Assert-NativeSuccess 'Checking the requested container name'
if ($owned) {
    Assert-OwnedIntegratedContainer $ContainerName
    $running = & docker inspect $ContainerName --format '{{.State.Running}}'
    Assert-NativeSuccess 'Checking the owned container lifecycle'
    if ($running -eq 'true') { throw 'Stop the existing AI lifecycle with stop-integrated.ps1 before recreating it.' }
    & docker rm $ContainerName
    Assert-NativeSuccess 'Replacing the stopped task-owned container'
}
Start-IntegratedBridge $state $SourceEndpoint.GetLeftPart([UriPartial]::Authority) $data
$previousData = $env:LEGACYAI_DATA_KEY
try {
    $env:LEGACYAI_DATA_KEY = $data
    & docker run -d --name $ContainerName --label com.legacyai.mode=integrated-arm64 --isolation hyperv --memory 8g --network nat --env LEGACYAI_DATA_KEY --env "LEGACYAI_DATA_ENDPOINT=$($SourceEndpoint.AbsoluteUri)" $Image
    Assert-NativeSuccess 'Starting the combined local inference and adapter container'
} finally {
    $env:LEGACYAI_DATA_KEY = $previousData
}
$origin = Wait-IntegratedReady $ContainerName $state
Write-Host "Local Phi and on-demand adapter ready. Open $origin in your browser (private Docker network; no published host port)."
Write-Host 'The companion connects automatically without a key. Keep its endpoint private; data-access permission prompts still apply.'
