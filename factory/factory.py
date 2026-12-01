#!/usr/bin/env python3
"""OpenSkiTime factory command line.

    python factory.py start [--dry-run] [--once]
    python factory.py stop [--now] | pause | resume
    python factory.py status | agents | queue | history [--work-order OST-0042]
    python factory.py doctor [--isolation] [--providers]
    python factory.py deploy --home C:\\OpenSkiTimeFactory
    python factory.py secrets set <name> [--file PATH] | secrets list
    python factory.py labels --apply
"""

from __future__ import annotations

import argparse
import getpass
import hashlib
import json
import os
import subprocess
import sys
import tarfile
import time
from pathlib import Path

APP_DIR = Path(__file__).resolve().parent
# Ticks that found work run again at once, at most this many in a row (each one polls GitHub).
MAX_IMMEDIATE_TICKS = 5
IMMEDIATE_TICK_SECONDS = 2
sys.path.insert(0, str(APP_DIR))

from ostf import VERSION  # noqa: E402
from ostf.audit import Audit  # noqa: E402
from ostf.backend import FakeBackend, RunRequest, RunResult, UnavailableBackend  # noqa: E402
from ostf.clock import Clock  # noqa: E402
from ostf.config import FAMILIES, Config, ConfigError, load_config  # noqa: E402
from ostf.github import GitHubError, ReadOnlyGitHub, RestGitHub, token_from_gh  # noqa: E402
from ostf.gitops import Git  # noqa: E402
from ostf.hyperv import HyperVBackend  # noqa: E402
from ostf.orchestrator import Orchestrator  # noqa: E402
from ostf.proxy import EgressProxy  # noqa: E402
from ostf.redact import SecretMatcher  # noqa: E402
from ostf.secrets import SecretError, SecretStore  # noqa: E402
from ostf.state import InstanceLock, Store, atomic_write_json, read_json  # noqa: E402

DEFAULT_CONFIG = Path(os.environ.get("OSTF_CONFIG", r"C:\OpenSkiTimeFactory\config.toml"))


# ---------------------------------------------------------------------------------------
# Wiring
# ---------------------------------------------------------------------------------------
def manifest_problems(app_dir: Path = APP_DIR) -> list[str]:
    manifest = read_json(app_dir / "manifest.json")
    if manifest is None:
        return ["not a deployed copy (manifest.json missing); run 'factory.py deploy' first"]
    problems = []
    for relative, digest in manifest.get("files", {}).items():
        path = app_dir / relative
        if not path.is_file():
            problems.append(f"missing {relative}")
        elif hashlib.sha256(path.read_bytes()).hexdigest() != digest:
            problems.append(f"modified {relative}")
    for path in app_dir.rglob("*"):
        relative = path.relative_to(app_dir).as_posix()
        if path.is_file() and relative != "manifest.json" and "__pycache__" not in relative \
                and relative not in manifest.get("files", {}):
            problems.append(f"unexpected file {relative}")
    return problems


def dry_run_backend() -> FakeBackend:
    canned = json.dumps({
        "recommendation": "needs_info", "rationale": "DRY RUN: no agent was executed.",
        "problem": "DRY RUN", "reproducibility": "unclear", "product_alignment": "partial",
        "user_value": "DRY RUN", "duplicates": [], "complexity": "small",
        "regression_risk": "low", "affected_components": [], "questions": ["DRY RUN"],
        "work_order": {"title": "dry run", "objective": "dry run", "scope": ["dry run"],
                       "acceptance_criteria": ["dry run"], "allowed_paths": ["tests/x/"],
                       "constraints": [], "risk_level": "low", "human_verification": [],
                       "allow_dependency_changes": False, "allow_build_changes": False,
                       "desktop_e2e": False, "allow_binary_extensions": []}})
    def triage(request: RunRequest) -> RunResult:
        if request.family == "claude":
            output = json.dumps({"type": "result", "is_error": False, "result": canned})
        elif request.family == "gemini":
            output = json.dumps({"response": canned})
        else:
            output = canned
        return RunResult("ok", {"agent-output.txt": output.encode()})

    return FakeBackend({"triage": triage})


