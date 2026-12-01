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
    $ipv6 = Get-NetAdapterBinding -Name "vEthernet ($($Vm.switch))" -ComponentID ms_tcpip6 -ErrorAction SilentlyContinue
    $checks.Add((New-OstfCheck 'no IPv6 on the internal switch' ($null -ne $ipv6 -and -not $ipv6.Enabled)))
    $nat = @(Get-NetNat -ErrorAction SilentlyContinue | Where-Object {
            $_.InternalIPInterfaceAddressPrefix -like "$(($Vm.vm_ip -split '\.')[0..2] -join '.').*" })
    $checks.Add((New-OstfCheck 'no NAT for the VM subnet' ($nat.Count -eq 0)))
    $rules = @(Get-NetFirewallRule -DisplayName 'OpenSkiTime factory - block VM*' -ErrorAction SilentlyContinue |
            Where-Object { $_.Enabled -eq 'True' -and $_.Action -eq 'Block' })
    $checks.Add((New-OstfCheck 'host firewall rules' ($rules.Count -ge 6) "$($rules.Count) block rules"))
    $machine = Get-VM -Name $Vm.name -ErrorAction SilentlyContinue
    if (-not $machine) {
        $checks.Add((New-OstfCheck 'vm' $false "$($Vm.name) does not exist"))
        return $checks
    }
    $checks.Add((New-OstfCheck 'vm' $true "$($Vm.name), generation $($machine.Generation)"))
    if (-not (Get-VMSnapshot -VMName $Vm.name -Name $Vm.checkpoint -ErrorAction SilentlyContinue) -and
        $machine.State -ne 'Running') {
        Repair-OstfCheckpoint $Vm  # only when 'clean' is missing after an interrupted refresh
    }
    $checkpoint = Get-VMSnapshot -VMName $Vm.name -Name $Vm.checkpoint -ErrorAction SilentlyContinue
    # A running refresh renames the checkpoints for a moment; the next reset repairs a promotion
    # that was interrupted (Repair-OstfCheckpoint).
    $promoting = $machine.State -eq 'Running' -and @(Get-VMSnapshot -VMName $Vm.name -ErrorAction SilentlyContinue |
            Where-Object { $_.Name -in "$($Vm.checkpoint)-next", "$($Vm.checkpoint)-old" }).Count -gt 0
    $checks.Add((New-OstfCheck 'clean checkpoint' ($null -ne $checkpoint -or $promoting) $Vm.checkpoint))
    $nics = @(Get-VMNetworkAdapter -VMName $Vm.name)
    $nicOk = $nics.Count -eq 1 -and $nics[0].SwitchName -eq $Vm.switch
    $checks.Add((New-OstfCheck 'single adapter on the internal switch' $nicOk `
                (($nics | ForEach-Object { "$($_.Name)->$($_.SwitchName)" }) -join ', ')))
    $guestService = Get-VMIntegrationService -VMName $Vm.name | Where-Object { $_.Name -like '*Guest Service*' }
    $checks.Add((New-OstfCheck 'guest service interface off' ($null -eq $guestService -or -not $guestService.Enabled)))
    if ($Vm.ContainsKey('isolated') -and $Vm.isolated) {
        $checks.Add((New-OstfCheck 'port ACLs keep VMs apart' (Test-OstfPortAcl $Vm) $Vm.vm_ip))
    }
    $checks
}

function Test-OstfPortAcl([hashtable] $Vm) {
    # With several VMs on the internal switch, port ACLs on each VM's adapter allow IP traffic
    # only to and from the host address, so one VM cannot reach another.
    $acls = @(Get-VMNetworkAdapterAcl -VMName $Vm.name -ErrorAction SilentlyContinue)
    # Hyper-V stores a 'Both' rule as one inbound and one outbound entry.
    $hostForms = @($Vm.host_ip, "$($Vm.host_ip)/32")
    $has = {
        param($action, $forms)
        $matching = @($acls | Where-Object { "$($_.Action)" -eq $action -and "$($_.RemoteAddress)" -in $forms })
        $directions = @($matching | ForEach-Object { "$($_.Direction)" })
        ($directions -contains 'Both') -or (($directions -contains 'Inbound') -and ($directions -contains 'Outbound'))
    }
    # Any other Allow rule (a peer VM, the subnet) would be more specific than the deny-all.
    $extra = @($acls | Where-Object { "$($_.Action)" -eq 'Allow' -and "$($_.RemoteAddress)" -notin $hostForms })
    (& $has 'Allow' $hostForms) -and (& $has 'Deny' @('0.0.0.0/0')) -and (& $has 'Deny' @('::/0')) -and $extra.Count -eq 0
}

function Assert-OstfIsolation([hashtable] $Vm) {
    $switch = Get-VMSwitch -Name $Vm.switch
    if ($switch.SwitchType -ne 'Internal') { throw "switch $($Vm.switch) is not Internal" }
    $nics = @(Get-VMNetworkAdapter -VMName $Vm.name)
    if ($nics.Count -ne 1 -or $nics[0].SwitchName -ne $Vm.switch) {
        throw 'the VM must have exactly one network adapter, connected to the internal switch'
    }
    if ($Vm.ContainsKey('isolated') -and $Vm.isolated -and -not (Test-OstfPortAcl $Vm)) {
        throw 'the VM adapter lacks the port ACLs that keep VMs apart (New-OstfPool.ps1 -AclOnly)'
    }
    $guestService = Get-VMIntegrationService -VMName $Vm.name | Where-Object { $_.Name -like '*Guest Service*' }
    if ($guestService -and $guestService.Enabled) { throw 'the Guest Service Interface must be disabled' }
    $ipv6 = Get-NetAdapterBinding -Name "vEthernet ($($Vm.switch))" -ComponentID ms_tcpip6
    if ($ipv6.Enabled) { throw 'IPv6 must be disabled on the internal switch adapter' }
}

function Reset-OstfVm {
    param([Parameter(Mandatory)] [hashtable] $Vm)
    Import-Module Hyper-V
    $machine = Get-VM -Name $Vm.name
    if ($machine.State -ne 'Off') { Stop-VM -VM $machine -TurnOff -Force }
    Repair-OstfCheckpoint $Vm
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
        foreach ($name in 'in', 'out', 'cred') {
            $path = Join-Path $root $name
            if (Test-Path $path) { Remove-Item $path -Recurse -Force }
            New-Item -ItemType Directory -Path $path | Out-Null
        }
        # work\repo is the golden image's built checkout of master (see warm.ps1); keeping it
        # makes builds incremental. Everything else in work goes.
        $work = Join-Path $root 'work'
        if (-not (Test-Path $work)) { New-Item -ItemType Directory -Path $work | Out-Null }
        Get-ChildItem -LiteralPath $work -Force | Where-Object { $_.Name -ne 'repo' } | Remove-Item -Recurse -Force
        $repo = Get-Item -LiteralPath (Join-Path $work 'repo') -Force -ErrorAction SilentlyContinue
        if ($repo -and ($repo.Attributes -band [IO.FileAttributes]::ReparsePoint)) { Remove-Item -LiteralPath $repo.FullName -Force }
    }
    # The trusted guest scripts come from this deployed copy on every run, so a script change
    # takes effect without sealing the golden image again. The agent can only read them.
    foreach ($file in Get-ChildItem -LiteralPath (Join-Path $PSScriptRoot 'guest') -Filter '*.ps1' -File) {
        Copy-Item -ToSession $AdminSession -LiteralPath $file.FullName -Destination (Join-Path $script:GuestRoot "bin\$($file.Name)") -Force
    }
    Invoke-Command -Session $AdminSession -ArgumentList $script:GuestRoot {
        param($root)
        & icacls (Join-Path $root 'bin') /reset /T | Out-Null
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
        # Re-applying the work folder's ACL would walk the whole built checkout; the golden image
        # already has it from the refresh run that created the checkout.
        $names = if (Test-Path (Join-Path $root 'work\repo')) { 'out', 'cred' } else { 'out', 'work', 'cred' }
        foreach ($name in $names) {
            & icacls (Join-Path $root $name) /inheritance:r /grant:r 'ostf-admin:(OI)(CI)F' 'SYSTEM:(OI)(CI)F' 'ostf-agent:(OI)(CI)M' | Out-Null
        }
    }
    $map
}

function Update-OstfCheckpoint([hashtable] $Vm) {
    # Replace 'clean' with the running VM's current state: take '<clean>-next', rename the old
    # one to '<clean>-old', promote '-next', then remove '-old'. Repair-OstfCheckpoint finishes
    # or undoes an interrupted promotion, so the VM always ends up with a 'clean' checkpoint.
    $next = "$($Vm.checkpoint)-next"
    $old = "$($Vm.checkpoint)-old"
    Repair-OstfCheckpoint $Vm
    Get-VMSnapshot -VMName $Vm.name -Name $next -ErrorAction SilentlyContinue | Remove-VMSnapshot
    Checkpoint-VM -Name $Vm.name -SnapshotName $next
    Get-VMSnapshot -VMName $Vm.name -Name $Vm.checkpoint | Rename-VMSnapshot -NewName $old
    Get-VMSnapshot -VMName $Vm.name -Name $next | Rename-VMSnapshot -NewName $Vm.checkpoint
    Get-VMSnapshot -VMName $Vm.name -Name $old | Remove-VMSnapshot
}

function Repair-OstfCheckpoint([hashtable] $Vm) {
    $names = @(Get-VMSnapshot -VMName $Vm.name -ErrorAction SilentlyContinue | ForEach-Object Name)
    $next = "$($Vm.checkpoint)-next"
    $old = "$($Vm.checkpoint)-old"
    if ($names -notcontains $Vm.checkpoint) {
        # Interrupted between the renames: '-next' is complete (it was taken first), else '-old'.
        $candidate = if ($names -contains $next) { $next } elseif ($names -contains $old) { $old } else { $null }
        if ($candidate) { Get-VMSnapshot -VMName $Vm.name -Name $candidate | Rename-VMSnapshot -NewName $Vm.checkpoint }
    }
    if (@(Get-VMSnapshot -VMName $Vm.name -Name $Vm.checkpoint -ErrorAction SilentlyContinue).Count -gt 0) {
        foreach ($extra in $next, $old) {
            Get-VMSnapshot -VMName $Vm.name -Name $extra -ErrorAction SilentlyContinue | Remove-VMSnapshot
        }
    }
}

function Receive-OstfOutputs($AdminSession, [hashtable] $Job, [hashtable] $CredentialMap, [switch] $KeepSession) {
    if (-not $KeepSession) { Stop-OstfAgentProcesses $AdminSession }
    $listing = Invoke-Command -Session $AdminSession -ArgumentList $script:GuestRoot {
        param($root)
        $out = Get-Item -LiteralPath (Join-Path $root 'out') -Force
        # The agent can modify the output folder itself; a junction there would redirect the
        # admin session's copies, so then nothing is collected.
        if ($out.Attributes -band [IO.FileAttributes]::ReparsePoint) { return }
        Get-ChildItem -LiteralPath $out.FullName -Force | ForEach-Object {
            [pscustomobject]@{
                Name = $_.Name; Length = $(if ($_.PSIsContainer) { -1 } else { $_.Length })
                Reparse = [bool]($_.Attributes -band [IO.FileAttributes]::ReparsePoint)
            }
        }
    }
    foreach ($item in @($listing | Where-Object { $null -ne $_ })) {
        if (-not $script:OutputLimits.ContainsKey($item.Name)) { continue }
        if ($item.Reparse -or $item.Length -lt 0 -or $item.Length -gt $script:OutputLimits[$item.Name]) { continue }
        Copy-Item -FromSession $AdminSession -LiteralPath "$script:GuestRoot\out\$($item.Name)" -Destination $Job.out_dir
    }
    $credentialDir = Join-Path $Job.out_dir 'cred'
    New-Item -ItemType Directory -Force -Path $credentialDir | Out-Null
    $returned = @{}
    foreach ($index in @($CredentialMap.Keys)) {
        $relative = $CredentialMap[$index]
        $root = if ($relative.StartsWith('profile:')) { 'C:\Users\ostf-agent' } else { "$script:GuestRoot\cred" }
        $rest = if ($relative.StartsWith('profile:')) { $relative.Substring(8) } else { "$($Job.family)/$relative" }
        $guestPath = Join-Path $root $rest
        $info = Invoke-Command -Session $AdminSession -ArgumentList $root, $rest {
            param($base, $tail)
            # Every component below the trusted root must be a real folder: an agent could
            # replace a folder with a junction to make the admin session read another file.
            $current = $base
            $reparse = [bool]((Get-Item -LiteralPath $current -Force).Attributes -band [IO.FileAttributes]::ReparsePoint)
            foreach ($part in $tail.Split([char[]]@([char]47, [char]92))) {
                $current = Join-Path $current $part
                if (-not (Test-Path -LiteralPath $current)) { return $null }
                $item = Get-Item -LiteralPath $current -Force
                if ($item.Attributes -band [IO.FileAttributes]::ReparsePoint) { $reparse = $true }
            }
            if (-not (Test-Path -LiteralPath $current -PathType Leaf)) { return $null }
            [pscustomobject]@{ Length = $item.Length; Reparse = $reparse }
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
    try {
        $value = Get-Content -LiteralPath $path -Raw | ConvertFrom-Json -AsHashtable
        if ($value -is [hashtable]) { $value } else { $null }
    }
    catch { $null }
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
        if ($Job.role -in 'verify', 'refresh') {
            $phaseScript = if ($Job.role -eq 'refresh') { 'C:\ostf\bin\warm.ps1' } else { 'C:\ostf\bin\verify.ps1' }
            foreach ($phase in @($Job.phases)) {
                [Console]::Out.WriteLine("OSTF-PHASE $($Job.nonce) $phase")
                if ([Console]::In.ReadLine() -ne 'continue') { throw 'phase handshake failed' }
                # Guest output streams are discarded so guest code cannot write to the host's
                # control channel; only the exit code comes back.
                if ($phase -eq 'e2e') {
                    $code = Invoke-Command -Session $admin -ArgumentList $Job.timeout {
                        param($timeout)
                        & 'C:\Program Files\PowerShell\7\pwsh.exe' -NoProfile -File 'C:\ostf\bin\start-e2e.ps1' -TimeoutSeconds $timeout *> $null
                        $LASTEXITCODE
                    } 2>$null 3>$null 4>$null 5>$null 6>$null
                }
                else {
                    $code = Invoke-Command -Session $agent -ArgumentList $phaseScript, $phase, $Job.timeout {
                        param($script, $name, $timeout)
                        & 'C:\Program Files\PowerShell\7\pwsh.exe' -NoProfile -File $script -Phase $name -TimeoutSeconds $timeout *> $null
                        $LASTEXITCODE
                    } 2>$null 3>$null 4>$null 5>$null 6>$null
                }
                $code = @($code)
                if ($code.Count -ne 1 -or $code[0] -isnot [int] -or $code[0] -ne 0) { $phaseFailed = $true; break }
            }
        }
        else {
            Invoke-Command -Session $agent -ArgumentList $Job.secret_env {
                param($variables)
                foreach ($name in @($variables.Keys)) {
                    [Environment]::SetEnvironmentVariable($name, $variables[$name], 'Process')
                }
                & 'C:\Program Files\PowerShell\7\pwsh.exe' -NoProfile -File 'C:\ostf\bin\run-agent.ps1' -JobFile 'C:\ostf\in\job.json' *> $null
            } *> $null
        }
        if ($Job.role -eq 'refresh') {
            # The log comes back for diagnosis; the agent's desktop session keeps running because
            # the checkpoint must capture it (the real-window tests need an interactive desktop).
            $null = Receive-OstfOutputs $admin $Job @{} -KeepSession
            if ($phaseFailed) {
                return @{ status = 'failed'; exit_code = 1; detail = 'the golden refresh build failed; the old checkpoint stays'; credentials = @{} }
            }
            Invoke-Command -Session $admin -ArgumentList $script:GuestRoot {
                param($root)
                foreach ($name in 'in', 'out', 'cred') { Get-ChildItem -LiteralPath (Join-Path $root $name) -Force | Remove-Item -Recurse -Force }
                Get-ChildItem -LiteralPath (Join-Path $root 'work') -Force | Where-Object { $_.Name -ne 'repo' } | Remove-Item -Recurse -Force
            }
            foreach ($session in @($agent, $admin)) { Remove-PSSession $session -ErrorAction SilentlyContinue }
            $agent = $null; $admin = $null
            Update-OstfCheckpoint $vm
            return @{ status = 'ok'; exit_code = 0; detail = 'golden checkpoint refreshed'; credentials = @{} }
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
        $rawCode = $status['exit_code']
        $exitCode = if ($rawCode -is [long] -or $rawCode -is [int]) { [int]$rawCode } else { $null }
        $timedOut = $status.ContainsKey('timed_out') -and $status['timed_out'] -eq $true
        if ($null -eq $exitCode -and -not $timedOut) {
            return @{ status = 'infra_error'; detail = 'the guest runner wrote an invalid status'; credentials = $returned }
        }
        $result = if ($timedOut) { 'timeout' } elseif ($exitCode -eq 0) { 'ok' } else { 'failed' }
        @{ status = $result; exit_code = $(if ($null -eq $exitCode) { -1 } else { $exitCode }); detail = ''; credentials = $returned }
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
            & 'C:\Program Files\PowerShell\7\pwsh.exe' -NoProfile -File 'C:\ostf\bin\probe.ps1' -HostIp $hostIp -ProxyPort $port -AllowedHost $allowed *> $null
        } *> $null
        $null = Receive-OstfOutputs $admin @{ out_dir = $outDir; family = '' } @{}
        $path = Join-Path $outDir 'probe.json'
        if (-not (Test-Path $path)) { return @{ checks = @(New-OstfCheck 'probe' $false 'no probe output') } }
        $parsed = try { Get-Content $path -Raw | ConvertFrom-Json -AsHashtable } catch { $null }
        if ($parsed -isnot [hashtable] -or -not $parsed.ContainsKey('checks')) {
            return @{ checks = @(New-OstfCheck 'probe' $false 'invalid probe output') }
        }
        $checks = foreach ($check in @($parsed['checks'] | Where-Object { $_ -is [hashtable] })) {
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
