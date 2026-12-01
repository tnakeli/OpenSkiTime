# Factory installation (Windows)

This sets up the factory on a dedicated Windows 11 Pro machine. Steps marked **(admin)** need an elevated PowerShell 7. Nothing here starts autonomous work: that only happens with `factory.py start` (step 10).

## 1. Prerequisites

- Windows 11 Pro with virtualization enabled, at least 32 GB RAM and 200 GB free disk.
- Python 3.12 (`py -3.12`), Git, GitHub CLI signed in as the maintainer (`gh auth login`), PowerShell 7.
- A Windows 11 ISO and a licence for the VM.
- Factory-only logins for the AI providers you enable (see step 6). Do not reuse the credentials of your own desktop CLIs.

## 2. Hyper-V (admin, once)

```powershell
Enable-WindowsOptionalFeature -Online -FeatureName Microsoft-Hyper-V-All
Add-LocalGroupMember -Group 'Hyper-V Administrators' -Member "$env:USERDOMAIN\$env:USERNAME"
```

Restart, then sign in again. WSL 2 keeps working alongside Hyper-V. The factory itself runs without elevation; membership of *Hyper-V Administrators* is enough.

## 3. Deploy the orchestrator

From a clean checkout of `master` that contains the factory:

```powershell
py -3.12 factory\factory.py deploy --home C:\OpenSkiTimeFactory
Copy-Item factory\config.example.toml C:\OpenSkiTimeFactory\config.toml
gh api user --jq .id   # your immutable GitHub user ID
```

Edit `C:\OpenSkiTimeFactory\config.toml`: set `maintainer_ids` to that ID and set `git_author_name` and `git_author_email` (for example your GitHub noreply address). Keep this file out of the repository.

