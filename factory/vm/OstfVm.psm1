#Requires -Version 7.2
<#
    Hyper-V operations for the OpenSkiTime factory (trusted host side).

    Every run starts from the 'clean' checkpoint and ends by turning the VM off and restoring
    the checkpoint again, so nothing an agent does survives. Files move only over PowerShell
    Direct (VMBus); the VM has no shared folders and its only network adapter is on an
    Internal switch whose single exit is the orchestrator's egress proxy.
#>
Set-StrictMode -Version 3.0
$ErrorActionPreference = 'Stop'

$script:GuestRoot = 'C:\ostf'
$script:OutputLimits = @{
    'patch.diff' = 2000000; 'agent-output.txt' = 1000000; 'log.txt' = 200000
    'status.json' = 20000; 'verify.json' = 50000; 'probe.json' = 50000
}
$script:HyperVAdministratorsSid = 'S-1-5-32-578'

function New-OstfCheck([string] $Name, [bool] $Ok, [string] $Detail = '') {
    @{ name = $Name; ok = $Ok; detail = $Detail }
}

function Test-OstfHost {
    param([Parameter(Mandatory)] [hashtable] $Vm)
    $checks = [System.Collections.Generic.List[hashtable]]::new()
    if (-not (Get-Module -ListAvailable -Name Hyper-V)) {
        $checks.Add((New-OstfCheck 'hyper-v module' $false 'Hyper-V management tools are not installed'))
        return $checks
    }
    Import-Module Hyper-V -ErrorAction Stop
    $checks.Add((New-OstfCheck 'hyper-v module' $true))
    $identity = [Security.Principal.WindowsIdentity]::GetCurrent()
    $member = $identity.Groups.Value -contains $script:HyperVAdministratorsSid
    $checks.Add((New-OstfCheck 'hyper-v administrators' $member "user $($identity.Name)"))
    $switch = Get-VMSwitch -Name $Vm.switch -ErrorAction SilentlyContinue
    $checks.Add((New-OstfCheck 'internal switch' ($null -ne $switch -and $switch.SwitchType -eq 'Internal') `
                "$($Vm.switch): $(if ($switch) { $switch.SwitchType } else { 'missing' })"))
    $address = Get-NetIPAddress -IPAddress $Vm.host_ip -ErrorAction SilentlyContinue
    $checks.Add((New-OstfCheck 'host address' ($null -ne $address) $Vm.host_ip))
    $nat = @(Get-NetNat -ErrorAction SilentlyContinue | Where-Object {
            $_.InternalIPInterfaceAddressPrefix -like "$(($Vm.vm_ip -split '\.')[0..2] -join '.').*" })
    $checks.Add((New-OstfCheck 'no NAT for the VM subnet' ($nat.Count -eq 0)))
    $rules = @(Get-NetFirewallRule -DisplayName 'OpenSkiTime factory - block VM*' -ErrorAction SilentlyContinue |
            Where-Object { $_.Enabled -eq 'True' -and $_.Action -eq 'Block' })
    $checks.Add((New-OstfCheck 'host firewall rules' ($rules.Count -ge 3) "$($rules.Count) block rules"))
    $machine = Get-VM -Name $Vm.name -ErrorAction SilentlyContinue
    if (-not $machine) {
        $checks.Add((New-OstfCheck 'vm' $false "$($Vm.name) does not exist"))
        return $checks
    }
    $checks.Add((New-OstfCheck 'vm' $true "$($Vm.name), generation $($machine.Generation)"))
    $checkpoint = Get-VMSnapshot -VMName $Vm.name -Name $Vm.checkpoint -ErrorAction SilentlyContinue
    $checks.Add((New-OstfCheck 'clean checkpoint' ($null -ne $checkpoint) $Vm.checkpoint))
    $nics = @(Get-VMNetworkAdapter -VMName $Vm.name)
    $nicOk = $nics.Count -eq 1 -and $nics[0].SwitchName -eq $Vm.switch
    $checks.Add((New-OstfCheck 'single adapter on the internal switch' $nicOk `
                (($nics | ForEach-Object { "$($_.Name)->$($_.SwitchName)" }) -join ', ')))
    $guestService = Get-VMIntegrationService -VMName $Vm.name | Where-Object { $_.Name -like '*Guest Service*' }
    $checks.Add((New-OstfCheck 'guest service interface off' ($null -eq $guestService -or -not $guestService.Enabled)))
    $checks
}

