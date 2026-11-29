#Requires -Version 7.2
#Requires -RunAsAdministrator
<#
.SYNOPSIS
    One-time host network setup for the factory VM (run as administrator by the maintainer).

.DESCRIPTION
    Creates an Internal Hyper-V switch with no NAT, gives the host side a fixed address, and adds
    firewall rules that block every inbound connection from the VM subnet except the egress proxy
    port. Block rules take precedence over any existing allow rule (SMB, RDP and so on).
#>
param(
    [string] $SwitchName = 'ostf-internal',
    [string] $HostIp = '172.31.250.1',
    [int] $PrefixLength = 24,
    [string] $Subnet = '172.31.250.0/24',
    [int] $ProxyPort = 8443
)
$ErrorActionPreference = 'Stop'
if (-not (Get-VMSwitch -Name $SwitchName -ErrorAction SilentlyContinue)) {
    New-VMSwitch -Name $SwitchName -SwitchType Internal | Out-Null
}
$alias = "vEthernet ($SwitchName)"
if (-not (Get-NetIPAddress -InterfaceAlias $alias -IPAddress $HostIp -ErrorAction SilentlyContinue)) {
    New-NetIPAddress -InterfaceAlias $alias -IPAddress $HostIp -PrefixLength $PrefixLength | Out-Null
}
# No IPv6 on the host side of the switch: link-local addresses would bypass IPv4-scoped rules.
Disable-NetAdapterBinding -Name $alias -ComponentID ms_tcpip6
Get-NetFirewallRule -DisplayName 'OpenSkiTime factory - *' -ErrorAction SilentlyContinue | Remove-NetFirewallRule
$low = "1-$($ProxyPort - 1)"
$high = "$($ProxyPort + 1)-65535"
New-NetFirewallRule -DisplayName 'OpenSkiTime factory - block VM TCP' -Direction Inbound -Action Block `
    -RemoteAddress $Subnet -Protocol TCP -LocalPort $low, $high | Out-Null
New-NetFirewallRule -DisplayName 'OpenSkiTime factory - block VM UDP' -Direction Inbound -Action Block `
    -RemoteAddress $Subnet -Protocol UDP | Out-Null
New-NetFirewallRule -DisplayName 'OpenSkiTime factory - block VM ICMP' -Direction Inbound -Action Block `
    -RemoteAddress $Subnet -Protocol ICMPv4 | Out-Null
# Other protocols fall under the default inbound block of the Public profile.
# The same blocks scoped to the switch interface cover every address family (IPv6 included).
New-NetFirewallRule -DisplayName 'OpenSkiTime factory - block VM interface TCP' -Direction Inbound -Action Block `
    -InterfaceAlias $alias -Protocol TCP -LocalPort $low, $high | Out-Null
New-NetFirewallRule -DisplayName 'OpenSkiTime factory - block VM interface UDP' -Direction Inbound -Action Block `
    -InterfaceAlias $alias -Protocol UDP | Out-Null
New-NetFirewallRule -DisplayName 'OpenSkiTime factory - block VM interface ICMPv6' -Direction Inbound -Action Block `
    -InterfaceAlias $alias -Protocol ICMPv6 | Out-Null
New-NetFirewallRule -DisplayName 'OpenSkiTime factory - allow VM to egress proxy' -Direction Inbound `
    -Action Allow -RemoteAddress $Subnet -LocalAddress $HostIp -Protocol TCP -LocalPort $ProxyPort | Out-Null
if (Get-NetNat -ErrorAction SilentlyContinue | Where-Object { $_.InternalIPInterfaceAddressPrefix -eq $Subnet }) {
    throw "A NAT exists for $Subnet; remove it. The VM must have no route out."
}
Write-Host "Internal switch '$SwitchName' ready: host $HostIp, proxy port $ProxyPort."
