#Requires -Version 5.1
#Requires -RunAsAdministrator
<#
.SYNOPSIS
    Prepares the Windows 11 guest as the factory's golden image. Run inside the VM as an
    administrator while it is temporarily connected to the 'Default Switch' (internet).

.DESCRIPTION
    Copy this folder (factory\vm) into the guest, for example with the VM's clipboard or an ISO,
    then run:  .\Setup-OstfGuest.ps1 -AdminPassword (Read-Host -AsSecureString) -AgentPassword (Read-Host -AsSecureString)

    - creates the local accounts ostf-admin (administrator, used only by the host over PowerShell
      Direct) and ostf-agent (standard user, auto-logon, runs agents, builds and tests)
    - installs pinned tools: Git, .NET 10 SDK, PowerShell 7, Node.js 22, Codex CLI, Antigravity
      CLI and Claude Code
    - configures the static address on the internal subnet and the egress proxy
    - installs the trusted guest scripts into C:\ostf\bin (read-only for ostf-agent)
    - disables Windows Update and sleep, and adds a Defender exclusion for the work folder
    - warms the NuGet cache with a build of the current master branch

    It never stores provider credentials. Do the provider logins as described in
    docs/factory/installation.md and remove their files before sealing.
#>
param(
    [Parameter(Mandatory)] [securestring] $AdminPassword,
    [Parameter(Mandatory)] [securestring] $AgentPassword,
    [string] $VmIp = '172.31.250.10',
    [string] $HostIp = '172.31.250.1',
    [int] $ProxyPort = 8443,
    [string] $Repository = 'https://github.com/tnakeli/OpenSkiTime.git',
    [string] $CodexVersion = '0.172.0',
    [string] $ClaudeVersion = '2.1.332',
    [string] $AntigravityVersion = '1.5.19'
)
$ErrorActionPreference = 'Stop'

# A previous run ends by pointing the machine at the factory's egress proxy, which is only
# reachable once the VM is on the internal switch. Clear it so a rerun has direct internet;
# the end of this script sets it again.
foreach ($name in 'HTTPS_PROXY', 'HTTP_PROXY', 'NO_PROXY', 'NODE_USE_ENV_PROXY') {
    [Environment]::SetEnvironmentVariable($name, $null, 'Machine')
    Remove-Item "Env:$name" -ErrorAction SilentlyContinue
}
netsh winhttp reset proxy | Out-Null
Enable-NetAdapterBinding -Name '*' -ComponentID ms_tcpip6 -ErrorAction SilentlyContinue

function Set-OstfUser([string] $Name, [securestring] $Password, [string] $Group) {
    if (-not (Get-LocalUser -Name $Name -ErrorAction SilentlyContinue)) {
        New-LocalUser -Name $Name -Password $Password -PasswordNeverExpires -AccountNeverExpires | Out-Null
    }
    else { Set-LocalUser -Name $Name -Password $Password -PasswordNeverExpires $true }
    Add-LocalGroupMember -Group $Group -Member $Name -ErrorAction SilentlyContinue
}

Set-OstfUser 'ostf-admin' $AdminPassword 'Administrators'
Set-OstfUser 'ostf-agent' $AgentPassword 'Users'

# Auto-logon gives ostf-agent an interactive desktop for the real-window E2E suite. The password
# is VM-local and the VM is disposable.
$plain = [Runtime.InteropServices.Marshal]::PtrToStringAuto([Runtime.InteropServices.Marshal]::SecureStringToBSTR($AgentPassword))
$winlogon = 'HKLM:\SOFTWARE\Microsoft\Windows NT\CurrentVersion\Winlogon'
Set-ItemProperty $winlogon AutoAdminLogon '1'
Set-ItemProperty $winlogon DefaultUserName 'ostf-agent'
Set-ItemProperty $winlogon DefaultPassword $plain
Set-ItemProperty $winlogon DefaultDomainName $env:COMPUTERNAME
Remove-Variable plain
powercfg /change standby-timeout-ac 0
powercfg /change monitor-timeout-ac 0
New-Item -Path 'HKLM:\SOFTWARE\Policies\Microsoft\Windows\Personalization' -Force | Out-Null
Set-ItemProperty 'HKLM:\SOFTWARE\Policies\Microsoft\Windows\Personalization' NoLockScreen 1

