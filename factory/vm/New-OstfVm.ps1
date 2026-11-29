#Requires -Version 7.2
#Requires -RunAsAdministrator
<#
.SYNOPSIS
    Creates the factory VM (run as administrator by the maintainer, once).

.DESCRIPTION
    Generation 2 VM with a virtual TPM (required by Windows 11), fixed memory, standard
    checkpoints, the Guest Service Interface disabled and a 1920x1080 display. It starts on the
    'Default Switch' so Windows and the tools can be installed; Set-OstfGolden.ps1 -Mode Seal
    moves it to the internal switch and takes the 'clean' checkpoint.
#>
param(
    [Parameter(Mandatory)] [string] $IsoPath,
    [string] $Name = 'ostf-agent',
    [string] $VhdFolder = 'C:\OpenSkiTimeFactory\vm',
    [int64] $MemoryBytes = 10GB,
    [int] $Processors = 6,
    [int64] $DiskBytes = 160GB
)
$ErrorActionPreference = 'Stop'
if (Get-VM -Name $Name -ErrorAction SilentlyContinue) { throw "VM $Name already exists" }
New-Item -ItemType Directory -Force -Path $VhdFolder | Out-Null
$vhd = Join-Path $VhdFolder "$Name.vhdx"
New-VM -Name $Name -Generation 2 -MemoryStartupBytes $MemoryBytes -NewVHDPath $vhd -NewVHDSizeBytes $DiskBytes `
    -SwitchName 'Default Switch' | Out-Null
Set-VMMemory -VMName $Name -DynamicMemoryEnabled $false
Set-VMProcessor -VMName $Name -Count $Processors
Set-VMFirmware -VMName $Name -SecureBootTemplate MicrosoftWindows
Set-VMKeyProtector -VMName $Name -NewLocalKeyProtector
Enable-VMTPM -VMName $Name
Add-VMDvdDrive -VMName $Name -Path $IsoPath
$dvd = Get-VMDvdDrive -VMName $Name
Set-VMFirmware -VMName $Name -FirstBootDevice $dvd
Set-VM -Name $Name -CheckpointType Standard -AutomaticCheckpointsEnabled $false -AutomaticStopAction TurnOff
Get-VMIntegrationService -VMName $Name | Where-Object { $_.Name -like '*Guest Service*' } | Disable-VMIntegrationService
Set-VMVideo -VMName $Name -HorizontalResolution 1920 -VerticalResolution 1080 -ResolutionType Single
Write-Host "Created $Name. Install Windows 11 from the ISO, then follow docs/factory/installation.md."
