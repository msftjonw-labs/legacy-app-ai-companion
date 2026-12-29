[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)][string]$SourceDatabase,
    [Parameter(Mandatory = $true)][string]$PublishedPath,
    [ValidateRange(2, 3600)][int]$Interval = 5,
    [switch]$Once
)
. "$PSScriptRoot\x64-common.ps1"
Assert-WindowsAmd64
$published = Get-DedicatedDirectory $PublishedPath
$source = [IO.Path]::GetFullPath($SourceDatabase)
if ((Test-Within $source $published) -or -not (Test-Path -LiteralPath $source -PathType Leaf)) {
    throw 'Source must exist and must be outside the dedicated published directory.'
}
$assembly = Join-Path $script:ProjectRoot '.deploy\publisher\LegacyAI.SnapshotPublisher.dll'
if (-not (Test-Path -LiteralPath $assembly)) { throw 'Build publisher with x64-install.ps1 first, or dotnet publish it to .deploy\publisher.' }
$arguments = @($assembly, '--source', $source, '--output', (Join-Path $published 'published.db'), '--interval', "$Interval")
if ($Once) { $arguments += '--once' }
& dotnet @arguments
Assert-NativeSuccess 'Publishing authorized SQLite snapshot'