# Tools, machine-wide so the ostf-agent account can run them (pinned where supported).
$common = @('--exact', '--silent', '--scope', 'machine', '--accept-package-agreements', '--accept-source-agreements')
winget install --id Git.Git @common
winget install --id Microsoft.DotNet.SDK.10 @common
winget install --id Microsoft.PowerShell @common
winget install --id OpenJS.NodeJS.22 @common
winget install --id Google.AntigravityCLI --version $AntigravityVersion @common
# winget can leave machine-wide package files readable only by the installing account; give them
# the folder's inherited permissions so the standard ostf-agent account can run them.
Get-ChildItem 'C:\Program Files\WinGet\Packages' -Recurse -File -ErrorAction SilentlyContinue |
    ForEach-Object { & icacls $_.FullName /reset /q | Out-Null }
$env:Path = [Environment]::GetEnvironmentVariable('Path', 'Machine')
# npm --global would install into this administrator's profile; use a shared prefix instead.
$tools = 'C:\Program Files\ostf-tools'
New-Item -ItemType Directory -Force -Path $tools | Out-Null
npm install --global --prefix $tools "@openai/codex@$CodexVersion" "@anthropic-ai/claude-code@$ClaudeVersion"
$machinePath = [Environment]::GetEnvironmentVariable('Path', 'Machine')
if (($machinePath -split ';') -notcontains $tools) {
    [Environment]::SetEnvironmentVariable('Path', "$machinePath;$tools", 'Machine')
}

# Trusted guest scripts: administrators own them, the agent can only read and execute.
$bin = 'C:\ostf\bin'
New-Item -ItemType Directory -Force -Path $bin | Out-Null
Copy-Item -Path (Join-Path $PSScriptRoot 'guest\*.ps1') -Destination $bin -Force
& icacls 'C:\ostf' /inheritance:r /grant:r 'Administrators:(OI)(CI)F' 'SYSTEM:(OI)(CI)F' 'ostf-agent:(OI)(CI)RX' | Out-Null

# Build-time downloads, cached for builds without internet (see guest\offline-assets.ps1).
# The pinned hash is the one OpenSkiTime.Recognition.csproj checks.
$modelDir = 'C:\ostf\cache\tessdata'
New-Item -ItemType Directory -Force -Path $modelDir | Out-Null
$model = Join-Path $modelDir 'eng.traineddata'
if (-not (Test-Path $model)) {
    Invoke-WebRequest 'https://raw.githubusercontent.com/tesseract-ocr/tessdata_fast/87416418657359cb625c412a48b6e1d6d41c29bd/eng.traineddata' -OutFile $model -UseBasicParsing
}
if ((Get-FileHash $model -Algorithm SHA256).Hash -ne '7D4322BD2A7749724879683FC3912CB542F19906C83BCC1A52132556427170B2') {
    Remove-Item $model -Force
    throw 'OCR model checksum mismatch'
}

# Visual C++ runtime: the OCR library's native DLLs (leptonica, tesseract) need it.
$vcredist = "$env:TEMP\vc_redist.x64.exe"
Invoke-WebRequest 'https://aka.ms/vs/17/release/vc_redist.x64.exe' -OutFile $vcredist -UseBasicParsing
$signature = Get-AuthenticodeSignature $vcredist
if ($signature.Status -ne 'Valid' -or $signature.SignerCertificate.Subject -notlike '*O=Microsoft Corporation*') {
    throw 'unexpected Visual C++ runtime installer signature'
}
Start-Process $vcredist -ArgumentList '/install', '/quiet', '/norestart' -Wait
Remove-Item $vcredist -Force

# Telemetry stays off; it is blocked by the egress proxy anyway and only adds noise.
[Environment]::SetEnvironmentVariable('DOTNET_CLI_TELEMETRY_OPTOUT', '1', 'Machine')
Set-MpPreference -MAPSReporting Disabled -SubmitSamplesConsent NeverSend -ErrorAction SilentlyContinue

