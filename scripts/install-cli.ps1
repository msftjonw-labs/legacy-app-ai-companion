param([switch]$CheckOnly)
. (Join-Path $PSScriptRoot 'x64-common.ps1')
$cli = Join-Path $script:ProjectRoot 'legacyai.cmd'
if (-not (Test-Path -LiteralPath $cli -PathType Leaf)) { throw "CLI launcher is missing: $cli" }
$entry = [IO.Path]::GetFullPath($script:ProjectRoot).TrimEnd('\')
$registryPath = 'SYSTEM\CurrentControlSet\Control\Session Manager\Environment'
$registry = [Microsoft.Win32.Registry]::LocalMachine.OpenSubKey($registryPath)
try {
    $path = [string]$registry.GetValue('Path', '', [Microsoft.Win32.RegistryValueOptions]::DoNotExpandEnvironmentNames)
} finally { $registry.Dispose() }
$present = @($path.Split(';') | Where-Object {
    [Environment]::ExpandEnvironmentVariables($_).Trim().Trim('"').TrimEnd('\') -ieq $entry
}).Count -gt 0
if (-not $present) {
    $principal = New-Object Security.Principal.WindowsPrincipal([Security.Principal.WindowsIdentity]::GetCurrent())
    if (-not $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
        throw 'Adding LegacyAI to all-users system PATH requires administrator permission. Open PowerShell as administrator and rerun installation. No automatic elevation or current-user fallback is performed.'
    }
}
if ($CheckOnly) { return }
if (-not $present) {
    $registry = [Microsoft.Win32.Registry]::LocalMachine.OpenSubKey($registryPath, $true)
    try {
        $updated = if ([string]::IsNullOrEmpty($path)) { $entry } else { $path.TrimEnd(';') + ';' + $entry }
        $registry.SetValue('Path', $updated, [Microsoft.Win32.RegistryValueKind]::ExpandString)
        if ([string]$registry.GetValue('Path', '', [Microsoft.Win32.RegistryValueOptions]::DoNotExpandEnvironmentNames) -cne $updated) {
            throw 'System PATH write could not be verified.'
        }
    } finally { $registry.Dispose() }
}
if (-not @($env:Path.Split(';') | Where-Object { $_.Trim().Trim('"').TrimEnd('\') -ieq $entry }).Count) {
    $env:Path = $env:Path.TrimEnd(';') + ';' + $entry
}
if (-not ('LegacyAI.EnvironmentNotification' -as [type])) {
    Add-Type -TypeDefinition @'
using System;
using System.Runtime.InteropServices;
namespace LegacyAI {
    public static class EnvironmentNotification {
        [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        public static extern IntPtr SendMessageTimeout(IntPtr window, uint message, UIntPtr wParam,
            string lParam, uint flags, uint timeout, out UIntPtr result);
    }
}
'@
}
$result = [UIntPtr]::Zero
if ([LegacyAI.EnvironmentNotification]::SendMessageTimeout([IntPtr]0xffff, 0x1a, [UIntPtr]::Zero, 'Environment', 2, 5000, [ref]$result) -eq [IntPtr]::Zero) {
    Write-Warning 'System PATH is saved, but environment-change notification was not confirmed. Sign out and back in if a new terminal cannot find legacyai.'
}
Write-Host "LegacyAI CLI installed on all-users system PATH: $entry"
Write-Host 'Open a new terminal and run: legacyai start | legacyai stop | legacyai restart'
