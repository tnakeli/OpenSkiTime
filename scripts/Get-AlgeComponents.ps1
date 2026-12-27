#Requires -Version 7.0
# Development builds: downloads ALGE-TIMING's Timy USB library and driver setup into artifacts/alge, with the same pinned
# SHA-256 values as the Windows package. Every later build copies them to the application's alge folder (Debug and
# Release), where the installed application has its own copy; nothing is written to the operator's local data. Builds
# never download anything themselves, so run this once per clone and again when the pins change.
[CmdletBinding()]
param()
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'AlgeComponents.ps1')
$repository = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..'))
$destination = Join-Path $repository 'artifacts/alge'
# Downloaded beside the destination and moved in only when every file has its reviewed hash.
$staging = Join-Path $repository ('artifacts/alge-' + [Guid]::NewGuid().ToString('N'))
try {
    Add-AlgeComponents $staging
    if (Test-Path -LiteralPath $destination) { Remove-Item -LiteralPath $destination -Recurse -Force }
    Move-Item -LiteralPath $staging -Destination $destination
} finally {
    if (Test-Path -LiteralPath $staging) { Remove-Item -LiteralPath $staging -Recurse -Force }
}
Get-ChildItem -LiteralPath $destination | ForEach-Object { "$($_.Name)  $((Get-FileHash -LiteralPath $_.FullName -Algorithm SHA256).Hash.ToLowerInvariant())" }
'Build OpenSkiTime again to copy these files to its alge folder.'
