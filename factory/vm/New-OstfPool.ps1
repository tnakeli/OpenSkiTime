#Requires -Version 7.2
<#
.SYNOPSIS
    Turns the single factory VM into a pool of parallel VMs (run by the maintainer, factory stopped).

.DESCRIPTION
    Every VM in the pool gets dynamic memory, port ACLs and its own sealed 'clean' checkpoint:
      - The source VM is shut down and copied (Export-VM, Import-VM -Copy -GenerateNewId) once
        for each new name. Each copy gets its own internal address (changed inside the guest
        over PowerShell Direct) and its own MAC address.
      - Port ACLs on each VM adapter allow IP traffic only to and from the host address, so the
        VMs on the internal switch cannot reach each other.
      - Set-OstfGolden.ps1 -Mode Seal then takes each VM's 'clean' checkpoint on the internal
        switch.
    The guest admin password is read from the first line of standard input, never from argv.
    Afterwards list the VMs in config.toml ([vm] names and vm_ips) and restart the factory.

    -SettingsOnly only applies the memory settings and port ACLs to the existing VMs and seals
    each of them again (no copies, no password).
#>
param(
    [string] $Source = 'ostf-agent',
    [string] $SourceAddress = '172.31.250.10',
    [string[]] $Names = @('ostf-agent-2', 'ostf-agent-3'),
    [string[]] $Addresses = @('172.31.250.11', '172.31.250.12'),
    [string] $HostIp = '172.31.250.1',
    [string] $VmFolder = 'C:\OpenSkiTimeFactory\vm',
    [int64] $StartupBytes = 6GB,
    [int64] $MinimumBytes = 4GB,
    [int64] $MaximumBytes = 8GB,
    [switch] $SettingsOnly
)
$ErrorActionPreference = 'Stop'
Import-Module Hyper-V

function Set-OstfPortAcl([string] $Name) {
    Get-VMNetworkAdapterAcl -VMName $Name | Remove-VMNetworkAdapterAcl
    # The most specific rule wins: the host address is allowed, every other address denied.
    Add-VMNetworkAdapterAcl -VMName $Name -RemoteIPAddress $HostIp -Direction Both -Action Allow
    Add-VMNetworkAdapterAcl -VMName $Name -RemoteIPAddress '0.0.0.0/0' -Direction Both -Action Deny
    Add-VMNetworkAdapterAcl -VMName $Name -RemoteIPAddress '::/0' -Direction Both -Action Deny
}

function Stop-OstfGuest([string] $Name) {
    # From the saved 'clean' state: resume, then shut Windows down so the VM is truly off and its
    # memory, adapter and ACL settings can change.
    $vm = Get-VM -Name $Name
    if ($vm.State -eq 'Off') { return }
    if ($vm.State -ne 'Running') { Start-VM -Name $Name; Start-Sleep -Seconds 20 }
    Stop-VM -Name $Name -Force
    $deadline = (Get-Date).AddMinutes(5)
    while ((Get-VM -Name $Name).State -ne 'Off') {
        if ((Get-Date) -gt $deadline) { throw "$Name did not shut down" }
        Start-Sleep -Seconds 5
    }
}

function Set-OstfVmSettings([string] $Name) {
    Set-VMMemory -VMName $Name -DynamicMemoryEnabled $true -MinimumBytes $MinimumBytes `
        -StartupBytes $StartupBytes -MaximumBytes $MaximumBytes
    Set-OstfPortAcl $Name
}

$golden = Join-Path $PSScriptRoot 'Set-OstfGolden.ps1'
if ($SettingsOnly) {
    # Memory and ACLs are part of the VM configuration that the 'clean' checkpoint restores, so
    # each VM is shut down, given the settings and sealed again; otherwise the next restore
    # brings the old settings back.
    foreach ($name in @($Source) + $Names) {
        if (-not (Get-VM -Name $name -ErrorAction SilentlyContinue)) { continue }
        Stop-OstfGuest $name
        Set-OstfVmSettings $name
        & $golden -Mode Seal -Name $name
    }
    Write-Host 'Memory settings and port ACLs set and sealed.'
    return
}
if ($Names.Count -ne $Addresses.Count) { throw 'Names and Addresses must have the same length' }
$password = [Console]::In.ReadLine()
if (-not $password) { throw 'the guest admin password is expected on standard input' }
$credential = [pscredential]::new('ostf-admin', (ConvertTo-SecureString $password -AsPlainText -Force))

Stop-OstfGuest $Source
$export = Join-Path $VmFolder 'export'
if (Test-Path $export) { Remove-Item $export -Recurse -Force }
Export-VM -Name $Source -Path $export
$config = Get-ChildItem -Path (Join-Path $export "$Source\Virtual Machines") -Filter '*.vmcx' | Select-Object -First 1

for ($i = 0; $i -lt $Names.Count; $i++) {
    $name = $Names[$i]; $address = $Addresses[$i]
    if (Get-VM -Name $name -ErrorAction SilentlyContinue) { throw "VM $name already exists" }
    $folder = Join-Path $VmFolder $name
    $vm = Import-VM -Path $config.FullName -Copy -GenerateNewId -VirtualMachinePath $folder `
        -VhdDestinationPath (Join-Path $folder 'Virtual Hard Disks') -SnapshotFilePath $folder -SmartPagingFilePath $folder
    Rename-VM -VM $vm -NewName $name
    Get-VMSnapshot -VMName $name | Remove-VMSnapshot
    # A MAC address of its own: the copy would otherwise share the source's on the switch.
    $octet = '{0:X2}' -f [int]($address.Split('.')[-1])
    Set-VMNetworkAdapter -VMName $name -StaticMacAddress "00155DFA00$octet"
    Set-OstfVmSettings $name
    Start-VM -Name $name
    $deadline = (Get-Date).AddMinutes(10)
    $session = $null
    while (-not $session) {
        try { $session = New-PSSession -VMName $name -Credential $credential -ErrorAction Stop }
        catch { if ((Get-Date) -gt $deadline) { throw "no PowerShell Direct session to $name" }; Start-Sleep -Seconds 5 }
    }
    Invoke-Command -Session $session -ArgumentList $SourceAddress, $address {
        param($old, $new)
        $current = Get-NetIPAddress -IPAddress $old -ErrorAction Stop
        New-NetIPAddress -InterfaceIndex $current.InterfaceIndex -IPAddress $new -PrefixLength 24 | Out-Null
        Remove-NetIPAddress -IPAddress $old -Confirm:$false
    }
    Remove-PSSession $session
    Stop-OstfGuest $name
    & $golden -Mode Seal -Name $name
    Write-Host "$name ready at $address."
}
Remove-Item $export -Recurse -Force

Set-OstfVmSettings $Source
& $golden -Mode Seal -Name $Source
Write-Host "Pool ready: $Source $SourceAddress, $(($Names | ForEach-Object { $_ }) -join ', ')."
