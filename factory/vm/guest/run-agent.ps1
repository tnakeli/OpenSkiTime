#Requires -Version 7.2
<#
    Guest runner for agent roles (develop, review, triage, smoke). Runs as the standard user
    ostf-agent inside the disposable VM. Its outputs are untrusted data for the host: the host
    validates every byte, so this script only has to make honest runs convenient.
#>
param([Parameter(Mandatory)] [string] $JobFile)
$ErrorActionPreference = 'Stop'
$job = Get-Content -LiteralPath $JobFile -Raw | ConvertFrom-Json -AsHashtable
$in = 'C:\ostf\in'; $out = 'C:\ostf\out'; $work = 'C:\ostf\work'; $repo = Join-Path $work 'repo'
$log = Join-Path $out 'log.txt'
$status = @{ exit_code = -1; timed_out = $false }

function Write-Log([string] $Message) { Add-Content -LiteralPath $log -Value $Message }
function Save-Status { $status | ConvertTo-Json | Set-Content -LiteralPath (Join-Path $out 'status.json') }

try {
    if (Test-Path -LiteralPath (Join-Path $in 'repo.bundle')) {
        git clone --quiet --no-hardlinks (Join-Path $in 'repo.bundle') $repo 2>&1 | ForEach-Object { Write-Log "$_" }
        git -C $repo checkout --quiet -B factory-head $job.head_sha 2>&1 | ForEach-Object { Write-Log "$_" }
        git -C $repo branch -f factory-base $job.base_sha 2>&1 | ForEach-Object { Write-Log "$_" }
        git -C $repo remote remove origin 2>&1 | Out-Null
        & 'C:\ostf\bin\offline-assets.ps1' -Repo $repo
        if ($job.role -eq 'review') {
            # Reviewers cannot open image files (some model APIs reject them and end the run), so a
            # changed image is replaced by a text note with its size and hash; the checked-out SHA
            # and the patch the host validated are unchanged.
            foreach ($name in @(git -C $repo diff --name-only --no-renames factory-base HEAD)) {
                if ($name -match '\.(png|ico|jpe?g|gif|webp)$') {
                    $file = Join-Path $repo $name
                    if (Test-Path -LiteralPath $file -PathType Leaf) {
                        $info = Get-Item -LiteralPath $file
                        $hash = (Get-FileHash -LiteralPath $file -Algorithm SHA256).Hash.ToLower()
                        Set-Content -LiteralPath $file -Value "binary image, $($info.Length) bytes, sha256 $hash (content hidden from the reviewer)"
                    }
                }
            }
        }
    }
    else {
        New-Item -ItemType Directory -Path $repo | Out-Null
    }
    $schemaFile = Join-Path $in 'schema.json'
    $outFile = Join-Path $out 'agent-output.txt'
    $schemaJson = Get-Content -LiteralPath $schemaFile -Raw | ConvertFrom-Json | ConvertTo-Json -Compress -Depth 30
    $credential = Join-Path 'C:\ostf\cred' $job.family
    New-Item -ItemType Directory -Force -Path $credential | Out-Null
    function Expand([string] $Text) {
        $Text.Replace('{{SCHEMA_JSON}}', $schemaJson).Replace('{{SCHEMA_FILE}}', $schemaFile).
            Replace('{{OUT_FILE}}', $outFile).Replace('{{REPO}}', $repo).Replace('{{CRED}}', $credential)
    }
    foreach ($name in @($job.command.env.Keys)) {
        [Environment]::SetEnvironmentVariable($name, (Expand $job.command.env[$name]), 'Process')
    }
    $cli = @{ exe = $job.command.exe; args = @($job.command.args | ForEach-Object { Expand $_ }) }
    $cliFile = Join-Path $work 'cli.json'
    $cli | ConvertTo-Json -Depth 5 | Set-Content -LiteralPath $cliFile
    $empty = Join-Path $work 'empty.txt'
    Set-Content -LiteralPath $empty -Value '' -NoNewline
    $stdout = if ($job.command.output -eq 'stdout') { $outFile } else { Join-Path $work 'stdout.txt' }
    $stderr = Join-Path $work 'stderr.txt'
    $process = Start-Process -FilePath 'C:\Program Files\PowerShell\7\pwsh.exe' -PassThru -NoNewWindow `
        -WorkingDirectory $repo -RedirectStandardInput $empty -RedirectStandardOutput $stdout `
        -RedirectStandardError $stderr -ArgumentList @('-NoProfile', '-File', 'C:\ostf\bin\invoke-cli.ps1', '-CliFile', $cliFile)
    if (-not $process.WaitForExit([int]$job.timeout * 1000)) {
        $status.timed_out = $true
        & taskkill.exe /PID $process.Id /T /F | Out-Null
    }
    else {
        $status.exit_code = $process.ExitCode
    }
    foreach ($file in @($stderr, (Join-Path $work 'stdout.txt'))) {
        if (Test-Path -LiteralPath $file) {
            Get-Content -LiteralPath $file -Tail 400 | ForEach-Object { Write-Log "$_" }
        }
    }
    if ($job.collect_patch) {
        git -C $repo add -A 2>&1 | Out-Null
        git -C $repo -c core.quotepath=true diff --cached --binary --no-color --no-ext-diff `
            --no-textconv --no-renames "--output=$(Join-Path $out 'patch.diff')" $job.head_sha 2>&1 |
            ForEach-Object { Write-Log "$_" }
    }
}
catch {
    Write-Log "runner error: $($_.Exception.Message)"
}
finally {
    Save-Status
    if ((Test-Path -LiteralPath $log) -and (Get-Item -LiteralPath $log).Length -gt 150000) {
        $tail = Get-Content -LiteralPath $log -Tail 1500
        Set-Content -LiteralPath $log -Value $tail
    }
}
