#Requires -Version 7.2
<#
    Puts the commit from C:\ostf\in\repo.bundle into C:\ostf\work\repo as branch factory-head.
    The golden image keeps a built checkout of master there (warm.ps1), so the existing checkout
    is reused: build outputs and other ignored files stay, and builds are incremental. Without
    one, the bundle is cloned.
#>
param(
    [Parameter(Mandatory)] [string] $HeadSha,
    [Parameter(Mandatory)] [string] $Log
)
$ErrorActionPreference = 'Stop'
$repo = 'C:\ostf\work\repo'
$bundle = 'C:\ostf\in\repo.bundle'
if (Test-Path -LiteralPath (Join-Path $repo '.git')) {
    git -C $repo fetch --quiet --no-tags $bundle '+refs/heads/factory-bundle:refs/heads/factory-incoming' 2>&1 |
        ForEach-Object { Add-Content -LiteralPath $Log -Value "$_" }
    git -C $repo checkout --quiet -f -B factory-head $HeadSha 2>&1 | ForEach-Object { Add-Content -LiteralPath $Log -Value "$_" }
    # Untracked files go; ignored ones (bin, obj) stay for the incremental build.
    git -C $repo clean -fdq 2>&1 | ForEach-Object { Add-Content -LiteralPath $Log -Value "$_" }
}
else {
    git clone --quiet --no-hardlinks $bundle $repo 2>&1 | ForEach-Object { Add-Content -LiteralPath $Log -Value "$_" }
    git -C $repo checkout --quiet -B factory-head $HeadSha 2>&1 | ForEach-Object { Add-Content -LiteralPath $Log -Value "$_" }
}
if ((git -C $repo rev-parse HEAD) -ne $HeadSha) { throw "the checkout is not at $HeadSha" }