def build(cfg: Config, dry_run: bool, with_proxy: bool = False, echo: bool = True):
    clock = Clock()
    store = Store(cfg.home / ("state-dryrun" if dry_run else "state"))
    secrets = SecretStore(cfg.state_dir / "secrets")
    matcher = SecretMatcher()
    try:
        for value in secrets.all_values():
            matcher.add(value)
    except SecretError:
        pass
    audit = Audit(store.root / "audit.jsonl", clock, matcher, echo=echo)
    token = token_from_gh()
    matcher.add(token)
    github = RestGitHub(cfg.repo, token)
    if dry_run:
        github = ReadOnlyGitHub(github, lambda name, detail: audit.event(
            "dry_run_mutation", method=name, detail=detail))
    git = Git(cfg.publish_dir, f"https://github.com/{cfg.repo}.git", cfg.home / "empty-hooks")
    proxy = None
    if dry_run:
        backend = dry_run_backend()
    else:
        backend = HyperVBackend(cfg, secrets, APP_DIR / "vm" / "Invoke-OstfJob.ps1", audit.event)
        if with_proxy:
            proxy = EgressProxy(cfg.vm.host_ip, cfg.vm.proxy_port, audit=audit.event)
            try:
                proxy.start()
            except OSError as error:
                audit.event("proxy_failed", error=str(error))
                backend = UnavailableBackend(f"egress proxy could not start on "
                                             f"{cfg.vm.host_ip}:{cfg.vm.proxy_port}: {error}")
                proxy = None
    orchestrator = Orchestrator(cfg, store, github, git, backend, proxy, audit, clock, secrets,
                                matcher, dry_run=dry_run)
    return orchestrator


def _config(args) -> Config:
    try:
        return load_config(Path(args.config))
    except FileNotFoundError:
        sys.exit(f"configuration not found: {args.config} (copy config.example.toml and edit it)")
    except ConfigError as error:
        sys.exit(f"invalid configuration: {error}")


def _store(cfg: Config, dry_run: bool = False) -> Store:
    return Store(cfg.home / ("state-dryrun" if dry_run else "state"))


# ---------------------------------------------------------------------------------------
# Commands
# ---------------------------------------------------------------------------------------
def cmd_start(args) -> int:
    cfg = _config(args)
    if not args.dry_run:
        problems = manifest_problems()
        if problems:
            print("Refusing to start live operation from an unverified copy:")
            for problem in problems[:20]:
                print(f"  - {problem}")
            return 2
    store = _store(cfg, args.dry_run)
    lock = InstanceLock(store.root / "factory.lock")
    if not lock.acquire():
        print("Another factory instance is running for this state directory.")
        return 2
    orchestrator = None
    try:
        store.flag("STOP").unlink(missing_ok=True)
        orchestrator = build(cfg, args.dry_run, with_proxy=not args.dry_run)
        orchestrator.audit.event("factory_start", version=VERSION, dry_run=args.dry_run)
        orchestrator.recover()
        previous = None
        immediate = 0
        while True:
            orchestrator.wake.clear()
            result = orchestrator.tick()
            if result != previous:
                orchestrator.audit.event("tick", result=result)
                previous = result
            if result == "stopped" or args.once:
                break
            waiting = (result in ("idle", "paused", "busy", "rate limited")
                       or result.startswith("execution disabled"))
            if not waiting and immediate < MAX_IMMEDIATE_TICKS:
                # More work may be ready at once. Every tick polls GitHub, so only a few ticks
                # run back to back before the loop waits like an idle one.
                immediate += 1
                time.sleep(IMMEDIATE_TICK_SECONDS)
                continue
            immediate = 0
            # Sleep until the next poll, a finished VM job (a slot is free again) or a stop.
            for _ in range(cfg.poll_seconds):
                if store.flag("STOP").exists() or orchestrator.wake.wait(1):
                    break
    except KeyboardInterrupt:
        print("Interrupted; shutting down.")
    finally:
        if orchestrator is not None:
            if orchestrator.active_runs():
                # A graceful stop lets running VM jobs finish ('stop --now' cancels them).
                orchestrator.audit.event("factory_stopping", running=orchestrator.active_runs())
                orchestrator.wait_for_workers()
            if orchestrator.proxy is not None:
                orchestrator.proxy.stop()
            orchestrator.audit.event("factory_stop")
        lock.release()
    return 0


