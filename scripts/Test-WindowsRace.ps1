#Requires -Version 7.3
# Exercise the packaged desktop and its CLI together, offline, using only a new synthetic event.
[CmdletBinding()]
param([Parameter(Mandatory)][string] $PackageDirectory)
$ErrorActionPreference = 'Stop'
$package = [IO.Path]::GetFullPath($PackageDirectory)
$cli = Join-Path $package 'Cli/openskitime.exe'
$desktop = Join-Path $package 'OpenSkiTime.Desktop.exe'
$local = [IO.Directory]::CreateTempSubdirectory('OpenSkiTime-test-race-').FullName
$file = Join-Path $local 'practice.ost'
$desktopError = Join-Path $local 'desktop.err'
$previousData = $env:OPENSKITIME_LOCAL_DATA
$previousManifest = $env:OPENSKITIME_UPDATE_MANIFEST
$app = $null

function Invoke-RaceCommand([string] $Command, [hashtable] $Fields = @{}) {
    $options = @('--instance', $instance, '--json')
    foreach ($pair in $Fields.GetEnumerator()) { $options += @(('--' + $pair.Key), [string]$pair.Value) }
    $reply = & $cli $Command @options | ConvertFrom-Json
    if ($LASTEXITCODE -ne 0 -or $reply.error -or $null -eq $reply.result) {
        throw "$Command failed in the synthetic race (CLI exit $LASTEXITCODE). $($reply.error.code) $($reply.error.message)"
    }
    return $reply
}

function Save-RaceChange([string] $Command, $Read, [hashtable] $Fields) {
    if (!$Read.basis) { throw "No basis for $Command." }
    $request = @{ 'request-id' = [guid]::NewGuid(); basis = $Read.basis } + $Fields
    $null = Invoke-RaceCommand $Command $request
}

try {
    $env:OPENSKITIME_LOCAL_DATA = (New-Item -ItemType Directory -Path (Join-Path $local 'settings')).FullName
    $env:OPENSKITIME_UPDATE_MANIFEST = 'off'
    $identity = [Security.Principal.WindowsIdentity]::GetCurrent()
    try {
        if ($identity.Owner -ne $identity.User) { Write-Host 'Testing the installed CLI with a Windows default owner different from the user.' }
    } finally { $identity.Dispose() }
    Set-Content -LiteralPath (Join-Path $env:OPENSKITIME_LOCAL_DATA 'ui-preferences.json') -Value '{"Version":1,"AiControl":true,"AiChanges":true}'
    $app = Start-Process -FilePath $desktop -WorkingDirectory $package -WindowStyle Hidden -PassThru -RedirectStandardError $desktopError
    # Discovery happens during window construction. Wait for a reply from that exact instance.
    # Only the first read can retry exit 5 (not_available). Never repeat a change.
    $deadline = [DateTimeOffset]::UtcNow.AddSeconds(45)
    $instance = $null
    do {
        if ($app.WaitForExit(250) -or [DateTimeOffset]::UtcNow -ge $deadline) { throw 'The packaged desktop did not become ready.' }
        if (!$instance) {
            $running = @((& $cli instances --json | ConvertFrom-Json) | Where-Object { $_.processId -eq $app.Id })
            if ($LASTEXITCODE -ne 0) { throw 'The packaged CLI could not list instances.' }
            if ($running.Count -ne 1) { continue }
            $instance = $running[0].instance
        }
        $status = & $cli app.status --instance $instance --json | ConvertFrom-Json
        if ($LASTEXITCODE -eq 5) { continue }
        if ($LASTEXITCODE -ne 0 -or $status.result.instance -ne $instance) { throw 'The packaged desktop returned an invalid initial status.' }
        break
    } while ($true)
    if ($status.result.series -or $status.result.access -ne 'change') { throw 'Expected an empty, isolated desktop.' }

    Save-RaceChange 'devices.configure' (Invoke-RaceCommand 'devices.list') @{
        assignments = '[{"role":"Start","source":"Simulator","channel":0},{"role":"Finish","source":"Simulator","channel":1}]'
    }
    $date = '2027-01-02'
    Save-RaceChange 'series.create' $status @{
        path = $file; name = 'Synthetic'; location = 'Test'; organizer = 'Club'; nation = 'FIN'
        'start-date' = $date; 'end-date' = $date; season = '2026/27'
    }
    if ((Invoke-RaceCommand 'app.status').result.series.file -ne $file) { throw 'Wrong event file.' }
    Save-RaceChange 'competitions.save' (Invoke-RaceCommand 'competitions.list') @{
        name = 'Training'; label = 'SL'; date = $date; discipline = 'Slalom'; type = 'Club'; runs = 1
    }
    Save-RaceChange 'competitors.save' (Invoke-RaceCommand 'series.show') @{
        surname = 'Example'; 'first-name' = 'Synthetic'; year = 2000; gender = 'Female'; competition = 'SL'; entered = 'true'
    }
    $run = @{ competition = 'SL'; run = 1 }
    Save-RaceChange 'startlists.prepare' (Invoke-RaceCommand 'startlists.preview' $run) $run
    $state = Invoke-RaceCommand 'timing.state' $run
    $run.list = $state.result.context.list
    Save-RaceChange 'timing.open' $state $run
    foreach ($position in @('start', 'finish')) {
        Save-RaceChange 'timing.resume' (Invoke-RaceCommand 'timing.state' $run) ($run + @{ position = $position })
    }
    foreach ($signal in @(@{position='start'; time='10:00:00.1234567'}, @{position='finish'; time='10:00:42.9876543'})) {
        Save-RaceChange 'timing.pulse' (Invoke-RaceCommand 'timing.state' $run) ($run + @{ role = 'A' } + $signal)
    }
    Save-RaceChange 'timing.stop' (Invoke-RaceCommand 'timing.state' $run) $run
    $status = Invoke-RaceCommand 'app.status'
    Save-RaceChange 'series.close' $status @{ series = $status.result.series.id }
    Save-RaceChange 'series.open' (Invoke-RaceCommand 'app.status') @{ path = $file }
    $rows = (Invoke-RaceCommand 'timing.ranking' $run).result.rows
    if ($rows.Count -ne 1 -or $rows[0].rank -ne 1 -or $rows[0].hundredths -ne 4286) {
        throw 'The installed application did not preserve the expected time and rank.'
    }
    Write-Host 'The installed desktop and CLI completed a simulated race and read the result after reopening.'
}
catch {
    if ($app -and $app.WaitForExit(1000)) {
        Write-Host "The packaged desktop exited with code $($app.ExitCode)."
        Get-Content -LiteralPath $desktopError -Tail 30 -ErrorAction SilentlyContinue | Write-Host
    }
    throw
}
finally {
    $env:OPENSKITIME_LOCAL_DATA = $previousData
    $env:OPENSKITIME_UPDATE_MANIFEST = $previousManifest
    if ($app) {
        if (!$app.HasExited -and (!$app.CloseMainWindow() -or !$app.WaitForExit(10000))) { $app.Kill(); $app.WaitForExit() }
        $app.Dispose()
    }
    if ([IO.Path]::GetDirectoryName($local) -eq [IO.Path]::TrimEndingDirectorySeparator([IO.Path]::GetTempPath()) -and
        [IO.Path]::GetFileName($local).StartsWith('OpenSkiTime-test-race-')) { Remove-Item -LiteralPath $local -Recurse -Force }
}
