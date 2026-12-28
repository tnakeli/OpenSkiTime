#Requires -Version 7.0
[CmdletBinding()]
param([Parameter(Mandatory)][string] $Installer, [Parameter(Mandatory)][string] $Version, [switch] $VerifySignatures)
$ErrorActionPreference = 'Stop'
if ($env:GITHUB_ACTIONS -ne 'true' -or !$env:RUNNER_TEMP) { throw 'Installer acceptance runs only on an ephemeral GitHub Windows runner.' }
$installerPath = [IO.Path]::GetFullPath($Installer)
if (!(Test-Path -LiteralPath $installerPath)) { throw 'Installer not found.' }
& (Join-Path $PSScriptRoot 'Assert-InstallerVersion.ps1') -Installer $installerPath -Version $Version
$directory = Join-Path $env:RUNNER_TEMP ('OpenSkiTime-installer-test-' + [guid]::NewGuid().ToString('N'))
function Run-Setup([string] $Executable, [string[]] $Arguments) {
    $process = Start-Process -FilePath $Executable -ArgumentList $Arguments -WindowStyle Hidden -Wait -PassThru
    try { if ($process.ExitCode -ne 0) { throw 'Installer/uninstaller acceptance failed.' } }
    finally { $process.Dispose() }
}
$arguments = @('/VERYSILENT','/SUPPRESSMSGBOXES','/NORESTART','/NOICONS','/TASKS=',"/DIR=`"$directory`"")
Run-Setup $installerPath $arguments
if (!(Test-Path -LiteralPath (Join-Path $directory 'OpenSkiTime.Desktop.exe'))) { throw 'Desktop was not installed.' }
& (Join-Path $PSScriptRoot 'Test-WindowsPackage.ps1') -PackageDirectory $directory
& (Join-Path $PSScriptRoot 'Test-WindowsRace.ps1') -PackageDirectory $directory
if ($VerifySignatures) {
    # The uninstaller exists only after installation; Inno Setup signed it while compiling the installer.
    Import-Module (Join-Path $PSScriptRoot 'WindowsSigning.psm1') -Force
    Assert-OpenSkiTimeSignature (@(Get-OpenSkiTimeBinaries $directory | ForEach-Object FullName) + (Join-Path $directory 'unins000.exe'))
}
# A file not supplied by the installer must survive both reinstall and uninstall.
$sentinel = Join-Path $directory 'synthetic-user-data.txt'
Set-Content -LiteralPath $sentinel -Value 'Synthetic preservation check'
# Hold an actual initialized MCP connection across the reinstall. The client must be able to
# finish its session, and the next client must find the new executable in its usual place.
$cli = Join-Path $directory 'Cli/openskitime.exe'
$start = [Diagnostics.ProcessStartInfo]::new($cli, 'mcp')
$start.UseShellExecute = $false
$start.CreateNoWindow = $true
$start.RedirectStandardInput = $start.RedirectStandardOutput = $true
$mcp = [Diagnostics.Process]::Start($start)
try {
    $mcp.StandardInput.WriteLine('{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2025-11-25","capabilities":{},"clientInfo":{"name":"installer","version":"1"}}}')
    $ready = $mcp.StandardOutput.ReadLineAsync().WaitAsync([TimeSpan]::FromSeconds(30)).GetAwaiter().GetResult() | ConvertFrom-Json
    if (!$ready.result.serverInfo) { throw 'The installed MCP server did not start.' }
    $mcp.StandardInput.WriteLine('{"jsonrpc":"2.0","method":"notifications/initialized"}')
    Run-Setup $installerPath $arguments
    $mcp.StandardInput.WriteLine('{"jsonrpc":"2.0","id":2,"method":"tools/list","params":{}}')
    $listed = $mcp.StandardOutput.ReadLineAsync().WaitAsync([TimeSpan]::FromSeconds(30)).GetAwaiter().GetResult() | ConvertFrom-Json
    if ('status' -notin $listed.result.tools.name) { throw 'Reinstall interrupted the MCP session.' }
    $command = & $cli describe app.status --json | ConvertFrom-Json
    if ($LASTEXITCODE -ne 0 -or $command.name -ne 'app.status') { throw 'Cannot run the replacement CLI.' }
} finally {
    $mcp.StandardInput.Close()
    if (!$mcp.WaitForExit(10000)) { $mcp.Kill() }
    $mcp.Dispose()
}
if ((Get-Content -LiteralPath $sentinel -Raw).Trim() -ne 'Synthetic preservation check') { throw 'Reinstall changed user data.' }

# The restart-to-update path, with the arguments the desktop passes (UpdateRestart.cs). A short
# synthetic process stands in for the desktop that must exit first.
function Get-AfterUpdateDesktop {
    Get-CimInstance Win32_Process -Filter "Name = 'OpenSkiTime.Desktop.exe'" |
        Where-Object { $_.CommandLine -like '*--after-update*' -and $_.ExecutablePath -like "$directory*" }
}
$updateArguments = $arguments + @('/UPDATE=1')
# Start-Process -Wait waits for the whole process tree, and a successful update starts the desktop:
# wait for setup itself only, with a bound, and return its exit code.
function Invoke-UpdateSetup([string[]] $Arguments) {
    $setup = Start-Process -FilePath $installerPath -ArgumentList $Arguments -WindowStyle Hidden -PassThru
    try {
        if (!$setup.WaitForExit(300000)) { $setup.Kill(); throw 'The update setup did not finish in time.' }
        return $setup.ExitCode
    } finally { $setup.Dispose() }
}
$log = Join-Path $env:RUNNER_TEMP ('OpenSkiTime-update-' + [guid]::NewGuid().ToString('N') + '.log')
$waiting = Start-Process -FilePath 'pwsh' -ArgumentList @('-NoProfile','-Command','Start-Sleep -Seconds 8') -WindowStyle Hidden -PassThru
try {
    if ((Invoke-UpdateSetup ($updateArguments + @("/LOG=`"$log`"", "/WAITPID=$($waiting.Id)"))) -ne 0) { throw 'The update failed.' }
    if (!$waiting.HasExited) { throw 'The update installed before the waiting process exited.' }
} finally { if (!$waiting.HasExited) { $waiting.Kill() }; $waiting.Dispose() }
if (!(Test-Path -LiteralPath $log)) { throw 'The update did not write the installer log.' }
if (Get-ChildItem -LiteralPath (Split-Path $cli) -Filter 'openskitime.exe.previous-*') { throw 'Update left a retired CLI behind.' }
$deadline = (Get-Date).AddSeconds(30)
while (!($started = Get-AfterUpdateDesktop) -and (Get-Date) -lt $deadline) { Start-Sleep -Milliseconds 500 }
if (!$started) { throw 'The update did not restart the desktop with --after-update.' }
$started | ForEach-Object { Stop-Process -Id $_.ProcessId -Force -ErrorAction SilentlyContinue }
Start-Sleep -Seconds 2

