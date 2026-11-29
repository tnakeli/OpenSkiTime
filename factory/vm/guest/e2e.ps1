#Requires -Version 7.2
# Interactive-session part of the E2E phase (runs as ostf-agent on its desktop).
$ErrorActionPreference = 'Continue'
$repo = 'C:\ostf\work\repo'; $log = 'C:\ostf\out\log.txt'
$env:OPENSKITIME_DESKTOP_E2E = '1'
$env:OPENSKITIME_LOCAL_DATA = 'C:\ostf\work\e2e-local-data'
Push-Location $repo
dotnet build src/OpenSkiTime.Desktop -c Release --no-restore 2>&1 | Select-Object -Last 100 | Add-Content -LiteralPath $log
$code = $LASTEXITCODE
if ($code -eq 0) {
    dotnet test tests/OpenSkiTime.Desktop.E2E -c Release --filter-method '*OperatorRunsTheFullRace*' 2>&1 |
        Select-Object -Last 200 | Add-Content -LiteralPath $log
    $code = $LASTEXITCODE
}
Pop-Location
@{ exit_code = $code } | ConvertTo-Json | Set-Content -LiteralPath 'C:\ostf\work\e2e-result.json'