The orchestrator then always runs from `C:\OpenSkiTimeFactory\app\<commit>\`. `start` refuses to run from a copy whose files differ from its `manifest.json`. Redeploy after every factory change. In the commands below:

```powershell
$app = "C:\OpenSkiTimeFactory\app\$((Get-Content C:\OpenSkiTimeFactory\app\current.txt).Trim())"
function factory { py -3.12 "$app\factory.py" --config C:\OpenSkiTimeFactory\config.toml @args }
```

## 4. Internal network (admin, once)

```powershell
pwsh -File "$app\vm\New-OstfSwitch.ps1"
```

This creates the Internal switch `ostf-internal` (host `172.31.250.1/24`, no NAT) and host firewall rules that block everything from the VM subnet except the egress proxy port 8443.

## 5. The VM (admin, once)

```powershell
pwsh -File "$app\vm\New-OstfVm.ps1" -IsoPath D:\Win11.iso
vmconnect localhost ostf-agent
```

Install Windows 11 with a local account. The VM starts on the *Default Switch*, so it has internet for setup. Inside the VM, in an elevated PowerShell:

```powershell
winget install --id Git.Git --exact
git clone https://github.com/tnakeli/OpenSkiTime.git C:\setup\OpenSkiTime
cd C:\setup\OpenSkiTime\factory\vm
git checkout <the deployed commit>
.\Setup-OstfGuest.ps1 -AdminPassword (Read-Host -AsSecureString) -AgentPassword (Read-Host -AsSecureString)
```

This creates `ostf-admin` and `ostf-agent` (auto-logon), installs the pinned tools and guest scripts, disables Windows Update and warms the NuGet cache. Store the same passwords on the host:

```powershell
factory secrets set guest_admin_password
factory secrets set guest_agent_password
```

## 6. Provider logins (factory-only)

Secrets are stored per Windows user with DPAPI under `C:\OpenSkiTimeFactory\state\secrets`. They never appear in command lines or logs.

- **Claude Code.** On the host run `claude setup-token` with the factory's subscription, then `factory secrets set claude-token` and paste the token.
- **Codex.** In the VM (still on the Default Switch), signed in as `ostf-agent`:

  ```powershell
  Remove-Item Env:HTTPS_PROXY, Env:HTTP_PROXY   # the VM is not on the internal switch yet
  $env:CODEX_HOME = 'C:\Users\ostf-agent\codex-login'; codex login
  ```

  On the host:

  ```powershell
  $s = New-PSSession -VMName ostf-agent -Credential ostf-admin
  Copy-Item -FromSession $s 'C:\Users\ostf-agent\codex-login\auth.json' -Destination .\auth.json
  factory secrets set codex-cred-0 --file .\auth.json
  Remove-Item .\auth.json
  Invoke-Command -Session $s { Remove-Item C:\Users\ostf-agent\codex-login -Recurse -Force }
  ```

- **Gemini (Antigravity).** Antigravity stores its login in the Windows Credential Manager, so it is made inside the VM and kept in the golden image. With the VM open for maintenance (`Set-OstfGolden.ps1 -Mode Open`, adapter on DHCP, machine proxy cleared), sign in on the `ostf-agent` desktop in a new PowerShell window after `Remove-Item Env:HTTPS_PROXY, Env:HTTP_PROXY, Env:NO_PROXY`: run `agy`, then check with `agy -p "Reply with OK"`. Restore the static address and proxy, then seal. Keep Gemini on `review` and `triage` until a headless edit mode is verified for `develop`.

Never leave provider credentials in the VM before sealing.

## 7. Seal the golden image

Inside the VM, set the static address as printed by `Setup-OstfGuest.ps1` (the internet connection drops), shut the VM down, then on the host:

```powershell
pwsh -File "$app\vm\Set-OstfGolden.ps1" -Mode Seal
```

The VM is now on `ostf-internal` with a `clean` checkpoint taken at the auto-logon desktop. Every factory run restores it before and after use. To update tools later, run `-Mode Open`, update, and `-Mode Seal` again. The built checkout of master is refreshed every night by the factory (`[vm] refresh_hour`).

### Parallel VMs (optional)

With the factory stopped, copy the sealed VM into a pool. The guest admin password goes on standard input:

```powershell
pwsh -File "$app\vm\New-OstfPool.ps1" -Names ostf-agent-2, ostf-agent-3 -Addresses 172.31.250.11, 172.31.250.12
```

The script shuts the VM down and copies it. Each copy gets its own address inside the guest and its own MAC address. Every VM in the pool gets dynamic memory (6 GB at start, 4 to 8 GB) and port ACLs that allow traffic only to and from the host, and each one is sealed with its own `clean` checkpoint. Then list the pool in `config.toml`:

```toml
[vm]
names = ["ostf-agent", "ostf-agent-2", "ostf-agent-3"]
vm_ips = ["172.31.250.10", "172.31.250.11", "172.31.250.12"]
```

`doctor` checks the port ACLs of every VM. A VM that fails its host check is left out until it passes again.

To change the memory settings or repair the port ACLs of an existing pool later, stop the factory and run the script with `-SettingsOnly` (for example `-SettingsOnly -MaximumBytes 8GB`). It shuts each VM down, applies the settings and seals it again, because the `clean` checkpoint restores the VM configuration.

## 8. Verify

```powershell
factory doctor                 # configuration, GitHub, secrets, Hyper-V, switch, firewall, checkpoint
factory doctor --isolation     # boots the VM and probes the boundary from inside as ostf-agent
```

Every isolation probe must pass: no direct internet, no host ports, no access to unlisted hosts through the proxy, the allowed provider reachable, the agent not an administrator, inputs and guest scripts read-only, an interactive desktop present.

Then enable the families you set up (`enabled = true`) and run:

```powershell
factory doctor --providers     # one tiny structured prompt per enabled family (uses a little budget)
```

If a provider fails because a host name is denied, the proxy's denial appears in `factory history`. Add the host to `[provider_hosts]` only after checking that it belongs to the provider.

## 9. Labels and dry run

```powershell
factory labels --apply           # creates the factory labels in the repository (a repository change)
factory start --dry-run --once   # real GitHub reads, no GitHub writes, no real agents
factory history --dry-run
```

## 10. Start

```powershell
factory start                    # foreground; Ctrl+C or `factory stop` ends it
```

For continuous operation register the logon task, which restarts the factory after a failure:

```powershell
pwsh -File "$app\install-task.ps1"             # shows what it would register
pwsh -File "$app\install-task.ps1" -Register
```

Day-to-day commands are in [workflow.md](workflow.md#operating). `factory stop --now` cancels a running VM job and restores the VM.

## Updating and removing

- **Factory update:** merge the change, `deploy` the new commit, restart the factory (or the task).
- **Tool update in the VM:** `Set-OstfGolden.ps1 -Mode Open`, update, then `-Mode Seal`.
- **Removal:** `Unregister-ScheduledTask 'OpenSkiTime Factory'`, delete the VM and the `ostf-internal` switch, remove the `OpenSkiTime factory - *` firewall rules and delete `C:\OpenSkiTimeFactory`.
