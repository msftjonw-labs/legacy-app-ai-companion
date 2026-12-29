[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)][string]$StatePath,
    [ValidateSet('hyperv', 'process')][string]$Isolation = 'hyperv',
    [ValidatePattern('^[a-z0-9][a-z0-9._/:-]*$')][string]$Image = 'legacyai:local',
    [switch]$SkipPublisher
)
. "$PSScriptRoot\x64-common.ps1"
& (Join-Path $PSScriptRoot 'preflight.ps1') -Mode x64 -Output text -StatePath $StatePath
if ($LASTEXITCODE -eq 2) { throw 'Preflight checks failed. Resolve blockers and retry.' }
if ($LASTEXITCODE -ne 0) { throw 'Preflight checks did not complete successfully.' }
Assert-Docker $Isolation
Assert-Sdk
$state = Get-DedicatedDirectory $StatePath
$null = Get-ConfigKey $state -Create
Write-Warning 'The state directory contains the installation encryption key. Restrict its existing host ACLs to authorized operators/container access; scripts never change ACLs.'
Push-Location $script:ProjectRoot
try {
    & docker build --isolation $Isolation --file containers\Dockerfile --tag $Image .
    Assert-NativeSuccess 'Building Windows AMD64 image'
    if (-not $SkipPublisher) {
        & dotnet publish src\LegacyAI.SnapshotPublisher\LegacyAI.SnapshotPublisher.csproj -c Release -r win-x64 --self-contained false -o .deploy\publisher
        Assert-NativeSuccess 'Building optional host snapshot publisher'
    }
} finally { Pop-Location }
Write-Host 'Image built. No legacy application files or source permissions were changed.'
