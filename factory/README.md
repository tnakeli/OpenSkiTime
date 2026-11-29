# OpenSkiTime factory

A deterministic orchestrator that lets local AI coding agents triage issues, implement maintainer-approved work orders in an isolated Windows VM, and review each other's work through GitHub. It is development tooling: nothing in the OpenSkiTime application depends on it.

- [Architecture](../docs/factory/architecture.md)
- [Security model](../docs/factory/security-model.md)
- [Workflow, commands and labels](../docs/factory/workflow.md)
- [Installation on Windows](../docs/factory/installation.md)

## Layout

```text
factory.py            command line (start, stop, pause, resume, status, agents, queue, history, doctor, ...)
ostf/                 orchestrator package (Python standard library only)
prompts/              trusted role instructions (develop, review, triage)
schemas/              JSON Schemas for structured agent output
vm/                   Hyper-V host scripts and guest runners (PowerShell 7)
config.example.toml   configuration template
install-task.ps1      optional Windows scheduled task
tests/                unit and scenario tests with a fake GitHub, a scripted VM and real git
```

## Tests

```bash
python -m unittest discover -s factory/tests -t factory/tests
```

The scenario tests drive the whole pipeline (triage, approval, development, verification, publishing, cross-review, CI, ready) against a fake GitHub, a scripted execution backend and a real local git remote. They do not prove VM isolation; `factory.py doctor --isolation` probes the real boundary.

## Dry run

```bash
python factory/factory.py --config <config.toml> start --dry-run --once
```

A dry run reads GitHub but records every mutation instead of performing it, uses canned agent output instead of real agents, never starts implementation, and keeps its state in `state-dryrun`.