# A desktop that does not exit in time: setup stops without installing or starting anything.
$stuck = Start-Process -FilePath 'pwsh' -ArgumentList @('-NoProfile','-Command','Start-Sleep -Seconds 120') -WindowStyle Hidden -PassThru
try {
    if ((Invoke-UpdateSetup ($updateArguments + @("/WAITPID=$($stuck.Id)"))) -eq 0) { throw 'The update installed although the desktop was still running.' }
} finally { if (!$stuck.HasExited) { $stuck.Kill() }; $stuck.Dispose() }
if (Get-AfterUpdateDesktop) { throw 'A refused update started the desktop.' }

Run-Setup (Join-Path $directory 'unins000.exe') @('/VERYSILENT','/SUPPRESSMSGBOXES','/NORESTART')
if (!(Test-Path -LiteralPath $sentinel)) { throw 'Uninstall removed an unrelated user file.' }
if (Test-Path -LiteralPath (Join-Path $directory 'OpenSkiTime.Desktop.exe')) { throw 'Uninstall left the application installed.' }
if (Test-Path -LiteralPath $cli) { throw 'Uninstall left the CLI installed.' }
Write-Host "Installer check passed: install,$(if ($VerifySignatures) { ' signatures,' }) self-contained processes, reinstall, restart-to-update (wait, log, --after-update, refusal) and user-file preservation on uninstall."
# Leave the small synthetic sentinel for the ephemeral runner to clean up. No recursive deletion is needed.
