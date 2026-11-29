#Requires -Version 7.2
# Runs one agent CLI with an argument array (no shell string parsing). Called by run-agent.ps1.
param([Parameter(Mandatory)] [string] $CliFile)
$cli = Get-Content -LiteralPath $CliFile -Raw | ConvertFrom-Json
$PSNativeCommandArgumentPassing = 'Standard'
& $cli.exe @($cli.args)
exit $LASTEXITCODE