# Defender: keep it on, exclude the work folder and package cache for build speed.
Add-MpPreference -ExclusionPath 'C:\ostf\work', 'C:\Users\ostf-agent\.nuget'

# Windows Update stays off; the golden image is refreshed deliberately with Set-OstfGolden.ps1.
foreach ($service in 'wuauserv', 'UsoSvc', 'WaaSMedicSvc') {
    Stop-Service $service -Force -ErrorAction SilentlyContinue
    Set-Service $service -StartupType Disabled -ErrorAction SilentlyContinue
}

# Warm the NuGet cache as ostf-agent so verification restores work with NuGet-only access.
$credential = [pscredential]::new('ostf-agent', $AgentPassword)
$warm = {
    # Windows PowerShell 5.1 turns every stderr line of a native command (git prints progress
    # there) into an error record, which ends the job under 'Stop'. Judge native commands by
    # their exit codes instead.
    $ErrorActionPreference = 'Continue'
    function Invoke-Native([string] $File, [string[]] $Arguments) {
        & $File @Arguments 2>&1 | ForEach-Object { "$_" }
        if ($LASTEXITCODE -ne 0) { throw "$File $($Arguments -join ' ') failed with exit code $LASTEXITCODE" }
    }
    $cache = 'C:\Users\ostf-agent\warm'
    if (Test-Path $cache) { Remove-Item $cache -Recurse -Force }
    Invoke-Native 'git' @('clone', '--quiet', '--depth', '1', $using:Repository, $cache)
    Push-Location $cache
    try {
        Invoke-Native 'dotnet' @('restore', 'OpenSkiTime.slnx')
        Invoke-Native 'dotnet' @('restore', 'tests/OpenSkiTime.Desktop.E2E')
        Invoke-Native 'dotnet' @('build', 'OpenSkiTime.slnx', '-c', 'Release', '--no-restore')
    }
    finally {
        Pop-Location
        # Build servers keep compiled files open; stop them before removing the clone.
        & dotnet build-server shutdown 2>&1 | Out-Null
    }
    foreach ($attempt in 1..5) {
        Remove-Item $cache -Recurse -Force -ErrorAction SilentlyContinue
        if (-not (Test-Path $cache)) { break }
        Start-Sleep -Seconds 3
    }
    if (Test-Path $cache) { "Note: could not remove $cache completely; it is harmless and can be deleted later." }
}
Start-Job -Credential $credential -ScriptBlock $warm | Wait-Job | Receive-Job
$missing = Start-Job -Credential $credential -ScriptBlock {
    foreach ($tool in 'git', 'dotnet', 'pwsh', 'node', 'codex', 'claude', 'agy') {
        if (-not (Get-Command $tool -ErrorAction SilentlyContinue)) { $tool }
    }
} | Wait-Job | Receive-Job
if ($missing) { Write-Warning "Not available to ostf-agent: $($missing -join ', '). Install them machine-wide." }

# Network last: static address on the internal subnet, no gateway, no DNS, proxy for HTTPS.
$adapter = Get-NetAdapter | Where-Object Status -eq 'Up' | Select-Object -First 1
[Environment]::SetEnvironmentVariable('HTTPS_PROXY', "http://${HostIp}:$ProxyPort", 'Machine')
[Environment]::SetEnvironmentVariable('HTTP_PROXY', "http://${HostIp}:$ProxyPort", 'Machine')
[Environment]::SetEnvironmentVariable('NO_PROXY', 'localhost,127.0.0.1', 'Machine')
[Environment]::SetEnvironmentVariable('NODE_USE_ENV_PROXY', '1', 'Machine')
netsh winhttp set proxy "${HostIp}:$ProxyPort" "<local>" | Out-Null
Disable-NetAdapterBinding -Name '*' -ComponentID ms_tcpip6
Write-Host "Setup complete. Configure the static address now (the internet connection will drop):"
Write-Host "  New-NetIPAddress -InterfaceIndex $($adapter.ifIndex) -IPAddress $VmIp -PrefixLength 24"
Write-Host "  Set-DnsClientServerAddress -InterfaceIndex $($adapter.ifIndex) -ResetServerAddresses"
Write-Host "Then shut down the VM and run Set-OstfGolden.ps1 -Mode Seal on the host."