def cmd_replay(args) -> int:
    """Run one step of a work order again in the VM, without changing the work order."""
    from ostf.replay import ReplayError, replay

    cfg = _config(args)
    problems = manifest_problems()
    if problems:
        print("Refusing to use the VM from an unverified copy; run 'factory.py deploy' first.")
        return 2
    store = _store(cfg, False)
    lock = InstanceLock(store.root / "factory.lock")
    if not lock.acquire():
        print("The factory is running and owns the VM. Stop it first: factory.py stop")
        return 2
    orchestrator = None
    try:
        orchestrator = build(cfg, False, with_proxy=True, echo=False)
        patch = Path(args.patch).read_bytes() if args.patch else None
        e2e = True if args.e2e else (False if args.no_e2e else None)
        summary = replay(orchestrator, args.work_order.upper(), args.step, args.family, patch, e2e)
    except (ReplayError, OSError) as error:
        print(f"Replay failed: {error}")
        return 1
    finally:
        if orchestrator is not None and orchestrator.proxy is not None:
            orchestrator.proxy.stop()
        lock.release()
    print(json.dumps({k: v for k, v in summary.items() if k != "review"}, indent=2, default=str))
    if summary.get("review"):
        print("\n" + summary["review"])
    return 0 if summary["status"] == "ok" else 1


def cmd_stop(args) -> int:
    cfg = _config(args)
    for dry in (False, True):
        store = _store(cfg, dry)
        store.flag("STOP").write_text("now" if args.now else "graceful")
    print("Stop requested" + (" (the running VM job is cancelled)." if args.now else
                              " (the current step finishes first)."))
    return 0


def cmd_pause(args) -> int:
    cfg = _config(args)
    _store(cfg).flag("PAUSE").write_text("paused")
    print("Paused: no new steps start. 'factory.py resume' continues.")
    return 0


def cmd_resume(args) -> int:
    cfg = _config(args)
    _store(cfg).flag("PAUSE").unlink(missing_ok=True)
    print("Resumed.")
    return 0


def cmd_status(args) -> int:
    cfg = _config(args)
    store = _store(cfg, args.dry_run)
    lock = InstanceLock(store.root / "factory.lock")
    running = not lock.acquire()
    if not running:
        lock.release()
    state = store.load_global()
    print(f"Factory {VERSION}: {'running' if running else 'not running'}"
          f"{', paused' if store.flag('PAUSE').exists() else ''}"
          f"{', stop requested' if store.flag('STOP').exists() else ''}")
    active = [r for r in store.records() if r["state"] not in ("cancelled", "ready", "declined", "merged")]
    print(f"Open work orders: {len(active)}")
    for record in active:
        print(f"  {record['work_order']}  #{record['issue']:<5} {record['state']:<12} "
              f"{record.get('issue_title', '')[:60]}")
    if state["cooldowns"]:
        print("Cooldowns: " + ", ".join(f"{k} until {v}" for k, v in state["cooldowns"].items()))
    budget = state["budget"]
    if budget:
        print(f"Today ({budget.get('day')}): runs {budget.get('runs')}, minutes {budget.get('minutes')}")
    return 0


def cmd_agents(args) -> int:
    cfg = _config(args)
    state = _store(cfg).load_global()
    for family in FAMILIES:
        fam = cfg.family(family)
        print(f"{family:<7} {'enabled' if fam.enabled else 'disabled':<9} roles={','.join(fam.roles)}"
              f" model={fam.model or 'default'} daily_runs={fam.daily_runs}"
              f" cooldown_until={state['cooldowns'].get(family, '-')}")
    print(f"Reviewer pool: {', '.join(cfg.reviewers)}")
    return 0


