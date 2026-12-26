param(
    [Parameter(Mandatory = $true)]
    [ValidateSet('start', 'stop', 'restart')]
    [string]$Action
)
. (Join-Path $PSScriptRoot 'integrated-common.ps1')
$name = 'legacyai-integrated'
$state = Join-Path $script:ProjectRoot '.state\integrated'
try {
    Assert-IntegratedDocker
    $existing = & docker ps -a --filter "name=^/$name`$" --format '{{.Names}}'
    Assert-NativeSuccess 'Checking the local inference service'
    if ($existing) { Assert-OwnedIntegratedContainer $name }
    if ($Action -in @('stop', 'restart')) {
        if ($existing) {
            & (Join-Path $PSScriptRoot 'stop-integrated.ps1') -ContainerName $name -StatePath $state
        } else {
            Stop-RecordedProcess (Join-Path $state '.legacyai-bridge.json')
            Write-Host 'Local inference service is already stopped.'
        }
        if ($Action -eq 'stop') { exit 0 }
    }
    $running = $false
    if ($existing) {
        $running = (& docker inspect $name --format '{{.State.Running}}') -eq 'true'
        Assert-NativeSuccess 'Checking the local inference lifecycle'
    }
    if (-not $running) {
        & (Join-Path $PSScriptRoot 'start-integrated.ps1') -ContainerName $name -StatePath $state
    }
    $origin = Wait-IntegratedReady $name $state
    $url = "$origin/companion/index.html"
    Write-Host "Opening $url in your default browser."
    Start-Process -FilePath $url -ErrorAction Stop
} catch {
    Write-Error -ErrorAction Continue "LegacyAI $Action failed: $($_.Exception.Message)"
    exit 1
}
