[CmdletBinding()]
param([switch]$RemoveImage)
. "$PSScriptRoot\x64-common.ps1"
Assert-WindowsAmd64
$deployment = Read-Deployment
Stop-Publisher $deployment.statePath
& docker rm --force $deployment.containerName
Assert-NativeSuccess 'Removing LegacyAI container'
if ($RemoveImage) {
    & docker image rm $deployment.image
    Assert-NativeSuccess 'Removing LegacyAI image'
}
Remove-Item -LiteralPath $script:DeploymentFile -Force
Write-Host "Preserved state: $($deployment.statePath)"
Write-Host "Preserved published snapshots: $($deployment.publishedPath)"
Write-Host 'Legacy application, live database, source ACLs and host publisher build are unchanged.'
