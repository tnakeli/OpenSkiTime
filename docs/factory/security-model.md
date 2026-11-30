# Factory security model

Prompt injection is assumed to succeed. No control depends on an AI model recognizing a malicious instruction; every control is enforced by deterministic code, the VM boundary or GitHub.

## Assets and threats

| Asset | Threat | Main controls |
|---|---|---|
| Authority to implement | Spoofed or replayed approval, injected text | Numeric user-ID allowlist, exact command bodies, hash binding, write-once work orders |
| The repository | Malicious or out-of-scope patch | Patch validation, protected paths, post-apply re-validation, no forced pushes, human merge |
| Host and credentials | Agent escaping its sandbox, exfiltration | Disposable VM, no shared folders, Internal switch with no NAT, egress proxy allowlist, host firewall |
| Factory policy | Agent changing its own rules | Factory code, CI, `AGENTS.md` and build files are forbidden paths; orchestrator runs from a deployed, hash-checked copy |
| Audit trail | Erasure or tampering | Append-only log with fsync, state outside the repository, every GitHub change mirrored in comments |

## Authorization

- Maintainer commands are accepted only from comments whose GitHub `user.id` is in `maintainer_ids` and whose `user.type` is `User`. Logins, display names, labels, `author_association` and claims in text are ignored.
- The whole trimmed comment body must be the command. Quoted, embedded or decorated commands never match.
- A command's effect and the comment cursor are saved in one write, so a crash never skips a command. Comments are read incrementally without a count limit. When the comments of a work order cannot be read, no step runs for it in that tick, so an unseen revoke can never be overtaken.
- A work order is presented only if it fits in one comment in full, and its text may not contain control or invisible formatting characters or `/factory`, so the maintainer sees exactly the hashed content.
- Edited comments (`created_at != updated_at`) are never accepted.
- An approval names the work order, revision and SHA-256. It is accepted only for the latest presented revision, only when the stored canonical file still hashes to the presented value, only when the comment is newer than the presentation, and only once per comment ID.
- The approval record (work order, revision, hash, maintainer ID, comment ID, timestamp) is the only authorization for implementation. Labels are display only.
- After approval, issue edits and comments never reach a prompt. Scope changes need a new revision and a new approval. `/factory revoke` stops the work, including a run in progress.

### Shared GitHub identity (accepted risk)

The maintainer chose to run the factory with the maintainer's own `gh` token, so factory comments carry the same user ID as the maintainer's. Two independent controls stop the factory's own text from ever counting as a command:

1. Everything the factory posts starts with the marker `<!-- openskitime-factory -->`, and a comment containing the marker is never a command.
2. The ID of every comment the factory posts is recorded, and those IDs are never commands.

Agent text is also rendered inside fences with command lines neutralized. A dedicated bot account with a token without the `workflow` scope is recommended for later: it would make the identities distinct and let GitHub itself reject workflow changes. `factory.py doctor` warns about both points.

## Input isolation

- Triage receives the issue only as a data file (`issue.json`) and runs with a provider-only network profile (no NuGet). Its output must match a strict schema; the factory renders it inside a fence and builds the proposed work order itself. The work order ID, issue and revision are set by the factory, not by the agent.
- A maintainer-only issue (author and every comment from allowlisted IDs) is trusted: its text becomes the work order's `specification`, with invisible characters removed and command look-alikes neutralized, and the approval hash freezes it. Issue bodies can only be edited by the author or repository collaborators, and any comment from someone else makes the issue untrusted again.
- Implementation and review receive only trusted role instructions, the approved work order (including a maintainer specification) and the repository. Review findings and verification logs passed back to a developer are marked as untrusted data, and the scope stays enforced by `allowed_paths`.
- MCP servers, user settings, slash commands and plugins are turned off in the agent invocations (`--strict-mcp-config` with an empty server list, `--setting-sources ""`, `--ignore-user-config`, `--ignore-rules`). The VM contains no GitHub credential and cannot reach GitHub.

## Network isolation

