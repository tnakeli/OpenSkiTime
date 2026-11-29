# Factory architecture

The factory is a small, deterministic Python program that lets local AI coding agents (Claude Code, Codex CLI, Antigravity) triage issues, implement maintainer-approved work orders and review each other's work, with GitHub as the shared board. The maintainer stays Product Owner and Chief Architect: nothing is implemented without an approved work order, and nothing is merged automatically.

> AI decides how to solve a problem. Deterministic software decides what AI is authorized to do.

## Two trust domains

| | Trusted control plane | Untrusted execution plane |
|---|---|---|
| Where | Windows host, Python 3.12 standard library | One Hyper-V Windows 11 VM (`ostf-agent`) |
| Runs | `factory/factory.py` from a deployed, hash-checked copy | Agent CLIs, builds, tests, the real-window E2E suite |
| Holds | GitHub token (in memory), approvals, work orders, state, audit log, DPAPI-protected secrets | A disposable checkout, the work order, one provider credential per run |
| Network | Normal | Only the orchestrator's egress proxy (deny by default) |

The orchestrator never executes agent-generated code, commands or scripts. Agent output reaches the host only as data (a patch, a JSON report, a capped log) and is validated before anything is published.

## Components

| Module | Responsibility |
|---|---|
| `ostf/config.py` | Strict TOML configuration. Unknown keys are errors; protected paths can only be extended. |
| `ostf/state.py` | Atomic JSON records (temp file, fsync, `os.replace`) and a single-instance lock. |
| `ostf/audit.py`, `ostf/redact.py` | Append-only JSON-lines audit log; secret and e-mail redaction. |
| `ostf/workorder.py` | Work order schema, canonical JSON, SHA-256, write-once storage, path rules. |
| `ostf/approval.py` | Command parsing and approval verification (pure functions). |
| `ostf/render.py` | Safe rendering of everything published on GitHub. |
| `ostf/policy.py` | Patch parser and output validation. |
| `ostf/github.py` | REST client with a closed operation set (no merge, release, delete or settings calls) and a read-only wrapper for dry runs. |
| `ostf/gitops.py` | Trusted publishing clone: apply, re-validate, commit, push (never forced). |
| `ostf/proxy.py` | Deny-by-default CONNECT proxy for the VM. |
| `ostf/hyperv.py`, `vm/*.ps1` | Hyper-V backend: restore checkpoint, stage files over PowerShell Direct, run, collect, restore. |
| `ostf/agents.py` | How each CLI is invoked in the VM and how its output is parsed; usage-limit detection. |
| `ostf/prompts.py`, `prompts/*.md` | Trusted role instructions plus clearly fenced task data. |
| `ostf/orchestrator.py`, `ostf/triage.py`, `ostf/pipeline.py` | Scheduling, commands, budgets, triage and the implementation state machine. |

## Execution backend

All agent work runs through the `ExecutionBackend` interface (`ostf/backend.py`). Phase 1 has one real implementation, the Hyper-V VM. `FakeBackend` serves tests and dry runs, and `UnavailableBackend` fails closed when the VM or the proxy is not ready. A Linux backend can implement the same interface later.

Each run:

1. Turns the VM off and restores the `clean` checkpoint, and checks that its only adapter is on the Internal switch and the Guest Service Interface is off.
2. Starts the VM and opens PowerShell Direct sessions as `ostf-admin` (staging) and `ostf-agent` (work).
3. Copies a `git bundle` of the base or branch commit, the prompt, the work order and any credential file into the guest.
4. Runs the role as the standard user `ostf-agent`, with the proxy profile for that role.
5. Stops every `ostf-agent` process, lists the output folder, refuses reparse points, unexpected names and oversized files, and copies the rest to the host as data.
6. Turns the VM off and restores the checkpoint again.

Phase 1 runs one VM, so all runs are serialized. That is the required behavior until isolation and conflict handling are proven, and it also serializes the real-window tests.

## Why a Windows VM

OpenSkiTime is mainly a Windows desktop application. Developing and testing in Linux containers would hide failures in Windows-only tests (OCR, Timy USB, DPAPI, parts of Avalonia) and in Windows behavior (paths, file locking and SQLite on NTFS, line endings, culture, rendering) until CI, with long fix loops, and would rule out the FlaUI suite. The VM runs the same commands as `DEVELOPMENT.md` and the Windows CI.

## Reused project practices

- AGENTS.md engineering rules and code review priorities are the agents' instructions; the factory adds only role prompts.
- The AGENTS.md pre-PR review: an independent reviewer from Codex or Gemini, both for timing or persistence changes, never changed because of what it found, named with the reviewed commit.
- GitHub Actions (`ci.yml`) with the ruleset's required checks stays the authoritative merge gate.
- The repository's secret-scanning stays in CI; the factory adds its own pre-publication scan.

## Runtime layout (outside the repository)

```text
C:\OpenSkiTimeFactory\
  app\<commit>\       deployed orchestrator (git archive + manifest.json)
  config.toml         private configuration
  state\              records, write-once work orders, approvals, audit.jsonl, DPAPI secrets
  state-dryrun\       separate state for dry runs
  publish\OpenSkiTime trusted publishing clone (hooks disabled)
  staging\            per-run transfer folders (deleted after each run)
  vm\                 the VM's virtual disk
```
