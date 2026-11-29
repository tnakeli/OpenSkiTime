#Requires -Version 7.2
<#
.SYNOPSIS
    Opens the factory VM for maintenance or seals it as the 'clean' checkpoint.

.DESCRIPTION
    -Mode Open: restores 'clean' (if present), connects the VM to the 'Default Switch' for
    internet access and starts it, so the maintainer can update tools or the warm cache.
    -Mode Seal: shuts the guest down, removes any DVD, reconnects the single adapter to the
    internal switch, starts the VM, waits for the auto-logon desktop and takes a standard
    checkpoint named 'clean' (replacing the old one). The VM is turned off afterwards.
    Never leave provider credentials in the VM before sealing.
#>
param(
    [Parameter(Mandatory)] [ValidateSet('Open', 'Seal')] [string] $Mode,
    [string] $Name = 'ostf-agent',
    [string] $Switch = 'ostf-internal',
    [string] $Checkpoint = 'clean',
    [int] $SettleSeconds = 120
)
$ErrorActionPreference = 'Stop'
$vm = Get-VM -Name $Name
if ($Mode -eq 'Open') {
    if ($vm.State -ne 'Off') { Stop-VM -VM $vm -TurnOff -Force }
    if (Get-VMSnapshot -VMName $Name -Name $Checkpoint -ErrorAction SilentlyContinue) {
        Restore-VMSnapshot -VMName $Name -Name $Checkpoint -Confirm:$false
        Stop-VM -Name $Name -TurnOff -Force -ErrorAction SilentlyContinue
    }
    Get-VMNetworkAdapter -VMName $Name | Connect-VMNetworkAdapter -SwitchName 'Default Switch'
    Start-VM -Name $Name
    Write-Host 'VM open on the Default Switch. In the maintenance session switch the adapter to DHCP and'
    Write-Host 'clear the proxy (Remove-Item Env:HTTPS_PROXY, Env:HTTP_PROXY), update, restore the static'
    Write-Host 'address, shut down, then run: .\Set-OstfGolden.ps1 -Mode Seal'
    return
}
if ($vm.State -eq 'Running') { Stop-VM -Name $Name -Force }
Get-VMDvdDrive -VMName $Name | Remove-VMDvdDrive
$adapters = @(Get-VMNetworkAdapter -VMName $Name)
if ($adapters.Count -ne 1) { throw 'the VM must have exactly one network adapter' }
$adapters[0] | Connect-VMNetworkAdapter -SwitchName $Switch
Get-VMIntegrationService -VMName $Name | Where-Object { $_.Name -like '*Guest Service*' } | Disable-VMIntegrationService
Start-VM -Name $Name
Start-Sleep -Seconds $SettleSeconds
Get-VMSnapshot -VMName $Name -Name $Checkpoint -ErrorAction SilentlyContinue | Remove-VMSnapshot
Checkpoint-VM -Name $Name -SnapshotName $Checkpoint
Stop-VM -Name $Name -TurnOff -Force
Restore-VMSnapshot -VMName $Name -Name $Checkpoint -Confirm:$false
Write-Host "Sealed: checkpoint '$Checkpoint' taken on the internal switch."
