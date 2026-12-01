#Requires -Version 7.2
# Interactive-session part of the E2E phase (runs as ostf-agent on its desktop).
# When the suite fails with the patch, it runs again on the unpatched commit in the same VM. The
# host counts the failure against the change only when the unpatched run passes or fails
# differently; the result file carries both outcomes and their first failure lines.
$ErrorActionPreference = 'Continue'
$repo = 'C:\ostf\work\repo'; $log = 'C:\ostf\out\log.txt'
$env:OPENSKITIME_DESKTOP_E2E = '1'

function Invoke-E2E([string] $Label) {
    $env:OPENSKITIME_LOCAL_DATA = "C:\ostf\work\e2e-local-data-$Label"
    $output = "C:\ostf\work\e2e-$Label.txt"
    Add-Content -LiteralPath $log -Value "== real-window E2E ($Label)"
    dotnet build src/OpenSkiTime.Desktop -c Release --no-restore 2>&1 | Select-Object -Last 100 | Add-Content -LiteralPath $log
    $code = $LASTEXITCODE
    $failure = ''
    if ($code -eq 0) {
        dotnet test tests/OpenSkiTime.Desktop.E2E -c Release --filter-method '*OperatorRunsTheFullRace*' 2>&1 |
            Set-Content -LiteralPath $output
        $code = $LASTEXITCODE
        Get-Content -LiteralPath $output -Tail 200 | Add-Content -LiteralPath $log
        # The first non-empty line after the failed test is the exception that stopped the run.
        $lines = @(Get-Content -LiteralPath $output)
        $start = -1
        for ($i = 0; $i -lt $lines.Count; $i++) { if ($lines[$i] -match '^\s*failed\s') { $start = $i; break } }
        if ($start -ge 0) {
            $failure = @($lines[($start + 1)..($lines.Count - 1)] | Where-Object { $_.Trim() } | Select-Object -First 1) -join ''
            $failure = $failure.Trim()
        }
        elseif ($code -ne 0) {
            # The test project itself did not compile: report the first compiler error.
            $compile = @($lines | Where-Object { $_ -match ': error [A-Z]+\d+' } | Select-Object -First 1) -join ''
            if ($compile) { $failure = "build failed: $($compile.Trim())" }
        }
    }
    else { $failure = 'build failed' }
    @{ code = $code; failure = $failure }
}

Push-Location $repo
$patched = Invoke-E2E 'patched'
$result = @{ exit_code = $patched.code; failure = $patched.failure }
if ($patched.code -ne 0) {
    git reset --quiet --hard factory-head 2>&1 | Add-Content -LiteralPath $log
    git clean -fdq 2>&1 | Add-Content -LiteralPath $log
    $baseline = Invoke-E2E 'baseline'
    $result.baseline_exit_code = $baseline.code
    $result.baseline_failure = $baseline.failure
}
Pop-Location
$result | ConvertTo-Json | Set-Content -LiteralPath 'C:\ostf\work\e2e-result.json'
