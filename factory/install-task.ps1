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
$current = (Get-Content (Join-Path $FactoryHome 'app\current.txt') -Raw).Trim()
$script = Join-Path $FactoryHome "app\$current\factory.py"
$config = Join-Path $FactoryHome 'config.toml'
$arguments = "-3.12 `"$script`" --config `"$config`" start"
Write-Host "Task 'OpenSkiTime Factory': $Python $arguments"
if (-not $Register) { Write-Host 'Dry run. Add -Register to create the task.'; return }
$action = New-ScheduledTaskAction -Execute $Python -Argument $arguments -WorkingDirectory $FactoryHome
$trigger = New-ScheduledTaskTrigger -AtLogOn -User "$env:USERDOMAIN\$env:USERNAME"
$settings = New-ScheduledTaskSettingsSet -RestartCount 3 -RestartInterval (New-TimeSpan -Minutes 5) `
    -ExecutionTimeLimit ([TimeSpan]::Zero) -MultipleInstances IgnoreNew -StartWhenAvailable `
    -DontStopIfGoingOnBatteries -AllowStartIfOnBatteries
Register-ScheduledTask -TaskName 'OpenSkiTime Factory' -Action $action -Trigger $trigger -Settings $settings `
    -Description 'OpenSkiTime factory orchestrator (stop with factory.py stop)' | Out-Null
Write-Host 'Registered. Stop the factory with: factory.py stop'
