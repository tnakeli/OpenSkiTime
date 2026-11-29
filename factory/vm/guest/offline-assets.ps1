#Requires -Version 7.2
<#
    Puts build-time downloads that the repository caches under obj/ into a fresh clone, from the
    golden image's verified copies. Builds in the VM have no internet (verification runs with no
    network at all), and the projects skip a download when the file is already present and still
    check its pinned SHA-256 themselves.
#>
param([Parameter(Mandatory)] [string] $Repo)
$assets = @(
    @{ Source = 'C:\ostf\cache\tessdata\eng.traineddata'
       Target = 'src\OpenSkiTime.Recognition\obj\tessdata\eng.traineddata' }
)
foreach ($asset in $assets) {
    if (-not (Test-Path -LiteralPath $asset.Source)) { continue }
    $target = Join-Path $Repo $asset.Target
    New-Item -ItemType Directory -Force -Path (Split-Path $target) | Out-Null
    Copy-Item -LiteralPath $asset.Source -Destination $target -Force
}
