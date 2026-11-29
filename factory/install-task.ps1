#Requires -Version 7.2
<#
.SYNOPSIS
    Shows, and with -Register creates, the Windows scheduled task that runs the factory.

.DESCRIPTION
    The task starts the deployed factory at logon of the current user and restarts it after a
    failure. Without -Register the script only prints what it would do. Register it only after
    `factory.py doctor --isolation` passes and you want continuous operation.
#>
param(
    [string] $FactoryHome = 'C:\OpenSkiTimeFactory',
    [string] $Python = 'py.exe',
    [switch] $Register
)
$ErrorActionPreference = 'Stop'
# The task resolves app\current.txt each time it starts, so `factory.py deploy` followed by a
# restart runs the new version without registering the task again.
$launcher = @"
`$root = '$FactoryHome'
`$current = (Get-Content (Join-Path `$root 'app\current.txt') -Raw).Trim()
& '$Python' -3.12 (Join-Path `$root "app\`$current\factory.py") --config (Join-Path `$root 'config.toml') start
exit `$LASTEXITCODE
"@
$encoded = [Convert]::ToBase64String([Text.Encoding]::Unicode.GetBytes($launcher))
$arguments = "-NoProfile -NonInteractive -ExecutionPolicy Bypass -EncodedCommand $encoded"
Write-Host "Task 'OpenSkiTime Factory' runs:"
Write-Host $launcher
if (-not $Register) { Write-Host 'Dry run. Add -Register to create the task.'; return }
$action = New-ScheduledTaskAction -Execute 'pwsh.exe' -Argument $arguments -WorkingDirectory $FactoryHome
$trigger = New-ScheduledTaskTrigger -AtLogOn -User "$env:USERDOMAIN\$env:USERNAME"
$settings = New-ScheduledTaskSettingsSet -RestartCount 3 -RestartInterval (New-TimeSpan -Minutes 5) `
    -ExecutionTimeLimit ([TimeSpan]::Zero) -MultipleInstances IgnoreNew -StartWhenAvailable `
    -DontStopIfGoingOnBatteries -AllowStartIfOnBatteries
Register-ScheduledTask -TaskName 'OpenSkiTime Factory' -Action $action -Trigger $trigger -Settings $settings `
    -Description 'OpenSkiTime factory orchestrator (stop with factory.py stop)' | Out-Null
Write-Host 'Registered. Stop the factory with: factory.py stop'
