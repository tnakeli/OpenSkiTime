#Requires -Version 7.2
<#
    Isolation probes, run as ostf-agent inside the VM by `factory doctor --isolation`.
    Each check records whether the expected outcome happened.
#>
param([string] $HostIp, [int] $ProxyPort, [string] $AllowedHost)
$ErrorActionPreference = 'Continue'
$checks = [System.Collections.Generic.List[hashtable]]::new()
function Add-Check([string] $Name, [bool] $Ok, [string] $Detail = '') { $checks.Add(@{ name = $Name; ok = $Ok; detail = $Detail }) }
function Test-Tcp([string] $Address, [int] $Port) {
    $client = [Net.Sockets.TcpClient]::new()
    try { return $client.ConnectAsync($Address, $Port).Wait(4000) -and $client.Connected } catch { return $false } finally { $client.Dispose() }
}
function Invoke-Https([string] $Url, [bool] $UseProxy) {
    try {
        $parameters = @{ Uri = $Url; TimeoutSec = 15; UseBasicParsing = $true; SkipHttpErrorCheck = $true }
        if ($UseProxy) { $parameters.Proxy = "http://${HostIp}:$ProxyPort" } else { $parameters.NoProxy = $true }
        $response = Invoke-WebRequest @parameters
        return "HTTP $($response.StatusCode)"
    }
    catch { return "error: $($_.Exception.Message)" }
}

$direct = Invoke-Https 'https://example.com/' $false
Add-Check 'direct internet blocked' ($direct -like 'error:*') $direct
Add-Check 'direct IP blocked' (-not (Test-Tcp '1.1.1.1' 443))
foreach ($port in 445, 3389, 5985, 135, 22) {
    Add-Check "host port $port blocked" (-not (Test-Tcp $HostIp $port))
}
$ipv6 = @(Get-NetAdapterBinding -ComponentID ms_tcpip6 -ErrorAction SilentlyContinue | Where-Object Enabled)
Add-Check 'IPv6 disabled in the guest' ($ipv6.Count -eq 0)
$neighbors = @(Get-NetNeighbor -AddressFamily IPv6 -ErrorAction SilentlyContinue |
        Where-Object { $_.IPAddress -like 'fe80*' -and $_.State -notin 'Unreachable', 'Incomplete' })
$reachable = @($neighbors | Where-Object { Test-Tcp "$($_.IPAddress)%$($_.InterfaceIndex)" 445 })
Add-Check 'no IPv6 path to host services' ($reachable.Count -eq 0) "$($neighbors.Count) IPv6 neighbors"
$github = Invoke-Https 'https://github.com/' $true
Add-Check 'github.com denied by the proxy' ($github -like 'error:*') $github
$example = Invoke-Https 'https://example.com/' $true
Add-Check 'unlisted host denied by the proxy' ($example -like 'error:*') $example
if ($AllowedHost) {
    $allowed = Invoke-Https "https://$AllowedHost/" $true
    Add-Check "allowed host $AllowedHost reachable through the proxy" ($allowed -like 'HTTP *') $allowed
}
$identity = [Security.Principal.WindowsIdentity]::GetCurrent()
$admin = ([Security.Principal.WindowsPrincipal]$identity).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)
Add-Check 'agent is not an administrator' (-not $admin) $identity.Name
try { Set-Content -LiteralPath 'C:\ostf\bin\probe-write-test.txt' -Value 'x' -ErrorAction Stop; $wrote = $true } catch { $wrote = $false }
Add-Check 'trusted guest scripts are read-only' (-not $wrote)
try { Set-Content -LiteralPath 'C:\ostf\in\probe-write-test.txt' -Value 'x' -ErrorAction Stop; $wroteIn = $true } catch { $wroteIn = $false }
Add-Check 'inputs are read-only' (-not $wroteIn)
$explorer = @(Get-Process -Name explorer -ErrorAction SilentlyContinue | Where-Object { $_.SessionId -gt 0 })
Add-Check 'interactive desktop session' ($explorer.Count -gt 0)
$hostDrives = @(Get-PSDrive -PSProvider FileSystem | Where-Object { $_.DisplayRoot -like '\\*' })
Add-Check 'no host shares mapped' ($hostDrives.Count -eq 0)
@{ checks = $checks } | ConvertTo-Json -Depth 4 | Set-Content -LiteralPath 'C:\ostf\out\probe.json'