function Assert-OstfIsolation([hashtable] $Vm) {
    $switch = Get-VMSwitch -Name $Vm.switch
    if ($switch.SwitchType -ne 'Internal') { throw "switch $($Vm.switch) is not Internal" }
    $nics = @(Get-VMNetworkAdapter -VMName $Vm.name)
    if ($nics.Count -ne 1 -or $nics[0].SwitchName -ne $Vm.switch) {
        throw 'the VM must have exactly one network adapter, connected to the internal switch'
    }
    $guestService = Get-VMIntegrationService -VMName $Vm.name | Where-Object { $_.Name -like '*Guest Service*' }
    if ($guestService -and $guestService.Enabled) { throw 'the Guest Service Interface must be disabled' }
}

function Reset-OstfVm {
    param([Parameter(Mandatory)] [hashtable] $Vm)
    Import-Module Hyper-V
    $machine = Get-VM -Name $Vm.name
    if ($machine.State -ne 'Off') { Stop-VM -VM $machine -TurnOff -Force }
    Restore-VMSnapshot -VMName $Vm.name -Name $Vm.checkpoint -Confirm:$false
}

function New-OstfCredential([string] $User, [string] $Password) {
    [pscredential]::new($User, (ConvertTo-SecureString $Password -AsPlainText -Force))
}

function New-OstfSession([hashtable] $Vm, [string] $User, [string] $Password, [int] $TimeoutSeconds) {
    $credential = New-OstfCredential $User $Password
    $deadline = (Get-Date).AddSeconds($TimeoutSeconds)
    while ((Get-Date) -lt $deadline) {
        try { return New-PSSession -VMName $Vm.name -Credential $credential -ErrorAction Stop }
        catch { Start-Sleep -Seconds 3 }
    }
    throw "PowerShell Direct session for $User did not open within $TimeoutSeconds seconds"
}

function Start-OstfVm([hashtable] $Vm, [hashtable] $Guest) {
    Import-Module Hyper-V
    Reset-OstfVm -Vm $Vm
    Assert-OstfIsolation $Vm
    Start-VM -Name $Vm.name
    New-OstfSession $Vm 'ostf-admin' $Guest.admin_password $Vm.boot_timeout
}

function Stop-OstfAgentProcesses($AdminSession) {
    Invoke-Command -Session $AdminSession {
        Get-Process -IncludeUserName -ErrorAction SilentlyContinue |
            Where-Object { $_.UserName -like '*\ostf-agent' } |
            Stop-Process -Force -ErrorAction SilentlyContinue
    }
}

function Initialize-OstfGuest($AdminSession, [hashtable] $Job) {
    Invoke-Command -Session $AdminSession -ArgumentList $script:GuestRoot {
        param($root)
        foreach ($name in 'in', 'out', 'work', 'cred') {
            $path = Join-Path $root $name
            if (Test-Path $path) { Remove-Item $path -Recurse -Force }
            New-Item -ItemType Directory -Path $path | Out-Null
        }
    }
    $inputs = Join-Path $Job.in_dir '*'
    if (Test-Path $inputs) {
        Copy-Item -ToSession $AdminSession -Path $inputs -Destination "$script:GuestRoot\in\" -Recurse
    }
    $guestJob = @{
        role = $Job.role; family = $Job.family; head_sha = $Job.head_sha; base_sha = $Job.base_sha
        timeout = $Job.timeout; collect_patch = $Job.collect_patch; command = $Job.command
        phases = $Job.phases
    } | ConvertTo-Json -Depth 8
    Invoke-Command -Session $AdminSession -ArgumentList $script:GuestRoot, $guestJob {
        param($root, $json)
        [IO.File]::WriteAllText((Join-Path $root 'in\job.json'), $json)
    }
    $map = @{}
    $index = 0
    foreach ($relative in @($Job.credential_files.Keys)) {
        $bytes = [Convert]::FromBase64String($Job.credential_files[$relative])
        Invoke-Command -Session $AdminSession -ArgumentList $script:GuestRoot, $Job.family, $relative, $bytes {
            param($root, $family, $rel, $data)
            $destination = if ($rel.StartsWith('profile:')) { Join-Path 'C:\Users\ostf-agent' $rel.Substring(8) }
            else { Join-Path (Join-Path $root "cred\$family") $rel }
            New-Item -ItemType Directory -Force -Path (Split-Path $destination) | Out-Null
            [IO.File]::WriteAllBytes($destination, $data)
        }
        $map["$index"] = $relative
        $index++
    }
    Invoke-Command -Session $AdminSession -ArgumentList $script:GuestRoot {
        param($root)
        & icacls (Join-Path $root 'in') /inheritance:r /grant:r 'ostf-admin:(OI)(CI)F' 'SYSTEM:(OI)(CI)F' 'ostf-agent:(OI)(CI)RX' | Out-Null
        foreach ($name in 'out', 'work', 'cred') {
            & icacls (Join-Path $root $name) /inheritance:r /grant:r 'ostf-admin:(OI)(CI)F' 'SYSTEM:(OI)(CI)F' 'ostf-agent:(OI)(CI)M' | Out-Null
        }
    }
    $map
}