def cmd_queue(args) -> int:
    cfg = _config(args)
    for record in _store(cfg, args.dry_run).records():
        task = record.get("task") or {}
        print(f"{record['work_order']}  #{record['issue']:<5} {record['state']:<12} "
              f"dev={task.get('developer', '-'):<7} reviewers={','.join(task.get('reviewers') or []) or '-'}"
              f" pr={task.get('pr_number') or '-'} iteration={task.get('iteration', 0)}")
    return 0


def cmd_history(args) -> int:
    cfg = _config(args)
    store = _store(cfg, args.dry_run)
    audit = Audit(store.root / "audit.jsonl", Clock())
    for entry in audit.tail(args.limit, args.work_order):
        print(json.dumps(entry, ensure_ascii=False))
    return 0


def _check(results: list, name: str, ok: bool, detail: str = "", warn: bool = False) -> None:
    results.append((name, ok, detail, warn))
    mark = "ok  " if ok else ("WARN" if warn else "FAIL")
    print(f"[{mark}] {name}{': ' + detail if detail else ''}")


def cmd_doctor(args) -> int:
    results: list = []
    _check(results, "python", sys.version_info >= (3, 11), sys.version.split()[0])
    try:
        cfg = load_config(Path(args.config))
        _check(results, "configuration", True, str(args.config))
    except (FileNotFoundError, ConfigError) as error:
        _check(results, "configuration", False, str(error))
        return 1
    problems = manifest_problems()
    _check(results, "deployed copy", not problems, "; ".join(problems[:3]) or str(APP_DIR),
           warn=bool(problems))
    for tool in (["git", "--version"], ["gh", "--version"], ["pwsh", "-v"]):
        try:
            out = subprocess.run(tool, capture_output=True, text=True, timeout=30)
            _check(results, tool[0], out.returncode == 0, out.stdout.splitlines()[0] if out.stdout else "")
        except OSError as error:
            _check(results, tool[0], False, str(error))
    try:
        token = token_from_gh()
        github = RestGitHub(cfg.repo, token)
        user = github.get_user()
        shared = user["id"] in cfg.maintainer_ids
        _check(results, "github identity", True, f"user ID {user['id']}")
        if shared:
            _check(results, "separate factory identity", False,
                   "the factory writes as an allowlisted maintainer; approvals rely on the factory "
                   "marker and own-comment IDs (accepted risk, see docs/factory/security-model.md)",
                   warn=True)
        status = subprocess.run(["gh", "auth", "status"], capture_output=True, text=True, timeout=30)
        if "workflow" in (status.stdout + status.stderr):
            _check(results, "token scope", False, "the token has the 'workflow' scope; workflow "
                   "changes are blocked by the factory policy only", warn=True)
        required = github.required_checks(cfg.base_branch)
        _check(results, "required checks", required == set(cfg.required_checks),
               f"ruleset {sorted(required)} vs config {sorted(cfg.required_checks)}",
               warn=required != set(cfg.required_checks))
    except (GitHubError, OSError, KeyError) as error:
        _check(results, "github", False, str(error))
    secrets = SecretStore(cfg.state_dir / "secrets")
    names = set(secrets.names())
    for name in ("guest_admin_password", "guest_agent_password"):
        _check(results, f"secret {name}", name in names)
    for family in FAMILIES:
        fam = cfg.family(family)
        if not fam.enabled:
            _check(results, f"family {family}", True, "disabled")
            continue
        missing = []
        if fam.token_secret and fam.token_secret not in names:
            missing.append(fam.token_secret)
        missing += [f"{family}-cred-{i}" for i in range(len(fam.credential_files))
                    if f"{family}-cred-{i}" not in names]
        _check(results, f"family {family}", not missing,
               f"roles {','.join(fam.roles)}" + (f"; missing secrets {missing}" if missing else ""))
    audit = Audit(cfg.state_dir / "audit.jsonl", Clock())
    backend = HyperVBackend(cfg, secrets, APP_DIR / "vm" / "Invoke-OstfJob.ps1", audit.event)
    try:
        for check in backend.host_checks() or [{"name": "hyper-v", "ok": False,
                                                 "detail": "no result from the host check"}]:
            _check(results, f"host: {check.get('name')}", bool(check.get("ok")), str(check.get("detail", "")))
    except (OSError, ValueError) as error:
        _check(results, "host checks", False, str(error))
    if args.isolation or args.providers:
        proxy = EgressProxy(cfg.vm.host_ip, cfg.vm.proxy_port, audit=audit.event)
        try:
            proxy.start()
        except OSError as error:
            _check(results, "egress proxy", False, str(error))
            return 1
        try:
            if args.isolation:
                host = next((cfg.provider_hosts[f][0] for f in FAMILIES if cfg.provider_hosts.get(f)), "")
                result = backend.probe([host], lambda name: proxy.set_profile(
                    name, [host] if name == "probe" else []))
                for check in result.get("checks", []):
                    _check(results, f"isolation: {check.get('name')}", bool(check.get("ok")),
                           str(check.get("detail", "")))
            if args.providers:
                _provider_smoke(cfg, secrets, backend, proxy, results)
        finally:
            proxy.stop()
    failed = [r for r in results if not r[1] and not r[3]]
    print(f"\n{len(failed)} failed check(s). " + ("Execution stays disabled until they pass."
                                                if failed else "Ready."))
    return 1 if failed else 0


