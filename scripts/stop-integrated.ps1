param([string]$ContainerName = 'legacyai-integrated', [string]$StatePath)
. (Join-Path $PSScriptRoot 'integrated-common.ps1')
Assert-IntegratedDocker
Assert-OwnedIntegratedContainer $ContainerName
& docker stop --time 45 $ContainerName
Assert-NativeSuccess 'Stopping the complete inference and adapter lifecycle'
if (-not $StatePath) { $StatePath = Join-Path $script:ProjectRoot '.state\integrated' }
Stop-RecordedProcess (Join-Path ([IO.Path]::GetFullPath($StatePath)) '.legacyai-bridge.json')
Write-Host 'Inference and adapter stopped together. The restaurant app and database remain operational.'
