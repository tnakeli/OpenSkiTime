#Requires -Version 7.2
<#
    Nightly golden refresh (runs as ostf-agent). Brings C:\ostf\work\repo to the master commit
    in the bundle, restores packages (phase 'restore', proxy profile 'restore': NuGet only) and
    builds the solution and the real-window suite in Release (phase 'build', no network). The
    host then replaces the 'clean' checkpoint with this state, so every later run starts from a
    built checkout and its builds are incremental. Only the trusted master branch runs here.
#>
param(
    [Parameter(Mandatory)] [ValidateSet('restore', 'build')] [string] $Phase,
    [Parameter(Mandatory)] [int] $TimeoutSeconds
)
$ErrorActionPreference = 'Stop'
$job = Get-Content -LiteralPath 'C:\ostf\in\job.json' -Raw | ConvertFrom-Json -AsHashtable
$out = 'C:\ostf\out'; $repo = 'C:\ostf\work\repo'; $log = Join-Path $out 'log.txt'

function Write-Log([string] $Message) { Add-Content -LiteralPath $log -Value $Message }
function Invoke-Native([string] $File, [string[]] $Arguments) {
    $stdout = "C:\ostf\work\warm-$Phase-out.txt"; $stderr = "C:\ostf\work\warm-$Phase-err.txt"
    $process = Start-Process -FilePath $File -ArgumentList $Arguments -WorkingDirectory $repo -PassThru `
        -NoNewWindow -RedirectStandardOutput $stdout -RedirectStandardError $stderr
    $finished = $process.WaitForExit($TimeoutSeconds * 1000)
    if (-not $finished) { & taskkill.exe /PID $process.Id /T /F | Out-Null }
    foreach ($file in $stdout, $stderr) { Get-Content -LiteralPath $file -Tail 100 | ForEach-Object { Write-Log "$_" } }
    $code = if ($finished) { $process.ExitCode } else { 124 }
    if ($code -ne 0) { throw "$File $($Arguments -join ' ') exited with $code" }
}

$code = 1
try {
    if ($Phase -eq 'restore') {
        if (Test-Path -LiteralPath (Join-Path $repo '.git')) {
            git -C $repo fetch --quiet --no-tags 'C:\ostf\in\repo.bundle' '+refs/heads/factory-bundle:refs/heads/factory-incoming' 2>&1 |
                ForEach-Object { Write-Log "$_" }
        }
        else {
            if (Test-Path -LiteralPath $repo) { Remove-Item -LiteralPath $repo -Recurse -Force }
            git clone --quiet --no-hardlinks 'C:\ostf\in\repo.bundle' $repo 2>&1 | ForEach-Object { Write-Log "$_" }
            git -C $repo remote remove origin 2>&1 | Out-Null
        }
        git -C $repo checkout --quiet -f -B master $job.head_sha 2>&1 | ForEach-Object { Write-Log "$_" }
        if ((git -C $repo rev-parse HEAD) -ne $job.head_sha) { throw 'the checkout is not at the requested commit' }
        # A full clean build every night; during the day builds are incremental on top of it.
        git -C $repo clean -fdxq 2>&1 | ForEach-Object { Write-Log "$_" }
        & 'C:\ostf\bin\offline-assets.ps1' -Repo $repo
        Invoke-Native 'dotnet' @('restore', 'OpenSkiTime.slnx')
        Invoke-Native 'dotnet' @('restore', 'tests/OpenSkiTime.Desktop.E2E')
    }
    else {
        Invoke-Native 'dotnet' @('build', 'OpenSkiTime.slnx', '-c', 'Release', '--no-restore', '-nodeReuse:false')
        Invoke-Native 'dotnet' @('build', 'tests/OpenSkiTime.Desktop.E2E', '-c', 'Release', '--no-restore', '-nodeReuse:false')
        # Build servers would otherwise be captured in the checkpoint holding files open.
        & dotnet build-server shutdown 2>&1 | Out-Null
    }
    $code = 0
}
catch {
    Write-Log "golden refresh error: $($_.Exception.Message)"
    $code = 1
}
exit $code