def _provider_smoke(cfg, secrets, backend, proxy, results) -> None:
    from ostf.agents import adapter_for
    from ostf.prompts import smoke_inputs
    from ostf.schemas import SchemaError, validate

    profiles = cfg.proxy_profiles()
    for family in FAMILIES:
        fam = cfg.family(family)
        if not fam.enabled:
            continue
        adapter = adapter_for(fam)
        env = {}
        if fam.token_secret and fam.token_env:
            env[fam.token_env] = (secrets.get_text(fam.token_secret) or "").strip()
        files = {rel: secrets.get(f"{family}-cred-{i}") for i, rel in enumerate(fam.credential_files)
                 if secrets.get(f"{family}-cred-{i}") is not None}
        request = RunRequest(run_id=f"smoke-{family}-{int(time.time())}", role="smoke",
                             family=family, head_sha="", base_sha="", bundle=None,
                             files=smoke_inputs(), profile=f"llm-{family}-only", timeout=600,
                             command=adapter.command("review", 600), secret_env=env,
                             credential_files=files)
        result = backend.run(request, lambda: False,
                             lambda name: proxy.set_profile(name, profiles.get(name, ())))
        text = result.outputs.get("agent-output.txt", b"").decode("utf-8", "replace")
        try:
            validate("completion", adapter.parse(text))
            _check(results, f"provider {family}", result.status == "ok", "structured reply received")
        except SchemaError as error:
            _check(results, f"provider {family}", False, f"{result.status}: {result.detail[:200]} {error}")


def cmd_deploy(args) -> int:
    repo = APP_DIR.parent
    status = subprocess.run(["git", "status", "--porcelain", "--", "factory"], cwd=repo,
                            capture_output=True, text=True)
    if status.returncode != 0:
        print("deploy must run from a git checkout of the repository")
        return 2
    if status.stdout.strip():
        print("factory/ has uncommitted changes; commit or discard them before deploying")
        return 2
    commit = subprocess.run(["git", "rev-parse", "HEAD"], cwd=repo, capture_output=True,
                            text=True).stdout.strip()
    target = Path(args.home) / "app" / commit[:12]
    if target.exists():
        print(f"already deployed: {target}")
    else:
        archive = subprocess.run(["git", "archive", "--format=tar", commit, "factory"], cwd=repo,
                                 capture_output=True)
        if archive.returncode != 0:
            print("git archive failed")
            return 2
        staging = target.with_name(target.name + ".tmp")
        staging.mkdir(parents=True)
        import io

        with tarfile.open(fileobj=io.BytesIO(archive.stdout)) as tar:
            tar.extractall(staging, filter="data")
        app = staging / "factory"
        files = {}
        for path in sorted(app.rglob("*")):
            if path.is_file():
                files[path.relative_to(app).as_posix()] = hashlib.sha256(path.read_bytes()).hexdigest()
        atomic_write_json(app / "manifest.json", {"commit": commit, "files": files})
        app.rename(target)
        staging.rmdir()
    (Path(args.home) / "app" / "current.txt").write_text(target.name + "\n")
    print(f"Deployed {commit[:12]} to {target}")
    print(f"Run:  py -3.12 \"{target / 'factory.py'}\" doctor")
    return 0