function Receive-OstfOutputs($AdminSession, [hashtable] $Job, [hashtable] $CredentialMap) {
    Stop-OstfAgentProcesses $AdminSession
    $listing = Invoke-Command -Session $AdminSession -ArgumentList $script:GuestRoot {
        param($root)
        Get-ChildItem -LiteralPath (Join-Path $root 'out') -Force | ForEach-Object {
            [pscustomobject]@{
                Name = $_.Name; Length = $(if ($_.PSIsContainer) { -1 } else { $_.Length })
                Reparse = [bool]($_.Attributes -band [IO.FileAttributes]::ReparsePoint)
            }
        }
    }
    foreach ($item in @($listing)) {
        if (-not $script:OutputLimits.ContainsKey($item.Name)) { continue }
        if ($item.Reparse -or $item.Length -lt 0 -or $item.Length -gt $script:OutputLimits[$item.Name]) { continue }
        Copy-Item -FromSession $AdminSession -LiteralPath "$script:GuestRoot\out\$($item.Name)" -Destination $Job.out_dir
    }
    $credentialDir = Join-Path $Job.out_dir 'cred'
    New-Item -ItemType Directory -Force -Path $credentialDir | Out-Null
    $returned = @{}
    foreach ($index in @($CredentialMap.Keys)) {
        $relative = $CredentialMap[$index]
        $guestPath = if ($relative.StartsWith('profile:')) { Join-Path 'C:\Users\ostf-agent' $relative.Substring(8) }
        else { Join-Path "$script:GuestRoot\cred\$($Job.family)" $relative }
        $info = Invoke-Command -Session $AdminSession -ArgumentList $guestPath {
            param($path)
            if (-not (Test-Path -LiteralPath $path -PathType Leaf)) { return $null }
            $file = Get-Item -LiteralPath $path -Force
            [pscustomobject]@{ Length = $file.Length; Reparse = [bool]($file.Attributes -band [IO.FileAttributes]::ReparsePoint) }
        }
        if ($null -eq $info -or $info.Reparse -or $info.Length -gt 100000) { continue }
        Copy-Item -FromSession $AdminSession -LiteralPath $guestPath -Destination (Join-Path $credentialDir "cred-$index")
        $returned[$index] = $relative
    }
    $returned
}

function Read-OstfStatus([string] $OutDir) {
    $path = Join-Path $OutDir 'status.json'
    if (-not (Test-Path -LiteralPath $path)) { return $null }
    try { Get-Content -LiteralPath $path -Raw | ConvertFrom-Json -AsHashtable } catch { $null }
}

