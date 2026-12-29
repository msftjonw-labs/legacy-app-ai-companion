[CmdletBinding()]
param()
. "$PSScriptRoot\x64-common.ps1"
$deployment = Read-Deployment
$christmas = Get-Date -Year (Get-Date).Year -Month 12 -Day 25 -Hour 18 -Minute 0 -Second 0
Write-Host "Dashboard: http://127.0.0.1:$($deployment.port)"
Write-Host "Select the calendar week containing $($christmas.ToString('yyyy-MM-dd'))."
Write-Host '1. Confirm baseline actual data: 34 covers, 3 servers, 4 required, steak potential demand 17 of 20.'
Write-Host '2. Add eight guests at 18:00 December 25 in the standalone restaurant app.'
Write-Host '3. Allow publisher + polling + dashboard refresh; confirm 42 covers, 5 required, shortfall 2; steak demand 21, shortage 1.'
Write-Host '4. Stop LegacyAI; verify independent reservations/staff/inventory CRUD still works.'
Write-Host '5. Recreate with identical persisted directories/keys, resume publishing and confirm reconciliation.'
Write-Host '6. Test an authorized real model outage; deterministic findings must remain, with explanation unavailable.'
Write-Host 'These are operator verification steps, not assertions that this machine passed them.'
