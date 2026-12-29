param(
    [Parameter(Mandatory = $true)]
    [ValidateSet('start', 'stop', 'restart', 'check', 'setup')]
    [string]$Action
)
. (Join-Path $PSScriptRoot 'arm64-common.ps1')
$name = 'legacyai-integrated'
$state = Join-Path $script:ProjectRoot '.state\integrated'
try {
    if ($Action -eq 'check') {
        & (Join-Path $PSScriptRoot 'preflight.ps1') -Mode arm64 -Output text
        exit $LASTEXITCODE
    }

    if ($Action -eq 'setup') {
        & (Join-Path $PSScriptRoot 'setup-host.ps1') -Mode arm64 -StatePath $state
        exit $LASTEXITCODE
    }

    if ($Action -eq 'start') {
        & (Join-Path $PSScriptRoot 'setup-host.ps1') -Mode arm64 -StatePath $state
        exit $LASTEXITCODE
    }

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
    if ($Action -eq 'restart') {
        & (Join-Path $PSScriptRoot 'setup-host.ps1') -Mode arm64 -StatePath $state
        exit $LASTEXITCODE
    }
} catch {
    Write-Error -ErrorAction Continue "LegacyAI $Action failed: $($_.Exception.Message)"
    exit 1
}
