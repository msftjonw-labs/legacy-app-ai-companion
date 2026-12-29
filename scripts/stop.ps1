[CmdletBinding()]
param()
. "$PSScriptRoot\x64-common.ps1"
Assert-WindowsAmd64
$deployment = Read-Deployment
try {
    & docker stop $deployment.containerName
    Assert-NativeSuccess 'Stopping LegacyAI container'
} finally { Stop-Publisher $deployment.statePath }
Write-Host 'Container and optional publisher stopped. Legacy application and persisted data are untouched.'