def cmd_secrets(args) -> int:
    cfg = _config(args)
    store = SecretStore(cfg.state_dir / "secrets")
    if args.action == "list":
        for name in store.names():
            print(name)
        return 0
    if not args.name:
        print("secret name required")
        return 2
    if args.file:
        value = Path(args.file).read_bytes()
    elif sys.stdin.isatty():
        value = getpass.getpass(f"Value for {args.name}: ").encode("utf-8")
    else:
        value = sys.stdin.buffer.read().strip()
    if not value:
        print("empty value; nothing stored")
        return 2
    store.set(args.name, value)
    print(f"Stored {args.name} (DPAPI, current user).")
    return 0


def cmd_labels(args) -> int:
    cfg = _config(args)
    if not args.apply:
        print("Use --apply to create the factory labels in the repository.")
        return 2
    orchestrator = build(cfg, dry_run=False, echo=False)
    created = orchestrator.labels_apply()
    print("Created: " + (", ".join(created) or "nothing (all labels exist)"))
    return 0


def main(argv: list[str] | None = None) -> int:
    parser = argparse.ArgumentParser(prog="factory", description=__doc__,
                                     formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument("--config", default=str(DEFAULT_CONFIG))
    sub = parser.add_subparsers(dest="command", required=True)
    start = sub.add_parser("start")
    start.add_argument("--dry-run", action="store_true")
    start.add_argument("--once", action="store_true")
    stop = sub.add_parser("stop")
    stop.add_argument("--now", action="store_true")
    sub.add_parser("pause")
    sub.add_parser("resume")
    for name in ("status", "queue"):
        p = sub.add_parser(name)
        p.add_argument("--dry-run", action="store_true")
    sub.add_parser("agents")
    history = sub.add_parser("history")
    history.add_argument("--work-order")
    history.add_argument("--limit", type=int, default=50)
    history.add_argument("--dry-run", action="store_true")
    doctor = sub.add_parser("doctor")
    doctor.add_argument("--isolation", action="store_true")
    doctor.add_argument("--providers", action="store_true")
    deploy = sub.add_parser("deploy")
    deploy.add_argument("--home", required=True)
    secrets = sub.add_parser("secrets")
    secrets.add_argument("action", choices=("set", "list"))
    secrets.add_argument("name", nargs="?")
    secrets.add_argument("--file")
    labels = sub.add_parser("labels")
    labels.add_argument("--apply", action="store_true")
    replay_cmd = sub.add_parser("replay", help="run one step of a work order again in the VM "
                                "(diagnostics; changes nothing)")
    replay_cmd.add_argument("work_order")
    replay_cmd.add_argument("step", choices=("verify", "review"))
    replay_cmd.add_argument("--family", help="reviewer family (default: the task's reviewer)")
    replay_cmd.add_argument("--patch", help="verify this patch file against the task head instead")
    replay_cmd.add_argument("--e2e", action="store_true", help="include the real-window E2E suite")
    replay_cmd.add_argument("--no-e2e", action="store_true", help="skip the real-window E2E suite")
    args = parser.parse_args(argv)
    handlers = {"start": cmd_start, "stop": cmd_stop, "pause": cmd_pause, "resume": cmd_resume,
                "status": cmd_status, "agents": cmd_agents, "queue": cmd_queue,
                "history": cmd_history, "doctor": cmd_doctor, "deploy": cmd_deploy,
                "secrets": cmd_secrets, "labels": cmd_labels, "replay": cmd_replay}
    return handlers[args.command](args)


if __name__ == "__main__":
    sys.exit(main())
