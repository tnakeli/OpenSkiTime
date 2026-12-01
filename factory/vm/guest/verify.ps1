#Requires -Version 7.2
<#
    Independent verification in a fresh VM restore: apply the validated patch, restore packages
    (proxy profile 'restore': NuGet only), then build and run the full test suite with no
    network at all. Runs as ostf-agent. Results are untrusted data for the host.
#>
param(
    [Parameter(Mandatory)] [ValidateSet('restore', 'test')] [string] $Phase,
    [Parameter(Mandatory)] [int] $TimeoutSeconds
)
$ErrorActionPreference = 'Stop'
$job = Get-Content -LiteralPath 'C:\ostf\in\job.json' -Raw | ConvertFrom-Json -AsHashtable
$out = 'C:\ostf\out'; $repo = 'C:\ostf\work\repo'; $log = Join-Path $out 'log.txt'
$resultFile = Join-Path $out 'verify.json'

function Write-Log([string] $Message) { Add-Content -LiteralPath $log -Value $Message }
function Invoke-Step([string] $File, [string[]] $Arguments, [int] $Seconds) {
    $stdout = "C:\ostf\work\$Phase-out.txt"; $stderr = "C:\ostf\work\$Phase-err.txt"
    $process = Start-Process -FilePath $File -ArgumentList $Arguments -WorkingDirectory $repo -PassThru `
        -NoNewWindow -RedirectStandardOutput $stdout -RedirectStandardError $stderr
    $finished = $process.WaitForExit($Seconds * 1000)
    if (-not $finished) { & taskkill.exe /PID $process.Id /T /F | Out-Null }
    foreach ($file in $stdout, $stderr) { Get-Content -LiteralPath $file -Tail 300 | ForEach-Object { Write-Log "$_" } }
    if ($finished) { $process.ExitCode } else { 124 }
}
function Invoke-Suite([string[]] $Methods = @()) {
    # Build and run the whole suite, or only the given test methods; failed test names come from
    # the TRX reports (untrusted data for the host, which validates and caps them).
    Get-ChildItem -Path (Join-Path $repo 'tests') -Recurse -Filter '*.trx' -ErrorAction SilentlyContinue | Remove-Item -Force
    $suite = @{ build = 0; test = 0; passed = 0; failed = 0; skipped = 0; failed_tests = @(); ran_tests = @() }
    $suite.build = Invoke-Step 'dotnet' @('build', 'OpenSkiTime.slnx', '-c', 'Release', '--no-restore') $TimeoutSeconds
    if ($suite.build -ne 0) { return $suite }
    $arguments = @('test', 'OpenSkiTime.slnx', '-c', 'Release', '--no-build', '--report-xunit-trx')
    foreach ($method in $Methods) { $arguments += @('--filter-method', $method) }
    $suite.test = Invoke-Step 'dotnet' $arguments $TimeoutSeconds
    $ran = [System.Collections.Generic.List[string]]::new()
    $names = [System.Collections.Generic.List[string]]::new()
    foreach ($trx in Get-ChildItem -Path (Join-Path $repo 'tests') -Recurse -Filter '*.trx' -ErrorAction SilentlyContinue) {
        [xml] $document = Get-Content -LiteralPath $trx.FullName -Raw
        $counters = $document.TestRun.ResultSummary.Counters
        $suite.passed += [int]$counters.passed
        $suite.failed += [int]$counters.failed
        $suite.skipped += [int]$counters.notExecuted
        foreach ($result in @($document.TestRun.Results.UnitTestResult)) {
            if ($result -and $result.outcome -eq 'Failed' -and $names.Count -lt 300) { $names.Add([string]$result.testName) }
            if ($result -and $Methods.Count -gt 0 -and $ran.Count -lt 1000) { $ran.Add([string]$result.testName) }
        }
    }
    $suite.failed_tests = @($names | Sort-Object -Unique)
    $suite.ran_tests = @($ran | Sort-Object -Unique)
    $suite
}
function Get-MethodFilter([string] $TestName) {
    # 'Namespace.Class.Method(x: 1)' -> 'Namespace.Class.Method' (theory arguments removed).
    $name = $TestName
    $paren = $name.IndexOf('(')
    if ($paren -gt 0) { $name = $name.Substring(0, $paren) }
    $name.Trim()
}
function Save-Phase([hashtable] $Value) {
    $all = if (Test-Path -LiteralPath $resultFile) { Get-Content -LiteralPath $resultFile -Raw | ConvertFrom-Json -AsHashtable } else { @{} }
    $all[$Phase] = $Value
    $all | ConvertTo-Json -Depth 5 | Set-Content -LiteralPath $resultFile
}

$code = 1
try {
    if ($Phase -eq 'restore') {
        & 'C:\ostf\bin\checkout.ps1' -HeadSha $job.head_sha -Log $log
        git -C $repo apply --index --whitespace=nowarn 'C:\ostf\in\patch.diff' 2>&1 | ForEach-Object { Write-Log "$_" }
        if ($LASTEXITCODE -ne 0) { throw 'the patch does not apply' }
        & 'C:\ostf\bin\offline-assets.ps1' -Repo $repo
        $code = Invoke-Step 'dotnet' @('restore', 'OpenSkiTime.slnx') $TimeoutSeconds
        if ($code -eq 0 -and @($job.phases) -contains 'e2e') {
            # The real-window suite is not part of the solution; restore it while NuGet is still
            # reachable, because the later phases run without any network.
            $code = Invoke-Step 'dotnet' @('restore', 'tests/OpenSkiTime.Desktop.E2E') $TimeoutSeconds
        }
        Save-Phase @{ exit_code = $code }
    }
    else {
        $result = Invoke-Suite
        $value = @{ build_exit_code = $result.build; test_exit_code = $result.test; passed = $result.passed
                    failed = $result.failed; skipped = $result.skipped; failed_tests = $result.failed_tests }
        $code = if ($result.build -ne 0) { $result.build } elseif ($result.test -eq 0) { 0 } else { 1 }
        if ($result.build -eq 0 -and $result.failed -gt 0) {
            # Baseline: the failed tests again on the commit without the patch, so failures that
            # the VM environment causes anyway are not counted against the change. Only those
            # tests run; if a name cannot be matched by a filter, the whole suite runs instead.
            Write-Log '--- baseline run of the failed tests without the patch ---'
            git -C $repo reset --quiet --hard factory-head 2>&1 | ForEach-Object { Write-Log "$_" }
            git -C $repo clean -fdq 2>&1 | ForEach-Object { Write-Log "$_" }
            & 'C:\ostf\bin\offline-assets.ps1' -Repo $repo
            Invoke-Step 'dotnet' @('restore', 'OpenSkiTime.slnx') $TimeoutSeconds | Out-Null
            $methods = @($result.failed_tests | ForEach-Object { Get-MethodFilter $_ } | Where-Object { $_ } | Sort-Object -Unique)
            $baseline = $null
            if ($methods.Count -gt 0 -and $methods.Count -le 40) {
                $baseline = Invoke-Suite $methods
                $unmatched = @($result.failed_tests | Where-Object { $baseline.ran_tests -notcontains $_ })
                if ($baseline.build -eq 0 -and $unmatched.Count -gt 0) {
                    Write-Log "--- $($unmatched.Count) failed tests were not matched by a filter; full baseline run ---"
                    $baseline = $null
                }
            }
            if ($null -eq $baseline) { $baseline = Invoke-Suite }
            $value.baseline_build_exit_code = $baseline.build
            $value.baseline_failed_tests = $baseline.failed_tests
            $new = @($result.failed_tests | Where-Object { $baseline.failed_tests -notcontains $_ })
            if ($baseline.build -eq 0 -and $result.failed_tests.Count -gt 0 -and $new.Count -eq 0) { $code = 0 }
            # Put the patch back: the later phases (the real-window E2E suite) test the change,
            # not the commit without it.
            Write-Log '--- patch applied again after the baseline run ---'
            git -C $repo reset --quiet --hard factory-head 2>&1 | ForEach-Object { Write-Log "$_" }
            git -C $repo clean -fdq 2>&1 | ForEach-Object { Write-Log "$_" }
            git -C $repo apply --index --whitespace=nowarn 'C:\ostf\in\patch.diff' 2>&1 | ForEach-Object { Write-Log "$_" }
            if ($LASTEXITCODE -ne 0) { throw 'the patch does not apply again after the baseline run' }
            & 'C:\ostf\bin\offline-assets.ps1' -Repo $repo
            Invoke-Step 'dotnet' @('restore', 'OpenSkiTime.slnx') $TimeoutSeconds | Out-Null
        }
        $value.exit_code = $code
        Save-Phase $value
    }
}
catch {
    Write-Log "verification error: $($_.Exception.Message)"
    Save-Phase @{ exit_code = 1 }
    $code = 1
}
exit $code