- The VM's only adapter is on an Internal Hyper-V switch with no NAT: there is no route to the internet or the LAN.
- The only exit is the orchestrator's CONNECT proxy, which allows port 443 only, matches host names against the active profile, refuses IP literals, resolves names on the host and connects only to public addresses (no loopback, private or link-local results, which stops DNS rebinding to host services). Denials are audited (rate-limited, with a count of suppressed entries). The proxy serves a bounded number of connections, so the VM cannot exhaust the orchestrator. A profile change closes all open tunnels. If the orchestrator stops, the proxy stops. With parallel VMs the profile belongs to the client address: each VM has its own, a change closes only that VM's tunnels, and an address outside the pool gets the `none` profile.
- With parallel VMs, port ACLs on each VM adapter allow IP traffic only to and from the host address (IPv4 and IPv6 otherwise denied), so a compromised run cannot reach another VM on the Internal switch. Every run checks these ACLs before it starts the VM and refuses to run without them.
- Profiles: `llm-<provider>` (that provider plus NuGet) for development and review, `llm-<provider>-only` for triage, `restore` (NuGet only) and `none` for verification.
- Host firewall rules block every inbound TCP port except the proxy, all UDP and ICMP from the VM subnet and, scoped to the switch interface, for every address family; block rules override existing allow rules such as SMB or RDP. IPv6 is disabled on the host side of the switch and in the guest, so link-local addresses cannot bypass the IPv4 rules. `doctor --isolation` probes both.
- The profile in force is re-checked when a tunnel is registered; a connection authorized under a profile that changed meanwhile is closed.

## Filesystem and process isolation

- No shared folders, no enhanced-session redirection, and the Guest Service Interface is off. Transfer uses PowerShell Direct over VMBus.
- Agents run as the standard user `ostf-agent`. Inputs and the trusted guest scripts are read-only for it; only the work, output and per-run credential folders are writable.
- Every run starts from and returns to the `clean` checkpoint, so nothing persists between runs, including anything a compromised agent planted.
- Guest output streams are discarded on the host. The control lines between the host script and the orchestrator (phase requests and the result) carry a random per-job nonce that never reaches the guest, phases are answered only in their declared order, and a result never overrides a timeout or cancellation.
- Files copied back from the guest are refused when any path component is a reparse point (junction or symbolic link). A refreshed credential is accepted back only with exactly the same nested JSON structure (list lengths included) and value types, and only if every changed string looks like a token (long, high-entropy, digits and letters) or a timestamp; those tokens are registered for secret scanning, so an agent cannot make ordinary words count as secrets.

## Output validation

Before anything is published, the patch must pass `ostf/policy.py`:

- only text changes, inside `allowed_paths`, outside the protected paths (case-insensitive), with safe path names (no traversal, `.git` segments, Windows device names, alternate data streams, non-ASCII or quoted paths);
- no renames or copies (agents' patches are produced with `--no-renames`), symbolic links, submodules or mode changes; binary content only for the image types (png, ico, jpg, jpeg, gif, webp) that the approved work order lists in `allow_binary_extensions` and the proposal shows; a binary block may contain only base85 data, so no diff can hide behind it; each file may declare its mode only once, and the mode on an `index` line may appear only on a plain modification;
- no change to any line that names or versions a package or project reference in a project, `.props` or `.targets` file, added or removed, unless dependency changes are allowed;
- size limits on files, added lines and bytes;
- no dependency or build-logic changes unless the work order allows them;
- no secrets (token patterns, plus exact matches of every credential the factory holds, also base64, hex and reversed);
- no e-mail addresses outside example domains, no `.ost`, database or FIS-list files;

The trusted clone then applies the patch with `git apply --check` and `git apply --index`, with hooks, fsmonitor and symlinks disabled, re-validates the resulting file list and the staged file modes (regular files only), and commits with a message written by the factory from the approved work order. Pushes are never forced; a branch that moved outside the factory blocks the task. After a crash, a pushed commit is adopted only if it has exactly one parent, the expected head, and its tree is exactly the result of applying the already validated and verified patch.

Review findings must match their schema; an approval verdict with critical or high findings is treated as a change request, and a change request without blocking findings still returns the work to the developer; findings about files outside the change are marked as such. Reviewers receive the exact branch diff as a file.

Everything the factory publishes (comments, pull request bodies and titles, issues) passes a final secret scan and redaction, whatever path the text took, including developer reports such as blockers and learnings. Agent output is also scanned value by value after JSON decoding, so escaped tokens are found. A work order containing text that would be redacted is not presented, because it could not be shown exactly as hashed. A review that carries a secret is discarded: it is neither stored nor forwarded to another family's VM. A triage assessment that carries one blocks the issue before any work order is stored.

## Protected paths

Forbidden for every work order (built in, configuration can only add more): `factory/`, `docs/factory/`, `.github/`, `.claude/`, `.codex/`, `.gemini/`, `.agents/`, `scripts/`, `deploy/`, every `AGENTS.md`, `CLAUDE.md`, `GEMINI.md` and their variants (`AGENTS.override.md`, `CLAUDE.local.md`, ...), agent and editor configuration folders at any depth (`.claude/`, `.codex/`, `.gemini/`, `.agents/`, `.cursor/`, `.vscode/`, `.idea/`, ...), `.mcp.json`, `.cursorrules`, `global.json`, `Directory.Build.props/targets`, `Directory.Packages.props`, `nuget.config`, `SECURITY.md`, `CODEOWNERS`, `skills-lock.json` and every `.git*` file or folder.

Sensitive (judged from the files the patch actually changes, never a reason to reject a work order; such a change is reviewed by every available independent reviewer, gets a warning in the pull request, and an unavailable reviewer is named there as missing): timing, domain rules, persistence, device input (including the Timy USB host and receipt recognition), and application files about timing, time entry, clocks, raw streams and decoders, capture, FIS, results, audit and migrations.

## Merge and release

The GitHub client has no merge, release, deployment, delete or settings operations; a test enforces the closed set. The factory marks a pull request ready only after an independent review of the exact head commit and passing required checks, and only if the branch still points at that commit; a branch moved by anyone else blocks the task. The maintainer reviews and merges. Branch protection is unchanged.

## Residual risks

- **Provider credentials in the VM.** Each run receives its family's factory-only credential. A compromised agent can read it during that run and could misuse it through the allowed provider endpoint. Credentials are dedicated to the factory, refreshed credential files are accepted back only with the same JSON shape, and they are scanned for in every output, but perfect credential isolation is not claimed.
- **Gemini's sign-in lives in the golden image.** Antigravity keeps its login in the Windows Credential Manager of `ostf-agent`, which cannot be copied in per run like a file. The login is made once in the VM and saved in the `clean` checkpoint, so it is present in every run and readable by an agent during that run, like the other providers' credentials. Gemini reviews and triage may only use read and search tools (`--settings` allow rules); edits, commands and URL fetches stay denied.
- **Exfiltration to allowed endpoints.** Source code and task data are sent to the AI provider by design. A compromised agent could also send data to the provider or encode it in NuGet requests.
- **Hostname allowlisting** cannot stop domain fronting through an allowed provider's CDN.
- **Shared maintainer token** (see above). Workflow and factory paths are blocked by the factory policy, not by GitHub.
- **Hyper-V escape** and host compromise are out of scope; keep the host patched.
- **Agent-run builds and tests** execute untrusted code inside the VM by design; their results are only advisory until GitHub CI passes.
- **Mock tests do not prove isolation.** `factory.py doctor --isolation` probes the real VM boundary and must pass before live operation.
- **Proxy profiles follow the source address.** With parallel VMs the proxy picks a VM's profile by the connection's source address, and the port ACLs restrict only the remote address. A process that became administrator inside a guest could take another VM's address and use that VM's current profile, for example to reach a provider during a verify run that has no network. The agent runs as a standard user, so this needs a privilege escalation in the guest first. Hyper-V extended port ACLs that also bind the local address would close this.
- **Unverified provider details.** The exact provider host names, the credential file locations of Codex and Antigravity in the guest, `HTTPS_PROXY` support in each CLI and a headless Antigravity mode that can run builds are verified on the real VM; each family stays disabled until `doctor --providers` passes for it.
