[CmdletBinding()]
param(
    [string]$StatePath
)
. "$PSScriptRoot\x64-common.ps1"
if (-not $StatePath) { $StatePath = Join-Path $script:ProjectRoot '.state\native' }
$state = [IO.Path]::GetFullPath($StatePath)
Stop-RecordedProcess (Join-Path $state '.legacyai-native-service.json')
Stop-Publisher $state
Write-Host 'Native AI service and its publisher stopped. Restaurant app, source data, settings and shared Foundry daemon are untouched.'
