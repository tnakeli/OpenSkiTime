#Requires -Version 7.2
<#
    Runs the real-window FlaUI end-to-end suite in the auto-logon interactive session of
    ostf-agent (a scheduled task with an interactive principal). Called by the host through the
    admin session after the test phase. The host has already switched the proxy to 'none'.
#>
param([Parameter(Mandatory)] [int] $TimeoutSeconds)
$ErrorActionPreference = 'Stop'
$name = 'OpenSkiTime factory E2E'
$resultFile = 'C:\ostf\work\e2e-result.json'
Remove-Item -LiteralPath $resultFile -ErrorAction SilentlyContinue
$action = New-ScheduledTaskAction -Execute 'C:\Program Files\PowerShell\7\pwsh.exe' `
    -Argument '-NoProfile -File C:\ostf\bin\e2e.ps1'
$principal = New-ScheduledTaskPrincipal -UserId 'ostf-agent' -LogonType Interactive -RunLevel Limited
Register-ScheduledTask -TaskName $name -Action $action -Principal $principal -Force | Out-Null
Start-ScheduledTask -TaskName $name
$deadline = (Get-Date).AddSeconds($TimeoutSeconds)
while ((Get-Date) -lt $deadline -and -not (Test-Path -LiteralPath $resultFile)) { Start-Sleep -Seconds 10 }
Stop-ScheduledTask -TaskName $name -ErrorAction SilentlyContinue
Unregister-ScheduledTask -TaskName $name -Confirm:$false
$result = if (Test-Path -LiteralPath $resultFile) { Get-Content -LiteralPath $resultFile -Raw | ConvertFrom-Json -AsHashtable } else { @{ exit_code = 124 } }
$verify = 'C:\ostf\out\verify.json'
$all = if (Test-Path -LiteralPath $verify) { Get-Content -LiteralPath $verify -Raw | ConvertFrom-Json -AsHashtable } else { @{} }
$e2e = @{ exit_code = [int]$result.exit_code; failure = [string]$result.failure }
if ($result.ContainsKey('baseline_exit_code')) {
    $e2e.baseline_exit_code = [int]$result.baseline_exit_code; $e2e.baseline_failure = [string]$result.baseline_failure
}
$all['e2e'] = $e2e
$all | ConvertTo-Json -Depth 5 | Set-Content -LiteralPath $verify
# The host decides from verify.json; a missing result is still a failure.
exit $(if (Test-Path -LiteralPath $resultFile) { 0 } else { 124 })
