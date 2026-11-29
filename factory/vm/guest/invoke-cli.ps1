#Requires -Version 7.2
# Runs one agent CLI with an argument array (no shell string parsing). Called by run-agent.ps1.
#
# npm installs command-line tools as .cmd batch shims. Arguments passed through cmd.exe lose
# their quoting (JSON schemas, empty strings), so an npm tool is started through its PowerShell
# shim (.ps1), which hands the arguments to node.exe directly. Native executables run as is.
param([Parameter(Mandatory)] [string] $CliFile)
$cli = Get-Content -LiteralPath $CliFile -Raw | ConvertFrom-Json
$PSNativeCommandArgumentPassing = 'Standard'
$arguments = @($cli.args | ForEach-Object { [string]$_ })
$command = Get-Command -Name $cli.exe -CommandType Application, ExternalScript -ErrorAction Stop |
    Select-Object -First 1
$path = $command.Source
if ($path -match '\.(cmd|bat)$') {
    $shim = [IO.Path]::ChangeExtension($path, '.ps1')
    if (-not (Test-Path -LiteralPath $shim)) {
        throw "$($cli.exe) is a batch shim without a PowerShell shim; its arguments cannot be passed safely"
    }
    $path = $shim
}
& $path @arguments
exit $LASTEXITCODE
