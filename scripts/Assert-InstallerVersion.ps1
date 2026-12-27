#Requires -Version 7.0
# An installed application accepts an update only when the installer reports exactly the offered version. This compares
# them by the same rules as the application (RequireVersion in WindowsInstallerVerifier.cs).
[CmdletBinding()]
param([Parameter(Mandatory)][string] $Installer, [Parameter(Mandatory)][string] $Version)
$ErrorActionPreference = 'Stop'
$reported = [Diagnostics.FileVersionInfo]::GetVersionInfo([IO.Path]::GetFullPath($Installer)).ProductVersion
# Inno Setup pads the version resource strings with trailing spaces.
$actual = ([string]$reported).TrimEnd([char[]]@(' ', "`0"))
if (![string]::Equals($actual, $Version, [StringComparison]::Ordinal)) { throw "The installer reports version '$actual', not '$Version'. Installed applications would refuse it as an update." }
Write-Host "The installer reports version $actual."