function Invoke-OstfRun {
    param([Parameter(Mandatory)] [hashtable] $Job)
    $vm = $Job.vm
    $admin = $null
    $agent = $null
    try {
        $admin = Start-OstfVm $vm $Job.guest
        $credentialMap = Initialize-OstfGuest $admin $Job
        $agent = New-OstfSession $vm 'ostf-agent' $Job.guest.agent_password 120
        $phaseFailed = $false
        if ($Job.role -eq 'verify') {
            foreach ($phase in @($Job.phases)) {
                [Console]::Out.WriteLine("OSTF-PHASE $phase")
                if ([Console]::In.ReadLine() -ne 'continue') { throw 'phase handshake failed' }
                if ($phase -eq 'e2e') {
                    $code = Invoke-Command -Session $admin -ArgumentList $Job.timeout {
                        param($timeout)
                        & 'C:\Program Files\PowerShell\7\pwsh.exe' -NoProfile -File 'C:\ostf\bin\start-e2e.ps1' -TimeoutSeconds $timeout | Out-Null
                        $LASTEXITCODE
                    }
                }
                else {
                    $code = Invoke-Command -Session $agent -ArgumentList $phase, $Job.timeout {
                        param($name, $timeout)
                        & 'C:\Program Files\PowerShell\7\pwsh.exe' -NoProfile -File 'C:\ostf\bin\verify.ps1' -Phase $name -TimeoutSeconds $timeout | Out-Null
                        $LASTEXITCODE
                    }
                }
                if ($code -ne 0) { $phaseFailed = $true; break }
            }
        }
        else {
            Invoke-Command -Session $agent -ArgumentList $Job.secret_env {
                param($variables)
                foreach ($name in @($variables.Keys)) {
                    [Environment]::SetEnvironmentVariable($name, $variables[$name], 'Process')
                }
                & 'C:\Program Files\PowerShell\7\pwsh.exe' -NoProfile -File 'C:\ostf\bin\run-agent.ps1' -JobFile 'C:\ostf\in\job.json' | Out-Null
            } | Out-Null
        }
        $returned = Receive-OstfOutputs $admin $Job $credentialMap
        $status = Read-OstfStatus $Job.out_dir
        if ($Job.role -eq 'verify') {
            $result = if ($phaseFailed) { 'failed' } else { 'ok' }
            return @{ status = $result; exit_code = $(if ($phaseFailed) { 1 } else { 0 }); detail = ''; credentials = $returned }
        }
        if ($null -eq $status) {
            return @{ status = 'infra_error'; detail = 'the guest runner wrote no status'; credentials = $returned }
        }
        $result = if ($status.timed_out) { 'timeout' } elseif ($status.exit_code -eq 0) { 'ok' } else { 'failed' }
        @{ status = $result; exit_code = [int]$status.exit_code; detail = ''; credentials = $returned }
    }
    finally {
        foreach ($session in @($agent, $admin)) { if ($session) { Remove-PSSession $session -ErrorAction SilentlyContinue } }
        Reset-OstfVm -Vm $vm
    }
}

function Invoke-OstfProbe {
    param([Parameter(Mandatory)] [hashtable] $Job)
    $vm = $Job.vm
    $admin = $null
    $agent = $null
    $outDir = Join-Path ([IO.Path]::GetTempPath()) ("ostf-probe-" + [guid]::NewGuid())
    New-Item -ItemType Directory -Path $outDir | Out-Null
    try {
        $admin = Start-OstfVm $vm $Job.guest
        $null = Initialize-OstfGuest $admin @{
            in_dir = $outDir; role = 'probe'; family = ''; head_sha = ''; base_sha = ''; timeout = 600
            collect_patch = $false; command = $null; phases = @(); credential_files = @{}
        }
        $agent = New-OstfSession $vm 'ostf-agent' $Job.guest.agent_password 120
        Invoke-Command -Session $agent -ArgumentList $vm.host_ip, $vm.proxy_port, $Job.allowed_host {
            param($hostIp, $port, $allowed)
            & 'C:\Program Files\PowerShell\7\pwsh.exe' -NoProfile -File 'C:\ostf\bin\probe.ps1' -HostIp $hostIp -ProxyPort $port -AllowedHost $allowed | Out-Null
        } | Out-Null
        $null = Receive-OstfOutputs $admin @{ out_dir = $outDir; family = '' } @{}
        $path = Join-Path $outDir 'probe.json'
        if (-not (Test-Path $path)) { return @{ checks = @(New-OstfCheck 'probe' $false 'no probe output') } }
        $parsed = Get-Content $path -Raw | ConvertFrom-Json -AsHashtable
        $checks = foreach ($check in @($parsed.checks)) {
            New-OstfCheck ([string]$check.name).Substring(0, [Math]::Min(80, ([string]$check.name).Length)) ([bool]$check.ok) ([string]$check.detail)
        }
        @{ checks = @($checks) }
    }
    finally {
        foreach ($session in @($agent, $admin)) { if ($session) { Remove-PSSession $session -ErrorAction SilentlyContinue } }
        Reset-OstfVm -Vm $vm
        Remove-Item $outDir -Recurse -Force -ErrorAction SilentlyContinue
    }
}

Export-ModuleMember -Function Test-OstfHost, Reset-OstfVm, Invoke-OstfRun, Invoke-OstfProbe
