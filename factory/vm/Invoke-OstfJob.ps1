#Requires -Version 7.2
<#
.SYNOPSIS
    Trusted host entry point for one factory VM job. Called by the orchestrator only.

.DESCRIPTION
    Reads one JSON job from the first line of standard input (it contains guest passwords and
    provider credentials, so it is never passed on the command line), performs it, and prints
    one "OSTF-RESULT <nonce> <json>" line. Verify jobs pause before each phase with
    "OSTF-PHASE <nonce> <name>" and continue after the orchestrator answers "continue" on
    standard input. The nonce is random per job and never reaches the guest, so guest output
    cannot impersonate these control lines.
#>
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version 3.0
Import-Module (Join-Path $PSScriptRoot 'OstfVm.psm1') -Force

$script:Nonce = ''
function Write-OstfResult([hashtable] $Result) {
    if (-not $script:Nonce) { return }
    [Console]::Out.WriteLine("OSTF-RESULT $script:Nonce " + ($Result | ConvertTo-Json -Compress -Depth 8))
}

try {
    $line = [Console]::In.ReadLine()
    if (-not $line) { throw 'no job on standard input' }
    $job = $line | ConvertFrom-Json -AsHashtable
    $script:Nonce = [string]$job.nonce
    if ($script:Nonce -notmatch '^[0-9a-f]{32}$') { throw 'invalid job nonce' }
    switch ($job.action) {
        'test-host' { Write-OstfResult @{ checks = @(Test-OstfHost -Vm $job.vm) } }
        'reset'     { Reset-OstfVm -Vm $job.vm; Write-OstfResult @{ status = 'ok' } }
        'run'       { Write-OstfResult (Invoke-OstfRun -Job $job) }
        'probe'     { Write-OstfResult (Invoke-OstfProbe -Job $job) }
        default     { throw "unknown action '$($job.action)'" }
    }
}
catch {
    Write-OstfResult @{ status = 'infra_error'; detail = "$($_.Exception.Message)"; checks = @(
            @{ name = 'job'; ok = $false; detail = "$($_.Exception.Message)" }) }
}
